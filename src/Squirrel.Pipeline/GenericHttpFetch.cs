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
}

/// <summary>
/// Fetch v1: one HTTP GET with an honest user agent and no cookies (D41). It never poses as a browser or crawler.
/// Blocked (401, 403, 451, 429 twice, a login page), not HTML or too large: needs-extractor (D22). 404 and 410: failed.
/// 5xx, timeouts and network errors throw, so the worker retries later.
/// </summary>
public sealed partial class GenericHttpFetch(HttpClient http, FetchOptions options, TimeProvider time) : IHandler
{
    /// <summary>Squirrel/&lt;version&gt; (+personal archiver).</summary>
    public static readonly string UserAgent = $"Squirrel/{AppVersion()} (+personal archiver)";

    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset lastRequest = DateTimeOffset.MinValue;

    public string Step => PipelineSteps.Fetch;

    public string Name => "GenericHttpFetch";

    public string Version => "1";

    /// <summary>The HttpClient handler for this handler: redirects limited, no cookies, decompression on.</summary>
    public static SocketsHttpHandler CreateHttpHandler(FetchOptions options) => new()
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = options.MaxRedirects,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    public bool CanHandle(CaptureItem item) =>
        Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var url = new Uri(context.Item.Url);
        using var response = await SendWithOneRetryAsync(url, cancellationToken);
        var finalUrl = response.RequestMessage?.RequestUri ?? url;
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        var status = (int)response.StatusCode;
        var result = new JsonObject { ["statusCode"] = status, ["finalUrl"] = finalUrl.AbsoluteUri, ["contentType"] = contentType };

        if (status >= 500)
        {
            throw new HttpRequestException($"HTTP {status} from {finalUrl.Host}.");
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return StepOutcome.Stop(StepStatus.Failed, $"HTTP {status}: the page does not exist.", result);
        }

        if (!response.IsSuccessStatusCode)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"Blocked: HTTP {status}.", result);
        }

        if (LoginPath().IsMatch(finalUrl.AbsolutePath))
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"Redirected to a login page ({finalUrl.Host}{finalUrl.AbsolutePath}).", result);
        }

        if (contentType is not ("text/html" or "application/xhtml+xml"))
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"Content type '{contentType}' is not HTML.", result);
        }

        var bytes = await ReadLimitedAsync(response.Content, cancellationToken);
        if (bytes is null)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"The page is larger than {options.MaxBytes} bytes.", result);
        }

        result["length"] = bytes.Length;
        context.Page = new FetchedPage(finalUrl, contentType, Decode(bytes, response.Content.Headers.ContentType));
        return StepOutcome.Done(result);
    }

    private async Task<HttpResponseMessage> SendWithOneRetryAsync(Uri url, CancellationToken cancellationToken)
    {
        var response = await SendPoliteAsync(url, cancellationToken);
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
        {
            return response;
        }

        var wait = RetryAfter(response.Headers.RetryAfter);
        response.Dispose();
        await Task.Delay(wait, time, cancellationToken);
        return await SendPoliteAsync(url, cancellationToken);
    }

    /// <summary>Waits until MinInterval has passed since the last request, then sends a GET with the honest user agent.</summary>
    private async Task<HttpResponseMessage> SendPoliteAsync(Uri url, CancellationToken cancellationToken)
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

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.1");
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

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

    /// <summary>Decodes with the charset of the Content-Type header, else UTF-8. A byte order mark wins.</summary>
    private static string Decode(byte[] bytes, MediaTypeHeaderValue? contentType)
    {
        var encoding = Encoding.UTF8;
        if (contentType?.CharSet is { Length: > 0 } charset)
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
                // An unknown charset: keep UTF-8.
            }
        }

        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string AppVersion()
    {
        var version = typeof(GenericHttpFetch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";
        return version.Split('+')[0];
    }

    [GeneratedRegex(@"(^|/)(login|signin|sign-in|accounts/login|auth/login)(/|$|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoginPath();
}
