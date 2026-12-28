using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Settings of the confirm step (D92). The Google Books key comes from the environment variable <c>GoogleBooks__ApiKey</c>, never from a file.</summary>
public sealed class ConfirmOptions(FallbackOwner instanceOwner)
{
    /// <summary>The owner of the knowledge of items without an owner.</summary>
    public FallbackOwner InstanceOwner { get; } = instanceOwner;

    public string? GoogleBooksApiKey { get; init; }

    /// <summary>The time between two catalogue requests (Open Library allows 1 request/s unidentified, 3/s identified).</summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The wait before the first retry; it doubles for each next one.</summary>
    public TimeSpan Backoff { get; init; } = TimeSpan.FromSeconds(2);

    public int MaxTries { get; init; } = 3;

    public string UserAgent { get; init; } = "Squirrel/1 (self-hosted knowledge map; book lookup)";
}

public sealed record BookMatch(string Title, string? Author, string Url);

/// <summary>A book catalogue. Null when nothing matches title and first author. Throws <see cref="CatalogueUnavailableException"/> when it cannot answer.</summary>
public interface IBookCatalogue
{
    Task<BookMatch?> FindAsync(string title, string? author, CancellationToken cancellationToken);
}

public sealed class CatalogueUnavailableException(string message) : Exception(message);

/// <summary>GET with at least <see cref="ConfirmOptions.MinInterval"/> between requests and a retry with back-off on 429 and 5xx, at most <see cref="ConfirmOptions.MaxTries"/> tries.</summary>
public sealed class CatalogueHttp(HttpClient http, ConfirmOptions options)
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
                    throw new CatalogueUnavailableException($"{url.Host} answered {(int)response.StatusCode}.");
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

/// <summary>Matching of a catalogue answer: title and first author, compared as lower-case letters and digits.</summary>
internal static class BookMatching
{
    public static string Squash(string? text) => new((text ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>The title matches when one squashed title starts with the other ("Clean Code" and "Clean Code: A Handbook"). A null author matches any.</summary>
    public static bool Matches(string title, string? author, string foundTitle, string? foundFirstAuthor)
    {
        var (a, b) = (Squash(title), Squash(foundTitle));
        if (a.Length == 0 || b.Length == 0 || !(a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal)))
        {
            return false;
        }

        var (x, y) = (Squash(author), Squash(foundFirstAuthor));
        return x.Length == 0 || y.Length > 0 && (x.Contains(y, StringComparison.Ordinal) || y.Contains(x, StringComparison.Ordinal));
    }

    public static string? FirstString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array && array.GetArrayLength() > 0 && array[0].ValueKind == JsonValueKind.String ? array[0].GetString() : null;

    public static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];
}

/// <summary>Open Library <c>/search.json</c> (D92). Sends a descriptive User-Agent.</summary>
public sealed class OpenLibraryCatalogue(CatalogueHttp http) : IBookCatalogue
{
    public async Task<BookMatch?> FindAsync(string title, string? author, CancellationToken cancellationToken)
    {
        var query = $"https://openlibrary.org/search.json?title={Uri.EscapeDataString(title)}&limit=5&fields=key,title,author_name"
            + (author is null ? "" : $"&author={Uri.EscapeDataString(author)}");
        var root = await http.GetJsonAsync(new Uri(query), true, cancellationToken);
        foreach (var doc in BookMatching.Items(root, "docs"))
        {
            var found = BookMatching.Text(doc, "title");
            var first = BookMatching.FirstString(doc, "author_name");
            if (found is not null && BookMatching.Text(doc, "key") is { } key && key.StartsWith('/') && BookMatching.Matches(title, author, found, first))
            {
                return new BookMatch(found, first, "https://openlibrary.org" + key);
            }
        }

        return null;
    }
}

/// <summary>Google Books <c>/books/v1/volumes</c> (D92). The key is optional.</summary>
public sealed class GoogleBooksCatalogue(CatalogueHttp http, ConfirmOptions options) : IBookCatalogue
{
    public async Task<BookMatch?> FindAsync(string title, string? author, CancellationToken cancellationToken)
    {
        var q = $"intitle:{title}" + (author is null ? "" : $" inauthor:{author}");
        var query = $"https://www.googleapis.com/books/v1/volumes?q={Uri.EscapeDataString(q)}&maxResults=5"
            + (string.IsNullOrEmpty(options.GoogleBooksApiKey) ? "" : $"&key={Uri.EscapeDataString(options.GoogleBooksApiKey)}");
        var root = await http.GetJsonAsync(new Uri(query), false, cancellationToken);
        foreach (var volume in BookMatching.Items(root, "items"))
        {
            if (!volume.TryGetProperty("volumeInfo", out var info) || info.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var found = BookMatching.Text(info, "title");
            var first = BookMatching.FirstString(info, "authors");
            var url = BookMatching.Text(info, "infoLink") ?? (BookMatching.Text(volume, "id") is { } id ? "https://books.google.com/books?id=" + Uri.EscapeDataString(id) : null);
            if (found is not null && url is not null && BookMatching.Matches(title, author, found, first))
            {
                return new BookMatch(found, first, url);
            }
        }

        return null;
    }
}

/// <summary>
/// Confirm v1 (D92): checks the entities of the item against real catalogues. A <c>book</c> goes to the catalogues in order (the first match wins):
/// <c>confirmed</c> with the catalogue URL, else <c>unconfirmed</c>. The name may be "Title by Author"; without an author only the title must match.
/// A <c>project</c> with a GitHub URL (its own, or a confirmed item link of the same repository name) goes to the GitHub API. A <c>skill</c> is <c>unverified</c>, no request.
/// An entity whose repository the repos step set (D133) is not changed.
/// Each entity is written as it is checked. A catalogue or GitHub error ends the step as done with <c>error</c>; the entities not reached keep their state.
/// </summary>
public sealed class EntityConfirm(IKnowledgeStore knowledge, IReadOnlyList<IBookCatalogue> catalogues, IGitHubClient github, ConfirmOptions options) : IHandler
{
    public string Step => PipelineSteps.Confirm;

