using System.Net;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The answer of one fenced GET after the redirects. Body is null for a non-2xx answer or one over the byte cap.</summary>
public sealed record PodcastResponse(Uri FinalUrl, int Status, string MediaType, byte[]? Body, bool TooLarge);

/// <summary>
/// The GET of the podcast handlers (D85). Every connection goes through <see cref="SafeConnect"/> (the HttpClient must use
/// <see cref="GenericHttpFetch.CreateHttpHandler"/>), redirects are followed here and the IP literal of every hop is checked.
/// Honest user agent first. Only <c>pocketcasts.com</c> that answers 403 gets one retry with a browser-like user agent (D85).
/// </summary>
public sealed class PodcastHttp(HttpClient http, FetchOptions options)
{
    /// <summary>A current desktop browser string, sent only to pocketcasts.com after a 403 (D85).</summary>
    public const string BrowserUserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    private static readonly int[] Redirects = [301, 302, 303, 307, 308];

    public static bool UsesBrowserAgent(Uri url) => url.IdnHost.Equals("pocketcasts.com", StringComparison.OrdinalIgnoreCase) || url.IdnHost.EndsWith(".pocketcasts.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>GET with redirects. Throws <see cref="BlockedAddressException"/>, <see cref="TimeoutException"/> or <see cref="HttpRequestException"/>.</summary>
    public async Task<PodcastResponse> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.Timeout);
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                using var response = await SendAsync(url, deadline.Token);
                if (redirects < options.MaxRedirects && RedirectTarget(response, url) is { } next)
                {
                    url = next;
                    continue;
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
                if (!response.IsSuccessStatusCode)
                {
                    return new PodcastResponse(url, (int)response.StatusCode, mediaType, null, false);
                }

                // An audio answer is the enclosure itself: do not read it here.
                var body = mediaType.StartsWith("audio/", StringComparison.Ordinal) ? [] : await ReadLimitedAsync(response.Content, deadline.Token);
                return new PodcastResponse(url, (int)response.StatusCode, mediaType, body, body is null);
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

    /// <summary>Streams a 2xx answer into <paramref name="path"/>. Returns the final status; a file larger than <paramref name="maxBytes"/> gives <c>tooLarge</c>.</summary>
    public async Task<(int Status, bool TooLarge)> DownloadAsync(Uri url, string path, long maxBytes, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                using var response = await SendAsync(url, deadline.Token, "audio/*,*/*;q=0.5");
                if (redirects < options.MaxRedirects && RedirectTarget(response, url) is { } next)
                {
                    url = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return ((int)response.StatusCode, false);
                }

                if (response.Content.Headers.ContentLength > maxBytes)
                {
                    return ((int)response.StatusCode, true);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                await using var file = File.Create(path);
                var chunk = new byte[81920];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                    {
                        return ((int)response.StatusCode, true);
                    }

                    await file.WriteAsync(chunk.AsMemory(0, read), deadline.Token);
                }

                return ((int)response.StatusCode, false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The download from {url.Host} took longer than {timeout}.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is BlockedAddressException blocked)
        {
            throw blocked;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken cancellationToken, string accept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.5")
    {
        CheckAddressLiteral(url);
        var response = await Send(url, GenericHttpFetch.UserAgent, accept, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Forbidden && UsesBrowserAgent(url))
        {
            response.Dispose();
            response = await Send(url, BrowserUserAgent, accept, cancellationToken);
        }

        return response;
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
        && (next.Scheme == Uri.UriSchemeHttp || next.Scheme == Uri.UriSchemeHttps)
            ? next
            : null;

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
}
