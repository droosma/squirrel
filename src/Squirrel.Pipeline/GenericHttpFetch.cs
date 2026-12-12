using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Fetch settings (configuration section Fetch).</summary>
public sealed class FetchOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(20);

    public int MaxRedirects { get; set; } = 5;

    /// <summary>A larger page is not read (needs-extractor).</summary>
    public long MaxBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>The minimum time between two requests of this handler, to any site.</summary>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest wait for the one retry after HTTP 429.</summary>
    public TimeSpan MaxRetryAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Development and tests only: also fetch loopback and private addresses (SEC-1). The worker refuses it outside Development.</summary>
    public bool AllowPrivateAddresses { get; set; }
}

/// <summary>
/// Fetch v1: one HTTP GET with an honest user agent and no cookies (D41). It never poses as a browser or crawler.
/// Blocked (401, 403, 451, 429 twice, a login page), not HTML or too large: needs-extractor (D22). 404 and 410: failed.
/// A target that is not a public address, also after a redirect: failed, error "blocked-address: ..." (SEC-1).
/// 5xx, timeouts and network errors throw, so the worker retries later.
/// </summary>
public sealed partial class GenericHttpFetch(HttpClient http, FetchOptions options, TimeProvider time) : IHandler
{
    static GenericHttpFetch() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Squirrel/&lt;version&gt; (+personal archiver).</summary>
    public static readonly string UserAgent = $"Squirrel/{AppVersion()} (+personal archiver)";

    private static readonly int[] RedirectStatuses = [301, 302, 303, 307, 308];

    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset lastRequest = DateTimeOffset.MinValue;

    public string Step => PipelineSteps.Fetch;

    public string Name => "GenericHttpFetch";

    public string Version => "1";

    public string Configuration => $"userAgent={UserAgent}\nmaxBytes={options.MaxBytes}\nmaxRedirects={options.MaxRedirects}";

    public IReadOnlyList<string> Outputs => [Artifacts.Html, Artifacts.Page];

