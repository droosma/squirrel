using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// One <c>GET</c> per search, with no key, token or cookie. The answer is at most <see cref="MaxBytes"/> long and takes at most
/// <see cref="Timeout"/>. Requests to one place are at least the given time apart.
/// </summary>
public abstract partial class SourceSearch(HttpClient http, TimeProvider time, ILogger logger, TimeSpan minInterval) : ISourceSearch
{
    public const int MaxWords = 100;
    public const int MaxResults = 10;
    public const int MaxTitle = 200;
    public const int MaxDescription = 500;
    public const int MaxBytes = 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset lastRequest = DateTimeOffset.MinValue;

    public abstract string Place { get; }

    /// <summary>The three places. Every connection goes through <see cref="SafeConnect"/> (D66).</summary>
    public static IReadOnlyList<ISourceSearch> All(FetchOptions options, TimeProvider time, ILoggerFactory loggers, SafeConnect? connect = null)
    {
        var http = new HttpClient(GenericHttpFetch.CreateHttpHandler(options, connect)) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        return
        [
            new HackerNewsSearch(http, time, loggers.CreateLogger<HackerNewsSearch>()),
            new GitHubSearch(http, time, loggers.CreateLogger<GitHubSearch>()),
            new ArxivSearch(http, time, loggers.CreateLogger<ArxivSearch>()),
        ];
    }

    public async Task<IReadOnlyList<FoundSource>> SearchAsync(string words, CancellationToken ct)
    {
        words = Cut(words.Trim(), MaxWords);
        if (words.Length == 0)
        {
            return [];
        }

        try
        {
            var answer = await GetAsync(Request(words), ct);
            return Read(answer).Select(Clean).OfType<FoundSource>().Take(MaxResults).ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Source search at {Place} failed: {Reason}", Place,
                ex is OperationCanceledException ? $"no answer within {Timeout.TotalSeconds} s." : Spaces().Replace(ex.Message, " "));
            return [];
        }
    }

    protected abstract Uri Request(string words);

    /// <summary>The results as the place sends them. Throws when the answer is not the expected one.</summary>
    protected abstract IEnumerable<FoundSource> Read(byte[] answer);

    private async Task<byte[]> GetAsync(Uri url, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var wait = lastRequest == DateTimeOffset.MinValue ? TimeSpan.Zero : lastRequest + minInterval - time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, ct);
            }

            try
            {
                using var deadline = new CancellationTokenSource(Timeout, time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd(GenericHttpFetch.UserAgent);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(MaxBytes, linked.Token);
                return await response.Content.ReadAsByteArrayAsync(linked.Token);
            }
            finally
            {
                lastRequest = time.GetUtcNow();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Null for a result with a blank title or an address that is not http or https.</summary>
    private static FoundSource? Clean(FoundSource found)
    {
        var title = Cut(Line(found.Title), MaxTitle);
        return title.Length > 0
            && Uri.TryCreate(found.Url, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps)
                ? new FoundSource(title, url.AbsoluteUri, Cut(Line(found.Description), MaxDescription))
                : null;
    }

    /// <summary>One line. PostgreSQL text cannot hold U+0000.</summary>
    private static string Line(string text) => Spaces().Replace(text.Replace("\0", ""), " ").Trim();

    /// <summary>At most <paramref name="length"/> characters, never half of a surrogate pair.</summary>
    private static string Cut(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
