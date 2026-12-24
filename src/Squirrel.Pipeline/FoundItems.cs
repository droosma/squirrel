using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Settings of the found step (configuration section Found, D134).</summary>
public sealed class FoundOptions
{
    /// <summary>False: the step makes no item and no edge.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The most items made for one source item, over all its runs.</summary>
    public int MaxPerItem { get; set; } = 8;

    /// <summary>The most items made per UTC day. The count is in worker memory.</summary>
    public int MaxPerDay { get; set; } = 40;
}

/// <summary>
/// Found step (D134, docs/pipeline-contract.md "Found items"): makes items of the videos and repositories that an <c>instagram</c> or
/// <c>youtube</c> item presents, and adds a <c>mentions</c> edge to each. An item of the owner with the same address is used as it is.
/// A found item never enters the reading queue. A guess makes no item. It also applies the automatic tags, once for each item (D136).
/// </summary>
public sealed partial class FoundItems(
    ICaptureStore items, IStepStore steps, IContentStore content, IProcessingQueue queue, IKnowledgeStore knowledge, KnowledgeOwner instanceOwner,
    FoundOptions options, TimeProvider time, ILogger<FoundItems> logger) : IHandler
{
    /// <summary>The <c>client</c> of a found item.</summary>
    public const string Client = CaptureClients.Found;

    private const string Limit = "limit";
    private const string DailyLimit = "daily-limit";
    private const string Deleted = "deleted";
    private const string GitHubKey = "github:";

    /// <summary>First path segments of github.com that are pages of GitHub, not owners.</summary>
    private static readonly HashSet<string> GitHubPages = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "apps", "collections", "contact", "customer-stories", "enterprise", "events", "explore", "features", "login", "marketplace",
        "notifications", "orgs", "pricing", "readme", "search", "security", "settings", "site", "solutions", "sponsors", "topics", "trending", "users",
    };

    private readonly AutomaticTags automaticTags = new(items, steps, knowledge);

    private DateOnly day;
    private int madeToday;

    public string Step => PipelineSteps.Found;

    public string Name => "FoundItems";

    public string Version => "2";

    public string Configuration => $"enabled={options.Enabled}\nmaxPerItem={options.MaxPerItem}\nmaxPerDay={options.MaxPerDay}";

    public IReadOnlyList<string> Inputs => [Artifacts.Text];

    public bool CanHandle(CaptureItem item) => true;

    /// <summary>A canonical address. <c>Key</c> is what two addresses of the same page share; <c>Term</c> finds stored URLs of it.</summary>
    private sealed record Address(string Url, string Key, string Term);

    private sealed record Earlier(HashSet<string> Known, HashSet<string> Made, bool TagsApplied);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var source = context.Item;
        var results = new JsonArray();
        var finds = options.Enabled && source.SourceType is SourceTypes.Instagram or SourceTypes.YouTube;
        var addresses = finds ? await AddressesAsync(context, cancellationToken) : [];
        var knowledgeOwner = instanceOwner.For(source);
        var owner = new ItemOwner(knowledgeOwner.Provider, knowledgeOwner.UserId);
        // D98: the items with no owner belong to the instance owner.
        var scope = new OwnerScope(owner, IncludeUnowned: knowledgeOwner == instanceOwner);
        var earlier = await EarlierAsync(source.Id, cancellationToken);
        var made = earlier.Made;
        var tagsApplied = earlier.TagsApplied;

        try
        {
            foreach (var (address, tool) in addresses)
            {
                // D116: a delete of the user waits until the item, its edge and its job are written, and then removes them too.
                // A source item that is gone gets nothing new. The hold ends before the tags, which update the source item.
                await using var hold = await knowledge.HoldItemAsync(source.Id, cancellationToken);
                if (hold is null)
                {
                    break;
                }

                var created = false;
                string? skipped = null;
                var id = await ExistingAsync(scope, address, source.Id, cancellationToken);
                if (id is null)
                {
                    skipped = earlier.Known.Contains(address.Key) ? Deleted
                        : made.Count >= options.MaxPerItem ? Limit
                        : MadeToday() >= options.MaxPerDay ? DailyLimit
                        : null;
                    if (skipped is null)
                    {
                        var item = NewItem(owner, address);
                        var result = await items.CreateIfAbsentAsync(item, cancellationToken);
                        if (!result.Created && result.ExistingOwner != owner)
                        {
                            logger.LogWarning("{ItemId}: the id of the found item {FoundId} is taken by another owner.", source.Id, item.Id);
                            continue;
                        }

                        id = item.Id;
                        created = result.Created;
                        if (created)
                        {
                            // Counted at once: the item is stored, whatever fails after this.
                            made.Add(address.Key);
                            madeToday++;
                        }
                    }
                }

                results.Add(new JsonObject { ["url"] = address.Url, ["itemId"] = id, ["tool"] = tool, ["created"] = created, ["skipped"] = skipped });

                if (id is not null)
                {
                    await knowledge.AddLinkAsync(knowledgeOwner, new KnowledgeLink(KnowledgeModel.Mentions, source.Id, id, "model", source.Id), cancellationToken);
                }

                if (created)
                {
                    await EnqueueAsync(id!, address, cancellationToken);
                }
            }

            // Last, so a run that stops before this leaves the tags to the retry.
            tagsApplied = tagsApplied || await automaticTags.ApplyAsync(source, knowledgeOwner, scope, cancellationToken);
        }
        catch (Exception ex)
        {
            await KeepProgressAsync(source.Id, Result(results, tagsApplied), results.Count, ex);
            throw;
        }

        return StepOutcome.Done(Result(results, tagsApplied));
    }

    private static JsonObject Result(JsonArray found, bool tagsApplied)
    {
        var result = new JsonObject { ["found"] = found };
        if (tagsApplied)
        {
            result["tagsApplied"] = true;
        }

        return result;
    }

    /// <summary>
    /// A run that stops half way, also by a cancel, stores what it did as a failed result. So a retry counts the items made for the limit of the item.
    /// </summary>
    private async Task KeepProgressAsync(string itemId, JsonObject progress, int count, Exception error)
    {
        if (count == 0)
        {
            return;
        }

        var now = CaptureValidator.FormatTimestamp(time.GetUtcNow());
        var result = JsonSerializer.SerializeToElement(progress);
        try
        {
            await steps.AddAsync(itemId, new CaptureStep(Step, Name, Version, StepStatus.Failed, null, now, result, error.Message), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ItemId}: the progress of the found step could not be stored.", itemId);
        }
    }

    /// <summary>As for a capture: the item is stored, so a failed enqueue is logged and the sweep (D19) queues it.</summary>
    private async Task EnqueueAsync(string id, Address address, CancellationToken cancellationToken)
    {
        var lane = QueueLanes.For(SourceTypes.FromUrl(address.Url), address.Url);
        try
        {
            await queue.EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Captured, Lane: lane), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Enqueue failed for found item {ItemId}. The item is stored with status captured.", id);
        }
    }

    private int MadeToday()
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (today != day)
        {
            (day, madeToday) = (today, 0);
        }

        return madeToday;
    }

    /// <summary>The addresses of the item, each once, with the name of its tool: confirmed tools, then confirmed links, then the URLs of the text.</summary>
    private async Task<List<(Address Address, string? Tool)>> AddressesAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var item = context.Item;
        var found = new List<(string Url, string? Tool)>();
        var latest = await steps.LatestStepsAsync([item.Id], PipelineSteps.Repos, cancellationToken);
        if (latest.TryGetValue(item.Id, out var repos) && repos.Status == StepStatus.Done)
        {
            found.AddRange(AutomaticTags.Entries(repos.Result, "tools")
                .Where(t => AutomaticTags.Text(t, "status") == ToolStatus.Confirmed && AutomaticTags.Text(t, "url") is not null)
                .Select(t => (AutomaticTags.Text(t, "url")!, AutomaticTags.Text(t, "name"))));
        }

        if (item.SourceType == SourceTypes.Instagram)
        {
            found.AddRange((context.Links ?? item.Links ?? []).Where(l => l.Status == LinkStatus.Confirmed).Select(l => (l.Url, (string?)null)));
            found.AddRange(Urls(context.Text).Select(u => (u, (string?)null)));
        }
        else
        {
            // Only the description, not the transcript.
            found.AddRange(Urls(Description(await content.ReadAsync(item.Id, Artifacts.VideoJson, cancellationToken)))
                // By the parsed address: a video URL can name github.com in its query, and a description gives no further video (two hops).
                .Where(u => Canonical(u)?.Key.StartsWith(GitHubKey, StringComparison.Ordinal) == true)
                .Select(u => (u, (string?)null)));
        }

        var own = Canonical(item.Url)?.Key;
        return found.Select(f => (Address: Canonical(f.Url), f.Tool))
            .Where(f => f.Address is not null && f.Address.Key != own)
            .Select(f => (Address: f.Address!, f.Tool))
            .DistinctBy(f => f.Address.Key)
            .ToList();
    }

    /// <summary>The addresses that earlier results of this item list with an item or as deleted, and those it made an item for.</summary>
    private async Task<Earlier> EarlierAsync(string itemId, CancellationToken cancellationToken)
    {
        var earlier = new Earlier(new(StringComparer.Ordinal), new(StringComparer.Ordinal), false);
        foreach (var step in (await steps.ListAsync(itemId, cancellationToken)).Where(s => s.Step == PipelineSteps.Found))
        {
            if (step.Result is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("tagsApplied", out var applied) && applied.ValueKind == JsonValueKind.True)
            {
                earlier = earlier with { TagsApplied = true };
            }

            foreach (var entry in AutomaticTags.Entries(step.Result, "found"))
            {
                if (Canonical(AutomaticTags.Text(entry, "url")) is not { } address)
                {
                    continue;
                }

                if (AutomaticTags.Text(entry, "itemId") is not null || AutomaticTags.Text(entry, "skipped") == Deleted)
                {
                    earlier.Known.Add(address.Key);
                }

                if (entry.TryGetProperty("created", out var created) && created.ValueKind == JsonValueKind.True)
                {
                    earlier.Made.Add(address.Key);
                }
            }
        }

        return earlier;
    }

    /// <summary>The id of the owner's item with this address, archived items too, or null.</summary>
    private async Task<string?> ExistingAsync(OwnerScope scope, Address address, string sourceId, CancellationToken cancellationToken)
    {
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Terms = [address.Term], Archived = ArchivedFilter.All };
        do
        {
            var page = await items.ListAsync(scope, query, cancellationToken);
            if (page.Items.FirstOrDefault(i => i.Id != sourceId && Canonical(i.Url)?.Key == address.Key) is { } match)
            {
                return match.Id;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);

        return null;
    }

    private CaptureItem NewItem(ItemOwner owner, Address address)
    {
        var now = CaptureValidator.FormatTimestamp(time.GetUtcNow());
        return new CaptureItem(IdFor(owner, address), CaptureValidator.ItemSchemaVersion, address.Url, null, null, null, SourceTypes.FromUrl(address.Url),
            CaptureStatus.Captured, now, now, Client, null, [], [], null, now)
        {
            Owner = owner,
        };
    }

    /// <summary>A UUID from owner and address, so a second run or a parallel one makes no double.</summary>
    private static string IdFor(ItemOwner owner, Address address) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"found\n{owner.Provider}\n{owner.UserId}\n{address.Key}")).AsSpan(0, 16)).ToString("D");

    /// <summary>The canonical address of a GitHub repository or a YouTube video, or null for every other URL.</summary>
    private static Address? Canonical(string? url)
    {
        if (url is null || !Uri.TryCreate(url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (host is "github.com" or "www.github.com")
        {
            if (path is not [var owner, var name] || GitHubPages.Contains(owner) || !OwnerName().IsMatch(owner))
            {
                return null;
            }

            var repo = name.RemoveSuffix(".git");
            return RepoName().IsMatch(repo) && repo is not ("." or "..")
                ? new Address($"https://github.com/{owner}/{repo}", $"{GitHubKey}{owner}/{repo}".ToLowerInvariant(), $"github.com/{owner}/{repo}")
                : null;
        }

        var video = host switch
        {
            "youtu.be" => path.Length == 1,
            "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" => path is ["watch"] or ["shorts" or "embed" or "live" or "v", _],
            _ => false,
        };
        return video && YouTubeMetadata.VideoId(uri.AbsoluteUri) is { } id
            ? new Address($"https://www.youtube.com/watch?v={id}", $"youtube:{id}", id)
            : null;
    }

    /// <summary>
    /// The GitHub and YouTube URLs of a text, without the punctuation of the sentence around them. A URL that ends in dots was cut short and
    /// names another page or none, so it is skipped.
    /// </summary>
    private static IEnumerable<string> Urls(string? text) =>
        text is null ? [] : PageUrl().Matches(text)
            .Select(m => m.Value.TrimEnd(',', ';', ':', '!', '?', '*'))
            .Where(u => !u.EndsWith('…') && !u.EndsWith("...", StringComparison.Ordinal))
            .Select(u => u.TrimEnd('.'));

    private static string? Description(string? videoJson)
    {
        if (videoJson is null)
        {
            return null;
        }

        using var video = JsonDocument.Parse(videoJson);
        return AutomaticTags.Text(video.RootElement, "description");
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9.@/_-])(?:https?://)?(?:(?:www|m|music)\.)?(?:github\.com|youtube\.com|youtu\.be)/[^\s""'<>()\[\]{}|`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageUrl();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,38}$")]
    private static partial Regex OwnerName();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoName();
}
