using System.Net;
using AngleSharp.Html.Parser;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>GitHub settings (configuration section GitHub). The token is optional and comes only from configuration.</summary>
public sealed class GitHubOptions
{
    public string? Token { get; set; }

    /// <summary>The minimum time between two requests (60 core and 10 search requests per hour or minute without a token).</summary>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromSeconds(2);

    public int MaxRetries { get; set; } = 3;

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(60);

}

/// <summary>A repository the GitHub API found.</summary>
public sealed record GitHubRepo(string FullName, string HtmlUrl, int Stars = 0, string? Description = null, string? Created = null,
    IReadOnlyList<string>? Topics = null);

/// <summary>The GitHub REST calls of the links step. The real one uses HTTP; tests use a stub.</summary>
public interface IGitHubClient
{
    /// <summary>The repository, or null when GitHub answers 404. Throws <see cref="GitHubUnavailableException"/> when GitHub cannot answer.</summary>
    Task<GitHubRepo?> GetRepoAsync(string owner, string repo, CancellationToken cancellationToken);

    /// <summary>The text of the README, or null when the repository has none. Throws <see cref="GitHubUnavailableException"/> when GitHub cannot answer.</summary>
    Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken);

    /// <summary>The matches of a repository search, best first.</summary>
    Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken);
}

public sealed class GitHubUnavailableException(string message) : Exception(message);

/// <summary>
/// GitHub REST client (api.github.com only). Waits <see cref="GitHubOptions.MinInterval"/> between requests and retries 403 (with rate-limit headers) and 429
/// (rate limit) with the Retry-After or reset time, else exponential back-off. 5xx and network errors are retried the same way.
/// </summary>
public sealed class GitHubClient(HttpClient http, GitHubOptions options, TimeProvider time) : IGitHubClient
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset lastRequest = DateTimeOffset.MinValue;

    public async Task<GitHubRepo?> GetRepoAsync(string owner, string repo, CancellationToken cancellationToken)
    {
        using var response = await SendAsync($"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}", cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await ReadRepoAsync(response, cancellationToken);
    }

    public async Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken)
    {
        using var response = await SendAsync($"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/readme", cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? Encoding.UTF8.GetString(Convert.FromBase64String(content.GetString()!))
            : null;
    }

    public async Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken)
    {
        using var response = await SendAsync($"search/repositories?per_page={max}&q={Uri.EscapeDataString(query)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return []; // GitHub cannot search an unknown user: no repositories.
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return json.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(Repo).OfType<GitHubRepo>().Take(max).ToList()
            : [];
    }

    private async Task<GitHubRepo?> ReadRepoAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return Repo(json.RootElement);
    }

    private static GitHubRepo? Repo(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("full_name", out var name) && name.ValueKind == JsonValueKind.String
        && element.TryGetProperty("html_url", out var url) && url.ValueKind == JsonValueKind.String
        && url.GetString()!.StartsWith("https://github.com/", StringComparison.Ordinal)
            ? new GitHubRepo(
                name.GetString()!,
                url.GetString()!,
                element.TryGetProperty("stargazers_count", out var stars) && stars.TryGetInt32(out var n) ? n : 0,
                element.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String ? description.GetString() : null,
                element.TryGetProperty("created_at", out var created) && created.ValueKind == JsonValueKind.String && created.GetString() is { Length: >= 10 } at ? at[..10] : null,
                element.TryGetProperty("topics", out var topics) && topics.ValueKind == JsonValueKind.Array
                    ? topics.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
                    : null)
            : null;

    /// <summary>One GET with the pause and the retries. Returns a 200, 404 or 422 response. 401 and other non-retryable statuses throw at once; 403 (rate limit), 429 and 5xx throw after the last retry.</summary>
    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await PauseAsync(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (!string.IsNullOrEmpty(options.Token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
            }

            HttpResponseMessage? response = null;
            string failure;
            try
            {
                response = await http.SendAsync(request, cancellationToken);
                if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
                {
                    return response;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    response.Dispose();
                    throw new GitHubUnavailableException("GitHub token rejected.");
                }

                failure = $"GitHub answered {(int)response.StatusCode}.";
                if (!IsRetryable(response))
                {
                    response.Dispose();
                    throw new GitHubUnavailableException(failure);
                }
            }
            catch (HttpRequestException ex)
            {
                failure = ex.Message;
            }

            var delay = response is null ? Backoff(attempt) : RetryDelay(response, attempt);
            response?.Dispose();
            if (attempt >= options.MaxRetries)
            {
                throw new GitHubUnavailableException(failure);
            }

            await Task.Delay(delay, time, cancellationToken);
        }
    }

    /// <summary>429, 5xx, and a 403 that carries rate-limit headers. Other statuses (400, plain 403) will not change on a retry.</summary>
    private static bool IsRetryable(HttpResponseMessage response) =>
        response.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
        || (response.StatusCode == HttpStatusCode.Forbidden
            && (response.Headers.RetryAfter is not null
                || response.Headers.TryGetValues("x-ratelimit-remaining", out var left) && left.First() == "0"));

    private async Task PauseAsync(CancellationToken cancellationToken)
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

    private TimeSpan Backoff(int attempt) => Clamp(options.RetryBaseDelay * Math.Pow(2, attempt));

    private TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } after)
        {
            return Clamp(after);
        }

        if (response.Headers.TryGetValues("x-ratelimit-reset", out var reset) && long.TryParse(reset.First(), out var seconds))
        {
            return Clamp(DateTimeOffset.FromUnixTimeSeconds(seconds) - time.GetUtcNow());
        }

        return Backoff(attempt);
    }

    private TimeSpan Clamp(TimeSpan delay) => delay < TimeSpan.Zero ? TimeSpan.Zero : delay > options.MaxRetryDelay ? options.MaxRetryDelay : delay;
}