    public string Name => "EntityConfirm";

    public string Version => "2";

    public string Configuration => $"maxTries={options.MaxTries}\ncatalogues={string.Join(",", catalogues.Select(c => c.GetType().Name))}";

    public bool CanHandle(CaptureItem item) => true;

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var item = context.Item;
        var owner = options.InstanceOwner.Current.For(item);
        var results = new JsonArray();
        string? error = null;
        var neighbours = await knowledge.NeighboursAsync(owner, KnowledgeModel.Item, item.Id, 1, cancellationToken);
        try
        {
            var entities = new List<KnowledgeEntity>();
            foreach (var neighbour in neighbours.Where(n => n.Type == KnowledgeModel.Entity))
            {
                if (await knowledge.GetEntityAsync(owner, neighbour.Id, cancellationToken) is { } found)
                {
                    entities.Add(found);
                }
            }

            foreach (var entity in entities.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (await CheckAsync(entity, item, cancellationToken) is not var (url, status))
                {
                    continue;
                }

                // A merge of users during the lookup can have moved the item: write for the owner that it has now.
                await using (var hold = await knowledge.HoldItemAsync(item.Id, cancellationToken))
                {
                    var current = hold is null ? owner : await options.InstanceOwner.HeldAsync(hold.Owner, cancellationToken);
                    var written = await knowledge.SetEntityCheckAsync(current, entity.Id, url, status, cancellationToken);
                    if (!written && current != owner)
                    {
                        var kept = await knowledge.UpsertEntityAsync(current, entity.Type, entity.Name, [], cancellationToken);
                        written = await knowledge.SetEntityCheckAsync(current, kept.Id, url, status, cancellationToken);
                    }

                    if (!written)
                    {
                        continue;
                    }
                }

                results.Add(new JsonObject { ["name"] = entity.Name, ["type"] = entity.Type, ["status"] = status, ["url"] = url });
            }
        }
        catch (Exception ex) when ((ex is CatalogueUnavailableException or GitHubUnavailableException or HttpRequestException or JsonException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            error = ex.Message;
        }

        var result = new JsonObject { ["entities"] = results };
        if (error is not null)
        {
            result["error"] = error;
        }

        return new StepOutcome(StepStatus.Done, result, null);
    }

    /// <summary>The new url and status of the entity, or null when this step does not check it.</summary>
    private async Task<(string? Url, string Status)?> CheckAsync(KnowledgeEntity entity, CaptureItem item, CancellationToken cancellationToken)
    {
        // What the repos step set stays (D133): a guess, and the repository of a skill or of a tool that distil took for a book.
        if (entity.Url is not null && (entity.Status == EntityStatus.Unconfirmed || entity.Type == "skill"
            || entity.Type == "book" && entity.Url.StartsWith("https://github.com/", StringComparison.Ordinal)))
        {
            return null;
        }

        switch (entity.Type)
        {
            case "skill":
                return (null, EntityStatus.Unverified);
            case "book":
                var (title, author) = SplitBook(entity.Name);
                foreach (var catalogue in catalogues)
                {
                    if (await catalogue.FindAsync(title, author, cancellationToken) is { } match)
                    {
                        return (match.Url, EntityStatus.Confirmed);
                    }
                }

                return (null, EntityStatus.Unconfirmed);
            case "project" when GitHubPath(entity, item) is var (repoOwner, repo):
                return await github.GetRepoAsync(repoOwner, repo, cancellationToken) is { } found ? (found.HtmlUrl, EntityStatus.Confirmed) : (null, EntityStatus.Unconfirmed);
            default:
                return null;
        }
    }

    public static (string Title, string? Author) SplitBook(string name)
    {
        var at = name.LastIndexOf(" by ", StringComparison.OrdinalIgnoreCase);
        return at > 0 && at + 4 < name.Length ? (name[..at].Trim(), name[(at + 4)..].Trim()) : (name.Trim(), null);
    }

    private static (string Owner, string Repo)? GitHubPath(KnowledgeEntity entity, CaptureItem item)
    {
        var url = entity.Url ?? item.Links?.FirstOrDefault(l => l.Status == LinkStatus.Confirmed && l.Title.Split('/').Last().Equals(entity.Name, StringComparison.OrdinalIgnoreCase))?.Url;
        return PageAddress.RepositoryOf(url) is { } repository ? (repository.Owner, repository.Name) : null;
    }
}
