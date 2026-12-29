using System.Net;
using System.Text.Json;

namespace Squirrel.Pipeline;

/// <summary>Settings of the book finder. The Google Books key comes from the environment variable <c>GoogleBooks__ApiKey</c>, never from a file.</summary>
public sealed class BookOptions
{
    public string? GoogleBooksApiKey { get; init; }

    /// <summary>The time between two catalogue requests (Open Library allows 1 request/s unidentified, 3/s identified).</summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The wait before the first retry; it doubles for each next one.</summary>
    public TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(2);

    public int MaxTries { get; init; } = 3;

    public string UserAgent { get; init; } = "Squirrel/1 (self-hosted knowledge map; book lookup)";
}

public sealed class CatalogueUnavailableException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>GET with at least <see cref="BookOptions.MinInterval"/> between requests and a retry with back-off on 429 and 5xx, at most <see cref="BookOptions.MaxTries"/> tries.</summary>
public sealed class CatalogueHttp(HttpClient http, BookOptions options)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset last = DateTimeOffset.MinValue;

    /// <summary>The URL may hold an API key: it is never put into an exception message.</summary>
    public async Task<JsonElement> GetJsonAsync(Uri url, bool identify, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var backoff = options.Backoff;
            for (var attempt = 1; ; attempt++)
            {
                var wait = last + options.MinInterval - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (identify)
                {
                    request.Headers.UserAgent.ParseAdd(options.UserAgent);
                }

                using var response = await http.SendAsync(request, cancellationToken);
                last = DateTimeOffset.UtcNow;
                if (response.IsSuccessStatusCode)
                {
                    return (await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken)).RootElement.Clone();
                }

                if (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500 || attempt >= options.MaxTries)
                {
                    throw new CatalogueUnavailableException($"{url.Host} answered {(int)response.StatusCode}.", response.StatusCode);
                }

                await Task.Delay(backoff, cancellationToken);
                backoff *= 2;
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
