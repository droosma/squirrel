using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Squirrel.Core;
using static Squirrel.Core.PageAddress;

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
/// Found step (D134, docs/pipeline-contract.md "Found items"): makes items of the videos, repositories and articles that an <c>instagram</c> or
/// <c>youtube</c> item presents, and adds a <c>mentions</c> edge to each. An item of the owner with the same address is used as it is.
/// A found item never enters the reading queue. A guess makes no item. It also applies the automatic tags, once for each item (D136).
/// </summary>
public sealed class FoundItems(
    ICaptureStore items, IStepStore steps, IContentStore content, IProcessingQueue queue, IKnowledgeStore knowledge, FallbackOwner instanceOwner,
    FoundOptions options, TimeProvider time, ILogger<FoundItems> logger) : IHandler
{
    /// <summary>The <c>client</c> of a found item.</summary>
    public const string Client = CaptureClients.Found;

    private const string Limit = "limit";
    private const string DailyLimit = "daily-limit";
    private const string Deleted = "deleted";
    private readonly AutomaticTags automaticTags = new(items, steps, knowledge);

    private DateOnly day;
    private int madeToday;

    public string Step => PipelineSteps.Found;

    public string Name => "FoundItems";

    public string Version => "4";

    public string Configuration => $"enabled={options.Enabled}\nmaxPerItem={options.MaxPerItem}\nmaxPerDay={options.MaxPerDay}";

    public IReadOnlyList<string> Inputs => [Artifacts.Text];

    public bool CanHandle(CaptureItem item) => true;

    private sealed record Earlier(HashSet<string> Known, HashSet<string> Made, bool TagsApplied);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var source = context.Item;
        var results = new JsonArray();
        var finds = options.Enabled && source.SourceType is SourceTypes.Instagram or SourceTypes.YouTube;
        var addresses = finds ? await AddressesAsync(context, cancellationToken) : [];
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

                // A merge of users can have moved the source item: write for the owner that it has now.
                await instanceOwner.HeldAsync(hold.Owner, cancellationToken);
                var (knowledgeOwner, owner, scope) = OwnersOf(hold.Owner);

                var created = false;
                string? skipped = null;
                var id = await AddressItems.FindAsync(items, scope, address, source.Id, cancellationToken);
                if (id is null)
                {
                    skipped = earlier.Known.Contains(address.Key) ? Deleted
                        : made.Count >= options.MaxPerItem ? Limit
                        : MadeToday() >= options.MaxPerDay ? DailyLimit
                        : null;
                    if (skipped is null)
                    {
                        var item = AddressItems.New(owner, address, Client, time.GetUtcNow());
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
            if (!tagsApplied)
            {
                tagsApplied = await ApplyTagsAsync(source, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            await KeepProgressAsync(source.Id, Result(results, tagsApplied), results.Count, ex);
            throw;
        }

        return StepOutcome.Done(Result(results, tagsApplied));
    }

    /// <summary>A merge of users can move the item before its update, which then changes nothing: the tags are applied for the new owner.</summary>
    private async Task<bool> ApplyTagsAsync(CaptureItem source, CancellationToken cancellationToken)
    {
        var stored = await items.GetAsync(source.Id, cancellationToken) ?? source;
        while (true)
        {
            var (knowledgeOwner, _, scope) = OwnersOf(stored.Owner);
            if (await automaticTags.ApplyAsync(stored, knowledgeOwner, scope, cancellationToken))
            {
                return true;
            }

            var current = await items.GetAsync(source.Id, cancellationToken);
            if (current is null || current.Owner == stored.Owner)
            {
                return false;
            }

            stored = current;
        }
    }

    /// <summary>The owners for an item with this stored owner. D98: the items with no owner belong to the instance owner.</summary>
    private (KnowledgeOwner Knowledge, ItemOwner Items, OwnerScope Scope) OwnersOf(ItemOwner? stored)
    {
        var fallback = instanceOwner.Current;
        var knowledgeOwner = fallback.For(stored);
        var owner = new ItemOwner(knowledgeOwner.Provider, knowledgeOwner.UserId);
        return (knowledgeOwner, owner, new OwnerScope(owner, IncludeUnowned: knowledgeOwner == fallback));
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

        var articles = await steps.LatestStepsAsync([item.Id], PipelineSteps.Articles, cancellationToken);
        var pages = articles.TryGetValue(item.Id, out var article) && article.Status == StepStatus.Done
            ? AutomaticTags.Entries(article.Result, "articles")
                .Where(a => AutomaticTags.Text(a, "status") == ToolStatus.Confirmed)
                .Select(a => (Address: AddressOf(AutomaticTags.Text(a, "url")), Tool: (string?)null))
            : [];

        var own = Canonical(item.Url)?.Key;
        return found.Select(f => (Address: Canonical(f.Url), f.Tool))
            .Concat(pages)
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
                if (AddressOf(AutomaticTags.Text(entry, "url")) is not { } address)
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

    /// <summary>A repository or a video by its canonical address, else the address of a page.</summary>
    private static Address? AddressOf(string? url) => Canonical(url) ?? Page(url);

    private static string? Description(string? videoJson)
    {
        if (videoJson is null)
        {
            return null;
        }

        using var video = JsonDocument.Parse(videoJson);
        return AutomaticTags.Text(video.RootElement, "description");
    }
}
