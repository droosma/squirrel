using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

public enum CaptureOutcome
{
    Created,
    Existing,

    /// <summary>D100: an item with this id exists for another owner. The endpoint answers 409 id-taken.</summary>
    IdTaken,
    Invalid,
}

/// <summary>Result of a capture. Error is set when Outcome is Invalid or IdTaken. Response is set otherwise.</summary>
public sealed record CaptureResult(CaptureOutcome Outcome, CaptureResponse? Response, ErrorResponse? Error);

public enum ThingAnswerOutcome
{
    Answered,
    NotFound,

    NoGuess,
}

/// <summary>
/// The Capture port. Implements the "Order of writes" of the pipeline contract.
/// <paramref name="steps"/> is the step history; the Azure host has none (D47), and then an item shows its stored steps.
/// <paramref name="knowledge"/> holds the edges between items; the Azure host has none, and then <c>foundVia</c> and <c>related</c> are null.
/// <paramref name="learnings"/> holds the learnings (D928); the Azure host has none, and then the learnings fields are null.
/// <paramref name="extracts"/> holds the entries of the extract kinds; the Azure host has none, and then <c>extracts</c> is null.
/// <paramref name="thingLabels"/> names the kinds of things of this release; without it <c>things</c> and <c>thing</c> are null.
/// <paramref name="readingQueue"/> is the reading queue (D104); the Azure host has none, and then <c>queue</c> is ignored.
/// </summary>
public sealed class CaptureService(ICaptureStore store, IProcessingQueue queue, TimeProvider time, ILogger<CaptureService> logger, IStepStore? steps = null,
    IReadingQueueStore? readingQueue = null, IContentStore? content = null, IKnowledgeStore? knowledge = null, ILearningStore? learnings = null,
    IExtractStore? extracts = null, ExtractKinds? kinds = null, ThingLabels? thingLabels = null, IOverviewStore? overview = null)
{
    public async Task<ThingAnswerOutcome> AnswerThingAsync(OwnerScope scope, string id, ThingAnswerRequest request, CancellationToken cancellationToken)
    {
        if (steps is null || thingLabels is null || await store.GetAsync(scope, id, cancellationToken) is null)
        {
            return ThingAnswerOutcome.NotFound;
        }

        // Another answer can be stored between the read and the write, also by another process: then read again and add this one to it.
        while (true)
        {
            var guess = StoredThing.Of(await LatestAsync(id, PipelineSteps.Things, cancellationToken), await LatestAsync(id, PipelineSteps.Repos, cancellationToken))
                .FirstOrDefault(t => t.Status == ToolStatus.Guess && t.Url == request.Url && t.Is(request.Kind!, request.Name!, request.Maker));
            if (guess is null || !thingLabels.ByKind.ContainsKey(guess.Kind))
            {
                return ThingAnswerOutcome.NoGuess;
            }

            var history = (await steps.ListAsync(id, cancellationToken)).Where(s => s.Step == PipelineSteps.Answers).ToList();
            var earlier = ThingAnswer.Of(history.LastOrDefault());
            var now = CaptureValidator.FormatTimestamp(time.GetUtcNow());
            var answer = new ThingAnswer(guess.Kind, guess.Name, guess.Maker, guess.Url!, guess.Title, request.Answer!,
                earlier.Select(a => a.Seq).DefaultIfEmpty(0).Max() + 1, now);
            List<ThingAnswer> all = [.. earlier.Where(a => !(a.Url == answer.Url && guess.Is(a.Kind, a.Name, a.Maker))), answer];
            var result = JsonSerializer.SerializeToElement(new { answers = all }, SquirrelJson.Options);
            if (await steps.AddIfCountAsync(id, new CaptureStep(PipelineSteps.Answers, "User", "1", StepStatus.Done, now, now, result, null), history.Count, cancellationToken))
            {
                break;
            }

            if (await store.GetAsync(scope, id, cancellationToken) is null)
            {
                return ThingAnswerOutcome.NotFound;
            }
        }

        if (request.Answer == ThingAnswer.Yes)
        {
            await queue.EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Reprocess, Kind: JobKinds.ThingAnswer, Lane: QueueLanes.Knowledge), cancellationToken);
        }

        return ThingAnswerOutcome.Answered;
    }

    private async Task<CaptureStep?> LatestAsync(string itemId, string step, CancellationToken cancellationToken) =>
        (await steps!.LatestStepsAsync([itemId], step, cancellationToken)).GetValueOrDefault(itemId);

    /// <summary>
    /// Captures an item. <paramref name="owner"/> is the caller's (provider, userId): the server sets it on the item
    /// (contract v8, D97), and the id is the dedup key per owner (D100): a retry by the same owner answers
    /// <see cref="CaptureOutcome.Existing"/>, an id that exists for another owner answers <see cref="CaptureOutcome.IdTaken"/>.
    /// </summary>
    public async Task<CaptureResult> CaptureAsync(CaptureRequest? request, ItemOwner owner, CancellationToken cancellationToken)
    {
        if (!CaptureValidator.TryBuildItem(request, time.GetUtcNow(), out var item, out var error, owner))
        {
            return new CaptureResult(CaptureOutcome.Invalid, null, error);
        }

        var created = await store.CreateIfAbsentAsync(item, cancellationToken);
        if (!created.Created)
        {
            // D100: a retry by the same owner keeps the idempotent 200; another owner's id answers 409 id-taken and
            // leaks nothing of the other item. An item with no owner (stored before v8, D98) is a clash for every
            // caller: the service does not know the instance owner, and a 200 would leak the legacy item's status.
            if (created.ExistingOwner != owner)
            {
                return new CaptureResult(CaptureOutcome.IdTaken, null, new ErrorResponse("id-taken", IdTakenMessage));
            }

            // Repairs a queue add that failed on the first attempt. A done entry stays done.
            await QueueNewCaptureAsync(request!, item.Id, async queue =>
            {
                // A new entry of an item that already settled: no run is due that would write its estimate.
                if (await queue.AddIfMissingAsync(owner, item.Id, CancellationToken.None) && content is not null)
                {
                    await ReadingEstimator.WriteIfSettledAsync(store, new OwnerScope(owner, IncludeUnowned: false), item.Id, content, queue, logger);
                }
            });
            return new CaptureResult(CaptureOutcome.Existing, new CaptureResponse(item.Id, created.Status), null);
        }

        // Before the enqueue, so the entry exists when the run settles (pipeline contract, "Order of writes").
        // Not cancellable: the item is stored, so a client disconnect must not leave it out of the queue.
        await QueueNewCaptureAsync(request!, item.Id, queue => queue.AddAsync(owner, item.Id, CancellationToken.None));

        try
        {
            await queue.EnqueueAsync(new ProcessingMessage(item.Id, ProcessingReason.Captured, Lane: QueueLanes.For(item.SourceType, item.Url)), cancellationToken);
        }
        catch (Exception ex)
        {
            // The item is stored. The sweep (D19) re-enqueues items that stay in "captured".
            logger.LogError(ex, "Enqueue failed for capture {ItemId}. The item is stored with status captured.", item.Id);
        }

        return new CaptureResult(CaptureOutcome.Created, new CaptureResponse(item.Id, CaptureStatus.Captured), null);
    }

    /// <summary>Writes the queue entry of a stored capture, unless the host has no reading queue or the body has <c>queue: false</c>. A failure does not fail the capture.</summary>
    private async Task QueueNewCaptureAsync(CaptureRequest request, string itemId, Func<IReadingQueueStore, Task> add)
    {
        if (readingQueue is null || request.Queue == false)
        {
            return;
        }

        try
        {
            await add(readingQueue);
        }
        catch (Exception ex)
        {
            // The item is stored. A retry of the capture, or POST /api/captures/{id}/queue, adds it later.
            logger.LogError(ex, "Adding capture {ItemId} to the reading queue failed. The item is stored.", itemId);
        }
    }

    public async Task<CaptureListResponse> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken)
    {
        var page = await store.ListAsync(scope, query, cancellationToken);
        var items = await WithReadFieldsAsync(scope, page.Items, cancellationToken);

        return new CaptureListResponse(items, page.ContinuationToken);
    }

    public bool HasOverview => overview is not null;

    public async Task<OverviewResponse> OverviewAsync(OwnerScope scope, CaptureQuery query, string? via, CancellationToken cancellationToken)
    {
        var page = await overview!.ListAsync(scope, query, via, cancellationToken);
        var ids = page.Rows.Select(r => r.Item.Id).ToList();
        var queued = readingQueue is null || ids.Count == 0 ? null : await readingQueue.StatesAsync(scope.Owner, ids, cancellationToken);
        var learned = learnings is null || ids.Count == 0 ? null : await learnings.CountForItemsAsync(KnowledgeOwnerOf(scope), ids, cancellationToken);
        var posts = page.Rows.Where(r => r.Made.Count > 0).Select(r => r.Item.Id).ToList();
        var found = steps is null || posts.Count == 0 ? null : await steps.LatestStepsAsync(posts, PipelineSteps.Found, cancellationToken);
        var entries = page.Rows.Select(row =>
        {
            var item = row.Item;
            var entry = queued?.GetValueOrDefault(item.Id);
            return new OverviewEntry(item.Id, item.Url, item.SourceType, item.CapturedAt, item.DisplayTitle ?? item.Title, OverviewState.Of(item.Status),
                entry?.Estimate is { } estimate ? Math.Max(1, (int)Math.Round(estimate.Seconds / 60d, MidpointRounding.AwayFromZero)) : null,
                learned?.GetValueOrDefault(item.Id)?.NewOpen ?? 0, entry?.Unread == true, MadeOf(row.Made, found?.GetValueOrDefault(item.Id)), row.Via, item.Summary);
        }).ToList();
        return new OverviewResponse(entries, page.ContinuationToken);
    }

    private static OverviewMade? MadeOf(IReadOnlyList<OverviewNode> finds, CaptureStep? found)
    {
        if (finds.Count == 0)
        {
            return null;
        }

        var things = FoundThing.Of(found).DistinctBy(f => f.ItemId).ToDictionary(f => f.ItemId, StringComparer.Ordinal);
        var kinds = finds.Select(f => MadeKind.Of(things.GetValueOrDefault(f.Id)?.Kind, f)).Distinct().ToList();
        return new OverviewMade(finds.Count, kinds is [var only] ? only : MadeKind.Mixed,
            finds.Take(OverviewMade.MaxNames).Select(f => things.GetValueOrDefault(f.Id)?.Name ?? f.Title ?? f.Url).ToList());
    }

    public Task<CaptureCounts> CountsAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => store.CountAsync(scope, query, cancellationToken);

    /// <summary>The fields of a list item that are read when it is returned.</summary>
    private async Task<IReadOnlyList<CaptureListItem>> WithReadFieldsAsync(OwnerScope scope, IReadOnlyList<CaptureListItem> items, CancellationToken cancellationToken) =>
        await WithLearningCountsAsync(scope, await WithFoundViaAsync(scope, await WithThingsAsync(scope, await WithToolsAsync(await WithProblemsAsync(await WithSuggestionsAsync(items, cancellationToken), cancellationToken), cancellationToken), cancellationToken), cancellationToken), cancellationToken);

    /// <summary>Adds <c>learningCount</c> and <c>knownLearnings</c> (contract v23), with one learning-store call and at most one step-store call for the page.</summary>
    private async Task<IReadOnlyList<CaptureListItem>> WithLearningCountsAsync(OwnerScope scope, IReadOnlyList<CaptureListItem> items, CancellationToken cancellationToken)
    {
        if (learnings is null || items.Count == 0)
        {
            return items;
        }

        var counts = await learnings.CountForItemsAsync(KnowledgeOwnerOf(scope), items.Select(i => i.Id).ToList(), cancellationToken);
        var unknown = items.Where(i => SourceTypes.HasLearnings(i.SourceType) && !counts.ContainsKey(i.Id)).Select(i => i.Id).ToList();
        var latest = steps is null || unknown.Count == 0 ? null : await steps.LatestStepsAsync(unknown, PipelineSteps.Learnings, cancellationToken);
        return items.Select(i => counts.TryGetValue(i.Id, out var c) ? i with { LearningCount = c.Total, KnownLearnings = c.Known }
            : !SourceTypes.HasLearnings(i.SourceType) || WasRead(latest?.GetValueOrDefault(i.Id)) ? i with { LearningCount = 0, KnownLearnings = 0 }
            : i).ToList();
    }

    private static bool WasRead(CaptureStep? step) =>
        step is { Status: StepStatus.Done } && !(step.Result is { ValueKind: JsonValueKind.Object } result && result.TryGetProperty("error", out _));

    /// <summary><c>learnings</c> (contract v23) of one item, the new ones first. Null when the item was not read for learnings.</summary>
    private async Task<IReadOnlyList<ItemLearningView>?> LearningsOfAsync(OwnerScope scope, CaptureItem item, CaptureStep? step, CancellationToken cancellationToken)
    {
        if (learnings is null)
        {
            return null;
        }

        var found = await learnings.ListForItemAsync(KnowledgeOwnerOf(scope), item.Id, cancellationToken);
        if (found.Count == 0 && SourceTypes.HasLearnings(item.SourceType) && !WasRead(step))
        {
            return null;
        }

        return found.Select(l => new ItemLearningView(l.Id, l.Text, l.Why, l.How, l.Links, l.Item!.IsNew, l.Done)).OrderByDescending(l => l.IsNew).ToList();
    }

    /// <summary>Adds <c>tools</c> (contract v17), with one step-store call for all items. Only the repos step of an instagram or youtube item finds any.</summary>
    private async Task<IReadOnlyList<CaptureListItem>> WithToolsAsync(IReadOnlyList<CaptureListItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Where(i => i.SourceType is SourceTypes.Instagram or SourceTypes.YouTube).Select(i => i.Id).ToList();
        if (steps is null || ids.Count == 0)
        {
            return items;
        }

        var latest = await steps.LatestStepsAsync(ids, PipelineSteps.Repos, cancellationToken);
        return items.Select(i => latest.TryGetValue(i.Id, out var s) ? i with { Tools = ToolsOf(s) } : i).ToList();
    }

    private static IReadOnlyList<ToolInfo>? ToolsOf(CaptureStep? repos) => repos?.Status == StepStatus.Done ? ToolInfo.FromResult(repos.Result) : null;

    private sealed record PostFinds(IReadOnlyList<StoredThing> Things, IReadOnlyList<FoundThing> Found, IReadOnlyList<ThingAnswer> Answers, CaptureStep? FoundStep);

    /// <summary>The things of each post and the items that they got, with one step-store call for each of the four steps.</summary>
    private async Task<IReadOnlyDictionary<string, PostFinds>> PostFindsAsync(IReadOnlyCollection<string> postIds, CancellationToken cancellationToken)
    {
        if (steps is null || thingLabels is null || postIds.Count == 0)
        {
            return new Dictionary<string, PostFinds>();
        }

        var things = await steps.LatestStepsAsync(postIds, PipelineSteps.Things, cancellationToken);
        var repos = await steps.LatestStepsAsync(postIds, PipelineSteps.Repos, cancellationToken);
        var found = await steps.LatestStepsAsync(postIds, PipelineSteps.Found, cancellationToken);
        var answers = await steps.LatestStepsAsync(postIds, PipelineSteps.Answers, cancellationToken);
        return postIds.ToDictionary(id => id,
            id => new PostFinds(StoredThing.Of(things.GetValueOrDefault(id), repos.GetValueOrDefault(id), answers.GetValueOrDefault(id)), FoundThing.Of(found.GetValueOrDefault(id)), ThingAnswer.Of(answers.GetValueOrDefault(id)), found.GetValueOrDefault(id)),
            StringComparer.Ordinal);
    }

    /// <summary>Adds <c>things</c> (contract v32). Only an instagram or youtube item has any.</summary>
    private async Task<IReadOnlyList<CaptureListItem>> WithThingsAsync(OwnerScope scope, IReadOnlyList<CaptureListItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Where(i => i.SourceType is SourceTypes.Instagram or SourceTypes.YouTube).Select(i => i.Id).ToList();
        var posts = await PostFindsAsync(ids, cancellationToken);
        var existing = await FoundItemsThereAsync(scope, posts.Values, cancellationToken);
        return items.Select(item => posts.TryGetValue(item.Id, out var post) ? item with { Things = ThingsOf(post, existing), Links = LinksOf(item.Links, post) } : item).ToList();
    }

    private static IReadOnlyList<ItemLink>? LinksOf(IReadOnlyList<ItemLink>? links, PostFinds? post)
    {
        static string Key(string url) => url.TrimEnd('/');
        var rejected = post?.Answers.Where(a => a.Answer == ThingAnswer.No).Select(a => Key(a.Url)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return rejected is { Count: > 0 } ? links?.Where(l => !rejected.Contains(Key(l.Url))).ToList() : links;
    }

    private async Task<IReadOnlySet<string>> FoundItemsThereAsync(OwnerScope scope, IEnumerable<PostFinds> posts, CancellationToken cancellationToken)
    {
        var ids = posts.SelectMany(p => p.Found).Select(f => f.ItemId).Distinct(StringComparer.Ordinal).ToList();
        return ids.Count == 0 ? new HashSet<string>() : await store.ExistingIdsAsync(scope, ids, cancellationToken);
    }

    private IReadOnlyList<ThingInfo>? ThingsOf(PostFinds post, IReadOnlySet<string> existing)
    {
        var things = new List<ThingInfo>();
        foreach (var thing in post.Things)
        {
            if (!thingLabels!.ByKind.TryGetValue(thing.Kind, out var label))
            {
                continue;
            }

            var itemId = post.Found.FirstOrDefault(f => thing.Is(f.Kind, f.Name, f.Maker))?.ItemId;
            if (itemId is not null && !existing.Contains(itemId))
            {
                itemId = null;
            }

            var wait = itemId is null ? thing.Waiting(post.Answers, post.FoundStep, time.GetUtcNow()) : null;
            things.Add(new ThingInfo(thing.Kind, label, thing.Name, thing.Maker, thing.Said, thing.Rating, thing.Seen, thing.Status, thing.Url,
                thing.Title, thing.Details, itemId, wait is not null, wait is { DailyLimit: true } ? FoundSkips.DailyLimit : null));
        }

        return things.Count == 0 ? null : things;
    }

    /// <summary>The thing of the post that the item with this id is of, or null.</summary>
    private static StoredThing? ThingOf(PostFinds? post, string itemId) =>
        post?.Found.Where(f => f.ItemId == itemId).Select(f => post.Things.FirstOrDefault(t => t.Is(f.Kind, f.Name, f.Maker))).FirstOrDefault(t => t is not null);

    /// <summary>Adds <c>foundVia</c> (contract v17) to the found items, with one edge call for the page.</summary>
    private async Task<IReadOnlyList<CaptureListItem>> WithFoundViaAsync(OwnerScope scope, IReadOnlyList<CaptureListItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Where(i => i.Client == CaptureClients.Found).Select(i => i.Id).ToList();
        if (knowledge is null || ids.Count == 0)
        {
            return items;
        }

        var edges = (await knowledge.ListItemEdgesAsync(KnowledgeOwnerOf(scope), ids, cancellationToken)).ToLookup(e => e.ToId, e => e.FromId);
        var sources = new Dictionary<string, CaptureItem?>(StringComparer.Ordinal);
        var result = new List<CaptureListItem>(items.Count);
        foreach (var item in items)
        {
            FoundVia? foundVia = null;
            if (item.Client == CaptureClients.Found)
            {
                // Oldest first: the first source that still exists.
                foreach (var sourceId in edges[item.Id])
                {
                    if (!sources.TryGetValue(sourceId, out var source))
                    {
                        sources[sourceId] = source = await store.GetAsync(scope, sourceId, cancellationToken);
                    }

                    if (source is not null)
                    {
                        foundVia = new FoundVia(source.Id, Heading(source));
                        break;
                    }
                }
            }

            result.Add(item with { FoundVia = foundVia });
        }

        return result;
    }

    /// <summary><c>foundVia</c>, <c>related</c> and <c>thing</c> (contract v17, v25, v32) of one item. Only items in <paramref name="scope"/> are named.</summary>
    private async Task<(FoundVia? FoundVia, IReadOnlyList<RelatedItem>? Related, ItemThing? Thing)> ConnectionsAsync(OwnerScope scope, CaptureItem item, IReadOnlyList<CaptureStep> latest, CancellationToken cancellationToken)
    {
        if (knowledge is null)
        {
            return (null, null, null);
        }

        FoundVia? foundVia = null;
        var related = new List<RelatedItem>();
        var facts = ConfirmedFacts(latest);
        ItemThing? itemThing = null;
        var edges = await knowledge.ListItemEdgesAsync(KnowledgeOwnerOf(scope), [item.Id], cancellationToken);
        var posts = await PostFindsAsync(edges.Select(e => e.FromId).Distinct().ToList(), cancellationToken);
        foreach (var edge in edges)
        {
            var mentions = edge.FromId == item.Id;
            var needsFoundVia = !mentions && foundVia is null && item.Client == CaptureClients.Found;
            var needsThing = !mentions && itemThing is null && ThingOf(posts.GetValueOrDefault(edge.FromId), item.Id) is not null;
            if (related.Count >= ItemRelation.MaxRelated && !needsFoundVia && !needsThing)
            {
                continue;
            }

            if (await store.GetAsync(scope, mentions ? edge.ToId : edge.FromId, cancellationToken) is not { } other)
            {
                continue;
            }

            if (needsFoundVia)
            {
                foundVia = new FoundVia(other.Id, Heading(other));
            }

            var said = ThingOf(posts.GetValueOrDefault(edge.FromId), edge.ToId);
            if (needsThing && thingLabels!.ByKind.TryGetValue(said!.Kind, out var label))
            {
                itemThing = new ItemThing(said.Kind, label, said.Name, said.Maker, said.Details);
            }

            if (related.Count < ItemRelation.MaxRelated)
            {
                related.Add(new RelatedItem(other.Id, Heading(other), other.Url, other.SourceType, mentions ? ItemRelation.Mentions : ItemRelation.MentionedBy,
                    null, other.CapturedAt, mentions && PageAddress.Page(other.Url) is { } address && facts.TryGetValue(address.Key, out var count) ? count : null, said?.Said, said?.Rating));
            }
        }

        if (related.Count == 0)
        {
            return (foundVia, null, itemThing);
        }

        var names = await knowledge.ListCreatorNamesAsync(KnowledgeOwnerOf(scope), [.. related.Select(r => r.Id)], cancellationToken);
        return (foundVia, related.Select(r => r with { Creator = names.GetValueOrDefault(r.Id) }).ToList(), itemThing);
    }

    /// <summary>
    /// The facts of each confirmed address, from the things of the latest <c>things</c> result and from the <c>articles</c> result of an
    /// earlier release that no later run replaced. Stored data is checked again.
    /// </summary>
    private static Dictionary<string, int> ConfirmedFacts(IReadOnlyList<CaptureStep> latest)
    {
        var facts = new Dictionary<string, int>(StringComparer.Ordinal);
        var things = latest.FirstOrDefault(s => s.Step == PipelineSteps.Things);
        foreach (var thing in StoredThing.Of(things, null))
        {
            if (thing.Status == ToolStatus.Confirmed && thing.Details.TryGetValue("facts", out var found))
            {
                Add(thing.Url, found);
            }
        }

        if (!StoredThing.ReplacesArticles(things)
            && latest.FirstOrDefault(s => s.Step == PipelineSteps.Articles) is { Status: StepStatus.Done, Result: { ValueKind: JsonValueKind.Object } root }
            && root.TryGetProperty("articles", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var article in array.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object))
            {
                if (article.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == ToolStatus.Confirmed
                    && article.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
                    && article.TryGetProperty("facts", out var found))
                {
                    Add(url.GetString(), found);
                }
            }
        }

        return facts;

        void Add(string? url, JsonElement value)
        {
            if (PageAddress.Page(url) is { } address && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count > 0)
            {
                facts[address.Key] = Math.Max(count, facts.GetValueOrDefault(address.Key));
            }
        }
    }

    private static KnowledgeOwner KnowledgeOwnerOf(OwnerScope scope) => new(scope.Owner.Provider, scope.Owner.UserId);

    private static string? Heading(CaptureItem item) => item.DisplayTitle ?? item.Title;

    /// <summary>Adds the summary step's suggested tags (contract v3), with one step-store call for all items. Only an item with a summary can have them; the Azure host has no step store.</summary>
    private async Task<IReadOnlyList<CaptureListItem>> WithSuggestionsAsync(IReadOnlyList<CaptureListItem> items, CancellationToken cancellationToken)
    {
        if (steps is null)
        {
            return items;
        }

        var ids = items.Where(i => i.Summary is not null).Select(i => i.Id).ToList();
        var latest = await steps.LatestStepsAsync(ids, PipelineSteps.Summarise, cancellationToken);
        return items
            .Select(i => latest.TryGetValue(i.Id, out var s) && s.Status == StepStatus.Done
                ? i with { SuggestedTags = SuggestedTag.FromResult(s.Result) }
                : i)
            .ToList();
    }

    /// <summary>Adds <c>problem</c> (contract v5) to rows with a problem status, with one step-store call for the page. Null elsewhere and on hosts with no step store.</summary>
    private async Task<IReadOnlyList<CaptureListItem>> WithProblemsAsync(IReadOnlyList<CaptureListItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Where(i => ProblemInfo.IsProblemStatus(i.Status)).Select(i => i.Id).ToList();
        if (steps is null || ids.Count == 0)
        {
            return items;
        }

        var latest = await steps.LatestProblemStepsAsync(ids, cancellationToken);
        return items.Select(i => latest.TryGetValue(i.Id, out var s) ? i with { Problem = ProblemInfo.From(s) } : i).ToList();
    }

    /// <summary>
    /// Applies the patch. Does not enqueue and does not change the pipeline fields. Null when no item has this id.
    /// <c>archived: true</c> also marks the caller's reading queue entry done, also when the item was already archived.
    /// </summary>
    public async Task<CaptureListItem?> UpdateAsync(OwnerScope scope, string id, CapturePatch patch, CancellationToken cancellationToken)
    {
        if (await store.UpdateAsync(scope, id, item => patch.Apply(item, time.GetUtcNow()), cancellationToken) is not { } item)
        {
            return null;
        }

        if (readingQueue is not null && patch.Archived == true)
        {
            // Not cancellable: the item is archived, so a client disconnect must not leave it unread.
            await readingQueue.MarkDoneAsync(scope.Owner, id, CancellationToken.None);
        }

        return (await WithReadFieldsAsync(scope, [CaptureListItem.From(item)], cancellationToken))[0];
    }

    /// <summary>The full item with the latest step result per step name (contract v3). Null when no item has this id.</summary>
    public async Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(scope, id, cancellationToken) is not { } item)
        {
            return null;
        }

        var history = steps is null ? item.Steps : await steps.ListAsync(id, cancellationToken);
        var problem = steps is not null && ProblemInfo.IsProblemStatus(item.Status)
            && (await steps.LatestProblemStepsAsync([id], cancellationToken)).TryGetValue(id, out var s) ? ProblemInfo.From(s) : null;
        var latest = CaptureStep.LatestPerStep(history);
        var (foundVia, related, thing) = await ConnectionsAsync(scope, item, latest, cancellationToken);
        var tools = steps is null ? null : ToolsOf(latest.FirstOrDefault(x => x.Step == PipelineSteps.Repos));
        var post = (await PostFindsAsync(item.SourceType is SourceTypes.Instagram or SourceTypes.YouTube ? [id] : [], cancellationToken))
            .GetValueOrDefault(id);
        var things = post is not null
            ? ThingsOf(post, await FoundItemsThereAsync(scope, [post], cancellationToken))
            : null;
        var learned = await LearningsOfAsync(scope, item, latest.FirstOrDefault(x => x.Step == PipelineSteps.Learnings), cancellationToken);
        var creator = knowledge is null ? null : await knowledge.GetCreatorAsync(scope, id, cancellationToken);
        var topics = knowledge is null ? [] : await knowledge.ListTopicsOfItemAsync(new KnowledgeOwner(scope.Owner.Provider, scope.Owner.UserId), id, cancellationToken);
        return item with
        {
            Topics = topics,
            Steps = latest,
            Problem = problem,
            Tools = tools,
            Things = things,
            Links = LinksOf(item.Links, post),
            Thing = thing,
            FoundVia = foundVia,
            Related = related,
            Learnings = learned,
            KnownLearnings = learned?.Count(l => !l.IsNew),
            Creator = creator,
            Extracts = await ExtractsOfAsync(id, cancellationToken),
            HasText = content is not null && (await ItemText.ItemIdsAsync(content, [(id, item.SourceType)], cancellationToken)).Contains(id),
        };
    }

    /// <summary>The stored reading version of the item, or null when it has none. <c>Found</c> is false when no item has this id.</summary>
    public async Task<(bool Found, string? Reading)> GetTextAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(scope, id, cancellationToken) is not { } item)
        {
            return (false, null);
        }

        var reading = content is not null && item.SourceType == SourceTypes.Web ? await content.ReadAsync(id, Artifacts.Reading, cancellationToken) : null;
        return (true, string.IsNullOrEmpty(reading) ? null : reading);
    }

    /// <summary><c>extracts</c> (contract v27): the kinds of this release that have entries, in the order of the list.</summary>
    private async Task<IReadOnlyList<ItemExtractGroup>?> ExtractsOfAsync(string itemId, CancellationToken cancellationToken)
    {
        if (extracts is null)
        {
            return null;
        }

        var stored = (await extracts.ListAsync(itemId, cancellationToken)).ToLookup(e => e.Kind, e => new ExtractEntry(e.Text, e.Detail, e.Quote), StringComparer.Ordinal);
        return (kinds ?? ExtractKinds.Default).All.Where(k => stored.Contains(k.Name))
            .Select(k => new ItemExtractGroup(k.Name, k.Label, stored[k.Name].ToList())).ToList();
    }

    /// <summary>Hard delete. Queued jobs stay: the worker completes a job whose item does not exist.</summary>
    public Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken) => store.DeleteAsync(scope, id, cancellationToken);

    /// <summary>Queues the item for the pipeline again (reason reprocess). Does not change the item. Null when no item has this id.</summary>
    public async Task<CaptureResponse?> ReprocessAsync(OwnerScope scope, string id, string? fromStep, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(scope, id, cancellationToken) is not { } item)
        {
            return null;
        }

        await queue.EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Reprocess, fromStep, Lane: PipelineSteps.IsKnowledge(fromStep) ? QueueLanes.Knowledge : QueueLanes.For(item.SourceType, item.Url)), cancellationToken);
        return new CaptureResponse(id, item.Status);
    }

    public async Task<TagListResponse> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) =>
        new(await store.ListTagsAsync(scope, cancellationToken));

    /// <summary>The 409 message (D100): it says the id is taken and names no other user's data.</summary>
    private const string IdTakenMessage = "An item with this id already exists for another user. Do not resend this id; drop the entry or capture again with a new id.";
}
