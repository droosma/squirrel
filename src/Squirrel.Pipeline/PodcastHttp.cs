using System.Net;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The answer of one fenced GET after the redirects. Body is null for a non-2xx answer or one over the byte cap.</summary>
public sealed record PodcastResponse(Uri FinalUrl, int Status, string MediaType, byte[]? Body, bool TooLarge);

/// <summary>
/// The GET of the podcast handlers (D86). Every connection goes through <see cref="SafeConnect"/> (the HttpClient must use
/// <see cref="GenericHttpFetch.CreateHttpHandler"/>), redirects are followed here and the IP literal of every hop is checked.
/// Honest user agent first. Only <c>pocketcasts.com</c> that answers 403 gets one retry with a browser-like user agent (D86).
/// </summary>
public sealed class PodcastHttp(HttpClient http, FetchOptions options)
{
    /// <summary>A current desktop browser string, sent only to pocketcasts.com after a 403 (D86).</summary>
    public const string BrowserUserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    private static readonly int[] Redirects = [301, 302, 303, 307, 308];

    private static bool UsesBrowserAgent(Uri url) => url.IdnHost == "pocketcasts.com" || url.IdnHost.EndsWith(".pocketcasts.com", StringComparison.Ordinal);

    /// <summary>GET with redirects, the body read up to <c>Fetch:MaxBytes</c>. Throws <see cref="BlockedAddressException"/>, <see cref="TimeoutException"/> or <see cref="HttpRequestException"/>.</summary>
    public Task<PodcastResponse> GetAsync(Uri url, CancellationToken cancellationToken) =>
        WithDeadlineAsync(options.Timeout, cancellationToken, async token =>
        {
            var (response, finalUrl) = await SendFollowingAsync(url, "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.5", token);
            using var _ = response;
            var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return new PodcastResponse(finalUrl, status, mediaType, null, false);
            }

            // An audio answer is the enclosure itself: do not read it here.
            var body = mediaType.StartsWith("audio/", StringComparison.Ordinal) ? [] : await ReadLimitedAsync(response.Content, options.MaxBytes, token);
            return new PodcastResponse(finalUrl, status, mediaType, body, body is null);
        });

    /// <summary>Streams a 2xx answer into <paramref name="path"/>. A file larger than <paramref name="maxBytes"/> gives <c>tooLarge</c>; the file is then incomplete.</summary>
    public Task<(int Status, bool TooLarge)> DownloadAsync(Uri url, string path, long maxBytes, TimeSpan timeout, CancellationToken cancellationToken) =>
        WithDeadlineAsync(timeout, cancellationToken, async token =>
        {
            var (response, _) = await SendFollowingAsync(url, "audio/*,*/*;q=0.5", token);
            using var __ = response;
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return (status, false);
            }

            await using var file = File.Create(path);
            var tooLarge = await CopyLimitedAsync(response.Content, file, maxBytes, token);
            return (status, tooLarge);
        });

    private static async Task<T> WithDeadlineAsync<T>(TimeSpan timeout, CancellationToken cancellationToken, Func<CancellationToken, Task<T>> work)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await work(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The request took longer than {timeout}.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is BlockedAddressException blocked)
        {
            throw blocked;
        }
    }

    /// <summary>The answer after at most <c>Fetch:MaxRedirects</c> redirects, and its URL. The caller disposes it.</summary>
    private async Task<(HttpResponseMessage Response, Uri Url)> SendFollowingAsync(Uri url, string accept, CancellationToken cancellationToken)
    {
        for (var redirects = 0; ; redirects++)
        {
            CheckAddressLiteral(url);
            var response = await Send(url, GenericHttpFetch.UserAgent, accept, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Forbidden && UsesBrowserAgent(url))
            {
                response.Dispose();
                response = await Send(url, BrowserUserAgent, accept, cancellationToken);
            }

            if (redirects < options.MaxRedirects && RedirectTarget(response, url) is { } next)
            {
                response.Dispose();
                url = next;
                continue;
            }

            return (response, url);
        }
    }

    private async Task<HttpResponseMessage> Send(Uri url, string userAgent, string accept, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(userAgent);
        request.Headers.Accept.ParseAdd(accept);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private void CheckAddressLiteral(Uri url)
    {
        if (!options.AllowPrivateAddresses
            && url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            && !(IPAddress.TryParse(url.IdnHost, out var address) && PublicAddress.IsPublic(address)))
        {
            throw new BlockedAddressException(url.IdnHost, true);
        }
    }

    private static Uri? RedirectTarget(HttpResponseMessage response, Uri current) =>
        Redirects.Contains((int)response.StatusCode)
        && response.Headers.Location is { } location
        && Uri.TryCreate(current, location, out var next)
        && next.Scheme is "http" or "https"
            ? next
            : null;

    /// <summary>The body, or null when it is larger than <paramref name="maxBytes"/>.</summary>
    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, long maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        return await CopyLimitedAsync(content, buffer, maxBytes, cancellationToken) ? null : buffer.ToArray();
    }

    /// <summary>Copies the body; true when it is larger than <paramref name="maxBytes"/> (the copy stops there).</summary>
    private static async Task<bool> CopyLimitedAsync(HttpContent content, Stream target, long maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes)
        {
            return true;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return true;
            }

            await target.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        return false;
    }
}