/// <summary>
/// Links step (D59): finds the repository behind "comment X and I'll send you the link" posts. Reads only the stored text, sends nothing to Instagram.
/// A repository named in the caption and found by the GitHub API is confirmed, also when found by "Owner's repo-name". A repository of a named author whose name is a word of the caption is confirmed.
/// A repository found by the name in one page keyword is a guess.
/// The caption is untrusted: no Claude call, and only safe characters reach a search query. A GitHub error gives a done step without links.
/// </summary>
public sealed partial class GitHubLinks(IGitHubClient github) : IHandler
{
    private const int MaxCaptionRepos = 2;
    private const int MaxPossessiveLookups = 2;
    private const int MaxAuthorRepos = 30;
    private const int MaxAuthorMatches = 3;
    private const int MaxKeywordCandidates = 3;
    private const int MaxKeywords = 20;

    private static readonly HashSet<string> StopWords = new(
        ["the", "a", "an", "and", "or", "of", "to", "in", "on", "it", "is", "this", "that", "my", "our", "your", "his", "her", "its", "new", "open", "source", "open-source", "free", "design", "project", "repo", "tool", "here", "there", "let", "what", "who", "me", "you", "i", "we"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Page keywords that name a topic or a platform, not a repository (#641).</summary>
    private static readonly HashSet<string> GenericKeywords = new(
        ["ai", "app", "apps", "automation", "code", "coding", "developer", "developers", "git", "github", "instagram", "productivity", "programming", "reels", "software", "tech", "technology", "tools", "tutorial", "viral", "workflow", "workspace"],
        StringComparer.OrdinalIgnoreCase);

    public string Step => PipelineSteps.Links;

    public string Name => "GitHubLinks";

    public string Version => "7";

    public string Configuration => "links=2";

    public IReadOnlyList<string> Inputs => [Artifacts.Text, Artifacts.Title, Artifacts.Html];

    public bool CanHandle(CaptureItem item) => true;

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        if (context.Item.SourceType != SourceTypes.Instagram)
        {
            return StepOutcome.Done(new JsonObject { ["skipped"] = true });
        }

        var caption = CaptionOf(context.Text ?? throw new InvalidOperationException("The links step needs extracted text."));
        var links = new List<ItemLink>();
        string? error = null;
        try
        {
            await FindAsync(caption, context.Page?.Html, links, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The links step never stops the run: a timeout or a bad body is recorded, not retried (it would rerun the Claude call).
            error = ex.Message;
        }

        // An error with nothing found leaves Links null, so the runner keeps the stored links (reprocess).
        context.Links = error is not null && links.Count == 0 ? null : links;
        var result = new JsonObject
        {
            ["confirmed"] = links.Count(l => l.Status == LinkStatus.Confirmed),
            ["links"] = JsonSerializer.SerializeToNode(links, SquirrelJson.Options),
        };
        if (error is not null)
        {
            result["error"] = error;
        }

        return StepOutcome.Done(result);
    }

    private async Task FindAsync(string caption, string? html, List<ItemLink> links, CancellationToken cancellationToken)
    {
        var named = PageAddress.Repositories(caption)
            .Select(r => (Owner: r.Owner, Repo: r.Name))
            .Distinct().Take(MaxCaptionRepos).ToList();
        foreach (var (owner, repo) in named)
        {
            if (await github.GetRepoAsync(owner, repo, cancellationToken) is { } found)
            {
                Add(links, found, LinkStatus.Confirmed);
            }
        }

        if (named.Count > 0)
        {
            return;
        }

        if (Possessive().Matches(caption).FirstOrDefault(m => !StopWords.Contains(m.Groups["owner"].Value)) is { } possessive)
        {
            var owner = possessive.Groups["owner"].Value;
            var tokens = Token().Matches(caption[(possessive.Index + possessive.Length)..]).Select(m => m.Value)
                .Where(t => !StopWords.Contains(t)).Take(MaxPossessiveLookups);
            foreach (var token in tokens)
            {
                if (await github.GetRepoAsync(owner, token, cancellationToken) is { } found)
                {
                    Add(links, found, LinkStatus.Confirmed);
                    return;
                }
            }
        }

        if (Author().Matches(caption).FirstOrDefault(m => !StopWords.Contains(m.Groups["name"].Value)) is { } author)
        {
            await FindByAuthorAsync(caption, author.Groups["name"].Value, links, cancellationToken);
        }

        if (links.Count == 0 && html is not null)
        {
            await FindByKeywordsAsync(caption, html, links, cancellationToken);
        }
    }

    /// <summary>The page keywords (#348): owner/repo pairs of single keyword tokens, then one name search. Only meta[name=keywords] is read, never a comment.</summary>
    private async Task FindByKeywordsAsync(string caption, string html, List<ItemLink> links, CancellationToken cancellationToken)
    {
        var content = new HtmlParser().ParseDocument(html).QuerySelectorAll("meta[name]")
            .FirstOrDefault(m => string.Equals(m.GetAttribute("name"), "keywords", StringComparison.OrdinalIgnoreCase))?.GetAttribute("content");
        var candidates = (content ?? "").Split(',').Select(k => k.Trim()).Take(MaxKeywords)
            .Where(k => KeywordName().IsMatch(k) && !StopWords.Contains(k) && !GenericKeywords.Contains(k)).Take(MaxKeywordCandidates).ToList();
        foreach (var owner in candidates)
        {
            foreach (var repo in candidates.Where(r => !r.Equals(owner, StringComparison.OrdinalIgnoreCase)))
            {
                if (await github.GetRepoAsync(owner, repo, cancellationToken) is { } found)
                {
                    Add(links, found, LinkStatus.Confirmed);
                    return;
                }
            }
        }

        var words = WordsOf(caption);
        if ((candidates.FirstOrDefault(words.Contains) ?? candidates.FirstOrDefault()) is { } name
            && (await github.SearchReposAsync($"{name} in:name", 5, cancellationToken))
                .FirstOrDefault(r => r.FullName.Split('/')[^1].Equals(name, StringComparison.OrdinalIgnoreCase)) is { } match)
        {
            Add(links, match, LinkStatus.Guess);
        }
    }

    private async Task FindByAuthorAsync(string caption, string author, List<ItemLink> links, CancellationToken cancellationToken)
    {
        // The query holds only the author: GitHub search ANDs words, so caption words would find nothing.
        var words = WordsOf(caption);
        var repos = await github.SearchReposAsync($"user:{author}", MaxAuthorRepos, cancellationToken);
        foreach (var match in repos.Where(r => r.FullName.Split('/')[^1] is var name && !StopWords.Contains(name) && words.Contains(name)).Take(MaxAuthorMatches))
        {
            Add(links, match, LinkStatus.Confirmed);
        }
    }

    private static HashSet<string> WordsOf(string caption) => Token().Matches(caption).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void Add(List<ItemLink> links, GitHubRepo repo, string status)
    {
        if (!links.Any(l => l.Url == repo.HtmlUrl))
        {
            links.Add(new ItemLink(repo.HtmlUrl, status, repo.FullName));
        }
    }

    /// <summary>The caption: the stored text without its first line ("Instagram reel by account") and the empty line after it.</summary>
    private static string CaptionOf(string text) => text.StartsWith("Instagram ", StringComparison.Ordinal) && text.IndexOf("\n\n", StringComparison.Ordinal) is var i and >= 0 ? text[(i + 2)..] : text;

    [GeneratedRegex(@"(?:\b(?:from|by)\s+@?|@)(?<name>[A-Za-z0-9](?:[A-Za-z0-9-]{0,38}))\b", RegexOptions.IgnoreCase)]
    private static partial Regex Author();

    [GeneratedRegex(@"\b(?<owner>[A-Za-z0-9](?:[A-Za-z0-9-]{0,38}))['’]s\s+")]
    private static partial Regex Possessive();

    [GeneratedRegex(@"[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?")]
    private static partial Regex Token();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,39}$")]
    private static partial Regex KeywordName();
}
