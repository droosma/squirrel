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
    public int MaxPerItem { get; set; } = 20;

    /// <summary>The most items made per UTC day. The count is in worker memory.</summary>
    public int MaxPerDay { get; set; } = 100;
}

/// <summary>
/// Found step (D134, docs/pipeline-contract.md "Found items" and "Items of things"): makes items of the things, videos, repositories and articles that an <c>instagram</c> or
/// <c>youtube</c> item presents, and adds a <c>mentions</c> edge to each. An item of the owner with the same address is used as it is.
/// A found item never enters the reading queue. A guess makes no item. It also applies the automatic tags, once for each item (D136).
/// </summary>
public sealed class FoundItems(
    ICaptureStore items, IStepStore steps, IContentStore content, IProcessingQueue queue, IKnowledgeStore knowledge, FallbackOwner instanceOwner,
    FoundOptions options, TimeProvider time, ILogger<FoundItems> logger, IReadOnlyList<ThingKind> kinds) : IHandler
{
    /// <summary>The <c>client</c> of a found item.</summary>
    public const string Client = CaptureClients.Found;

    private const string Limit = "limit";
    private const string Deleted = "deleted";
    private readonly AutomaticTags automaticTags = new(items, steps, knowledge, kinds);

    private DateOnly day;
    private int madeToday;

    public string Step => PipelineSteps.Found;

    public string Name => "FoundItems";

    public string Version => "6";

    public string Configuration => $"enabled={options.Enabled}\nmaxPerItem={options.MaxPerItem}\nmaxPerDay={options.MaxPerDay}";

    public IReadOnlyList<string> Inputs => [Artifacts.Text];

    public bool CanHandle(CaptureItem item) => true;

    private sealed record Earlier(HashSet<string> Known, HashSet<string> Made, bool TagsApplied);

    /// <summary>An address that gets an item, with its thing when it is one of a thing.</summary>
    private sealed record Wanted(Address Address, StoredThing? Thing = null, ThingKind? Kind = null);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var source = context.Item;
        var results = new JsonArray();
        var finds = options.Enabled && source.SourceType is SourceTypes.Instagram or SourceTypes.YouTube;
        // Read once: the result names the last answer that this run saw.
        var answers = (await steps.LatestStepsAsync([source.Id], PipelineSteps.Answers, cancellationToken)).GetValueOrDefault(source.Id);
        var seen = ThingAnswer.Of(answers).Select(a => (long?)a.Seq).Max();
        var wanted = finds ? await WantedAsync(context, answers, cancellationToken) : [];
        var earlier = await EarlierAsync(source.Id, cancellationToken);
        var made = earlier.Made;
        var tagsApplied = earlier.TagsApplied;

        try
        {
            foreach (var (address, thing, kind) in wanted)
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
                await context.ConfirmLeaseAsync(cancellationToken);

                var created = false;
                string? skipped = null;
                var id = await AddressItems.FindAsync(items, scope, address, source.Id, cancellationToken);
                var thingId = kind?.MakesItem == MakesItem.Named && thing!.Maker is { } maker
                    ? AddressItems.IdForThing(owner, kind.Name, thing.Name, maker)
                    : null;
                if (id is null && thingId is not null && await items.GetAsync(scope, thingId, cancellationToken) is not null)
                {
                    id = thingId;
                }

                var content = thing is null ? null : ContentOf(thing, kind!, address);
                if (id is null)
                {
                    skipped = earlier.Known.Contains(address.Key) || (thingId is not null && earlier.Known.Contains(thingId)) ? Deleted
                        : made.Count >= options.MaxPerItem ? Limit
                        : MadeToday() >= options.MaxPerDay ? FoundSkips.DailyLimit
                        : null;
                    if (skipped is null)
                    {
                        var item = AddressItems.New(owner, address, Client, time.GetUtcNow());
                        item = item with { Id = thingId ?? item.Id, Title = content is null ? null : TitleOf(thing!) };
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

                // Before the job: the run of the item reads this text in place of the page.
                var written = id is not null && content is not null ? await WriteContentAsync(id, content, created, cancellationToken) : ContentWrite.None;

                results.Add(new JsonObject
                {
                    ["url"] = address.Url, ["itemId"] = id, ["kind"] = thing?.Kind, ["name"] = thing?.Name, ["maker"] = thing?.Maker,
                    ["created"] = created, ["skipped"] = skipped,
                });

                if (id is not null)
                {
                    await knowledge.AddLinkAsync(knowledgeOwner, new KnowledgeLink(KnowledgeModel.Mentions, source.Id, id, "model", source.Id), cancellationToken);
                }

                if (created || written == ContentWrite.Missing)
                {
                    await EnqueueAsync(id!, address, cancellationToken);
                }
                else if (written == ContentWrite.Upgraded)
                {
                    await queue.EnqueueAsync(Message(id!, address, ProcessingReason.Reprocess, PipelineSteps.Fetch), cancellationToken);
                }
            }

            // Last, so a run that stops before this leaves the tags to the retry.
            if (!tagsApplied)
            {
                await context.ConfirmLeaseAsync(cancellationToken);
                tagsApplied = await ApplyTagsAsync(source, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            await KeepProgressAsync(context, Result(results, tagsApplied, seen), results.Count, ex);
            throw;
        }

        return StepOutcome.Done(Result(results, tagsApplied, seen));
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

    private static JsonObject Result(JsonArray found, bool tagsApplied, long? answersSeen)
    {
        var result = new JsonObject { ["found"] = found };
        if (answersSeen is { } seen)
        {
            result[FoundSkips.AnswersSeen] = seen;
        }

        if (tagsApplied)
        {
            result["tagsApplied"] = true;
        }

        return result;
    }

    /// <summary>
    /// A run that stops half way, also by a cancel, stores what it did as a failed result. So a retry counts the items made for the limit of the item.
    /// </summary>
    private async Task KeepProgressAsync(PipelineContext context, JsonObject progress, int count, Exception error)
    {
        var itemId = context.Item.Id;
        if (count == 0)
        {
            return;
        }

        var now = CaptureValidator.FormatTimestamp(time.GetUtcNow());
        var result = JsonSerializer.SerializeToElement(progress);
        try
        {
            await context.ConfirmLeaseAsync(CancellationToken.None);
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
        try
        {
            await queue.EnqueueAsync(Message(id, address, ProcessingReason.Captured), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Enqueue failed for found item {ItemId}. The item is stored with status captured.", id);
        }
    }

    private static ProcessingMessage Message(string id, Address address, string reason, string? fromStep = null) =>
        new(id, reason, fromStep, Lane: QueueLanes.For(SourceTypes.FromUrl(address.Url), address.Url));

    private int MadeToday()
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (today != day)
        {
            (day, madeToday) = (today, 0);
        }

        return madeToday;
    }

    private enum ContentWrite
    {
        None,
        Missing,
        Upgraded,
    }

    /// <summary>
    /// The new item gets the text. An earlier item gets it when a stop left it without, or when its text was made by Squirrel and the thing now
    /// has a text of its own. An item whose last run read a made text, while the stored text is not made, still needs the run of that upgrade.
    /// </summary>
    private async Task<ContentWrite> WriteContentAsync(string id, ThingContent thing, bool created, CancellationToken cancellationToken)
    {
        var write = ContentWrite.None;
        if (!created)
        {
            if (await content.ReadAsync(id, Artifacts.Thing, cancellationToken) is { } stored)
            {
                if (JsonSerializer.Deserialize<ThingContent>(stored, SquirrelJson.Options) is not { Made: true })
                {
                    return await RanWithMadeTextAsync(id, cancellationToken) ? ContentWrite.Upgraded : ContentWrite.None;
                }

                if (thing.Made)
                {
                    return ContentWrite.None;
                }

                write = ContentWrite.Upgraded;
            }
            else if (await items.GetAsync(id, cancellationToken) is { Client: Client, Status: CaptureStatus.Captured, Text: null })
            {
                write = ContentWrite.Missing;
            }
            else
            {
                return ContentWrite.None;
            }
        }

        return await content.SaveAsync(id, Artifacts.Thing, JsonSerializer.Serialize(thing, SquirrelJson.Options), cancellationToken) ? write : ContentWrite.None;
    }

    private async Task<bool> RanWithMadeTextAsync(string id, CancellationToken cancellationToken) =>
        (await steps.LatestStepsAsync([id], PipelineSteps.Extract, cancellationToken)).GetValueOrDefault(id)?.Result is { ValueKind: JsonValueKind.Object } result
        && result.TryGetProperty("made", out var made) && made.ValueKind == JsonValueKind.True;

    private static ThingContent? ContentOf(StoredThing thing, ThingKind kind, Address address)
    {
        if (thing is { Status: ToolStatus.Confirmed, Text: { } text })
        {
            return new ThingContent(kind.Name, text, Made: false);
        }

        if (kind.MakesItem != MakesItem.Named || Page(thing.Search)?.Key != address.Key)
        {
            return null;
        }

        string?[] lines = [thing.Name, thing.Maker is null ? null : $"by {thing.Maker}", thing.Said];
        return new ThingContent(kind.Name, string.Join('\n', lines.OfType<string>()), Made: true);
    }

    private static string? TitleOf(StoredThing thing) => CaptureValidator.Truncate(thing.Title ?? thing.Name, CaptureValidator.MaxTitleLength);

    /// <summary>The things of the post that get an item ("Items of things"), in the order of the post.</summary>
    private async Task<(List<Wanted> Wanted, bool ReplacesArticles)> ThingsAsync(string itemId, CaptureStep? answers, CancellationToken cancellationToken)
    {
        var things = await steps.LatestStepsAsync([itemId], PipelineSteps.Things, cancellationToken);
        var repos = await steps.LatestStepsAsync([itemId], PipelineSteps.Repos, cancellationToken);
        var wanted = new List<Wanted>();
        foreach (var thing in StoredThing.Of(things.GetValueOrDefault(itemId), repos.GetValueOrDefault(itemId), answers))
        {
            var kind = kinds.FirstOrDefault(k => k.Name == thing.Kind);
            var address = kind is null ? null
                : thing.Status == ToolStatus.Confirmed ? AddressOf(thing.Url)
                : kind.MakesItem == MakesItem.Named && thing.Maker is not null ? Page(thing.Search)
                : null;
            if (address is not null)
            {
                wanted.Add(new Wanted(address, thing, kind));
            }
        }

        return (wanted, StoredThing.ReplacesArticles(things.GetValueOrDefault(itemId)));
    }

    /// <summary>What gets an item, each address once: the things, then confirmed links and the URLs of the text, then the confirmed articles of an earlier release.</summary>
    private async Task<List<Wanted>> WantedAsync(PipelineContext context, CaptureStep? answers, CancellationToken cancellationToken)
    {
        var item = context.Item;
        var found = new List<string>();
        var (things, replacesArticles) = await ThingsAsync(item.Id, answers, cancellationToken);

        if (item.SourceType == SourceTypes.Instagram)
        {
            found.AddRange((context.Links ?? item.Links ?? []).Where(l => l.Status == LinkStatus.Confirmed).Select(l => l.Url));
            found.AddRange(Urls(context.Text));
        }
        else
        {
            // Only the description, not the transcript.
            found.AddRange(Urls(Description(await content.ReadAsync(item.Id, Artifacts.VideoJson, cancellationToken)))
                // By the parsed address: a video URL can name github.com in its query, and a description gives no further video (two hops).
                .Where(u => Canonical(u)?.Key.StartsWith(GitHubKey, StringComparison.Ordinal) == true));
        }

        var articles = await steps.LatestStepsAsync([item.Id], PipelineSteps.Articles, cancellationToken);
        var pages = !replacesArticles && articles.TryGetValue(item.Id, out var article) && article.Status == StepStatus.Done
            ? AutomaticTags.Entries(article.Result, "articles")
                .Where(a => AutomaticTags.Text(a, "status") == ToolStatus.Confirmed)
                .Select(a => AddressOf(AutomaticTags.Text(a, "url")))
            : [];

        var own = Canonical(item.Url)?.Key;
        var ofThings = things.Select(t => t.Address.Key).ToHashSet(StringComparer.Ordinal);
        var others = found.Select(Canonical).Concat(pages)
            .OfType<Address>()
            .Where(a => !ofThings.Contains(a.Key))
            .DistinctBy(a => a.Key)
            .Select(a => new Wanted(a));
        return things.Concat(others).Where(w => w.Address.Key != own).ToList();
    }

    /// <summary>The addresses and item ids that earlier results of this item list with an item or as deleted, and those it made an item for.</summary>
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

                var itemIdOfEntry = AutomaticTags.Text(entry, "itemId");
                if (itemIdOfEntry is not null || AutomaticTags.Text(entry, "skipped") == Deleted)
                {
                    earlier.Known.Add(address.Key);
                }

                if (itemIdOfEntry is not null)
                {
                    earlier.Known.Add(itemIdOfEntry);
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