    /// <summary>
    /// The HttpClient handler for this handler: no cookies, decompression on. Redirects off: <see cref="RunAsync"/> follows them and checks every hop.
    /// No proxy, because a proxy would connect past the address check. Every connection goes through <paramref name="connect"/> (SEC-1).
    /// </summary>
    public static SocketsHttpHandler CreateHttpHandler(FetchOptions options, SafeConnect? connect = null) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = (connect ?? SafeConnect.For(options)).ConnectAsync,
    };

    public bool CanHandle(CaptureItem item) =>
        Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var (outcome, page) = await FetchPageAsync(new Uri(context.Item.Url), cancellationToken);
        if (page is not null)
        {
            context.Page = page;
        }

        return outcome;
    }

    /// <summary>
    /// The fetch of one URL (also used by the follow step, D90): the same fence, retry and classification as the fetch step.
    /// The page is set only when the outcome is done.
    /// </summary>
    internal async Task<(StepOutcome Outcome, FetchedPage? Page)> FetchPageAsync(Uri url, CancellationToken cancellationToken)
    {
        Fetched page;
        try
        {
            page = await FetchAsync(url, cancellationToken);
            if (page.StatusCode == (int)HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(RetryAfter(page.RetryAfter), time, cancellationToken);
                page = await FetchAsync(url, cancellationToken);
            }
        }
        catch (BlockedAddressException blocked)
        {
            return (StepOutcome.Stop(StepStatus.Failed, blocked.Message), null);
        }

        var (status, finalUrl, contentType) = (page.StatusCode, page.FinalUrl, page.ContentType?.MediaType ?? "");
        var result = new JsonObject { ["statusCode"] = status, ["finalUrl"] = finalUrl.AbsoluteUri, ["contentType"] = contentType };

        if (status >= 500)
        {
            throw new HttpRequestException($"HTTP {status} from {finalUrl.Host}.");
        }

        if (status is (int)HttpStatusCode.NotFound or (int)HttpStatusCode.Gone)
        {
            return (StepOutcome.Stop(StepStatus.Failed, $"HTTP {status}: the page does not exist.", result), null);
        }

        if (status is < 200 or > 299)
        {
            return (StepOutcome.Stop(StepStatus.NeedsExtractor, $"Blocked: HTTP {status}.", result), null);
        }

        if (finalUrl != url && LoginPath().IsMatch(finalUrl.AbsolutePath))
        {
            return (StepOutcome.Stop(StepStatus.NeedsExtractor, $"Redirected to a login page ({finalUrl.Host}{finalUrl.AbsolutePath}).", result), null);
        }

        if (!IsHtml(contentType))
        {
            return (StepOutcome.Stop(StepStatus.NeedsExtractor, $"Content type '{contentType}' is not HTML.", result), null);
        }

        if (page.Body is null)
        {
            return (StepOutcome.Stop(StepStatus.NeedsExtractor, $"The page is larger than {options.MaxBytes} bytes.", result), null);
        }

        result["length"] = page.Body.Length;
        return (StepOutcome.Done(result), new FetchedPage(finalUrl, contentType, Decode(page.Body, page.ContentType)));
    }

    /// <summary>The response after the redirects: final status, URL and headers, and the body of a 2xx HTML page (null when larger than MaxBytes).</summary>
    private sealed record Fetched(int StatusCode, Uri FinalUrl, MediaTypeHeaderValue? ContentType, RetryConditionHeaderValue? RetryAfter, byte[]? Body);

    /// <summary>
    /// One fetch: GET, follow at most MaxRedirects redirects (each hop is checked), then read the body.
    /// One timeout covers all of it, also the body read (BUG-2). A timeout throws <see cref="TimeoutException"/>, so the worker retries.
    /// </summary>
    private async Task<Fetched> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        await WaitPoliteAsync(cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Timeout);
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                CheckAddressLiteral(url);
                using var response = await SendAsync(url, deadline.Token);
                if (redirects < options.MaxRedirects && RedirectTarget(response, url) is { } next)
                {
                    url = next;
                    continue;
                }

                var contentType = response.Content.Headers.ContentType;
                var body = response.IsSuccessStatusCode && IsHtml(contentType?.MediaType) ? await ReadLimitedAsync(response.Content, deadline.Token) : null;
                return new Fetched((int)response.StatusCode, url, contentType, response.Headers.RetryAfter, body);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The fetch of {url.Host} took longer than {options.Timeout}.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is BlockedAddressException blocked)
        {
            throw blocked;
        }
    }

    /// <summary>Waits until MinInterval has passed since the last fetch. The redirect hops of one fetch do not wait.</summary>
    private async Task WaitPoliteAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var wait = lastRequest + options.MinInterval - time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, cancellationToken);
            }

            lastRequest = time.GetUtcNow();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A GET with the honest user agent.</summary>
    private async Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.1");
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>An IP literal in the URL is checked here, before any connection. Host names are checked in <see cref="SafeConnect"/>.</summary>
    private void CheckAddressLiteral(Uri url)
    {
        if (!options.AllowPrivateAddresses
            && url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            && !(IPAddress.TryParse(url.IdnHost, out var address) && PublicAddress.IsPublic(address)))
        {
            throw new BlockedAddressException(url.IdnHost, true);
        }
    }

    /// <summary>The absolute http or https URL of a redirect response, else null (then the 3xx response is the final one).</summary>
    private static Uri? RedirectTarget(HttpResponseMessage response, Uri current) =>
        RedirectStatuses.Contains((int)response.StatusCode)
        && response.Headers.Location is { } location
        && Uri.TryCreate(current, location, out var next)
        && (next.Scheme == Uri.UriSchemeHttp || next.Scheme == Uri.UriSchemeHttps)
            ? next
            : null;

    private static bool IsHtml(string? mediaType) => mediaType is "text/html" or "application/xhtml+xml";

    /// <summary>The Retry-After value, at least MinInterval and at most MaxRetryAfter; 10 seconds when absent.</summary>
    private TimeSpan RetryAfter(RetryConditionHeaderValue? header)
    {
        var wait = header?.Delta ?? (header?.Date is { } date ? date - time.GetUtcNow() : TimeSpan.FromSeconds(10));
        return wait < options.MinInterval ? options.MinInterval : wait > options.MaxRetryAfter ? options.MaxRetryAfter : wait;
    }

    /// <summary>The body, or null when it is larger than MaxBytes.</summary>
    private async Task<byte[]?> ReadLimitedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > options.MaxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > options.MaxBytes)
            {
                return null;
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Decodes with the charset of the Content-Type header, else of a meta tag in the first 1024 bytes, else UTF-8 (BUG-5).
    /// A byte order mark wins. Legacy code pages (windows-1252, shift_jis and others) come from <see cref="CodePagesEncodingProvider"/>.
    /// </summary>
    private static string Decode(byte[] bytes, MediaTypeHeaderValue? contentType)
    {
        var encoding = EncodingFor(contentType?.CharSet?.Trim('"')) ?? EncodingFor(MetaCharset(bytes)) ?? Encoding.UTF8;
        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        // PostgreSQL text cannot hold U+0000.
        return reader.ReadToEnd().Replace("\0", "");
    }

    /// <summary>The encoding for a charset name, or null when the name is empty or unknown.</summary>
    private static Encoding? EncodingFor(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
        {
            return null;
        }

        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The charset of &lt;meta charset&gt; or &lt;meta http-equiv="Content-Type" content="...; charset=..."&gt; in the first 1024 bytes.</summary>
    private static string? MetaCharset(byte[] bytes) =>
        MetaCharsetTag().Match(Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 1024))) is { Success: true } match
            ? match.Groups["charset"].Value
            : null;

    private static string AppVersion()
    {
        var version = typeof(GenericHttpFetch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";
        return version.Split('+')[0];
    }

    [GeneratedRegex(@"<meta\b[^>]*\bcharset\s*=\s*[""']?(?<charset>[A-Za-z0-9_.:-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetaCharsetTag();

    [GeneratedRegex(@"(^|/)(login|signin|sign-in|accounts/login|auth/login)(/|$|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginPath();
}
