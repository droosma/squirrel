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

/// <summary>
/// The Capture port. Implements the "Order of writes" of the pipeline contract.
/// <paramref name="steps"/> is the step history; the Azure host has none (D47), and then an item shows its stored steps.
/// <paramref name="readingQueue"/> is the reading queue (D104); the Azure host has none, and then <c>queue</c> is ignored.
/// </summary>
public sealed class CaptureService(ICaptureStore store, IProcessingQueue queue, TimeProvider time, ILogger<CaptureService> logger, IStepStore? steps = null,
    IReadingQueueStore? readingQueue = null, IContentStore? content = null)
{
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
        var items = await WithProblemsAsync(await WithSuggestionsAsync(page.Items, cancellationToken), cancellationToken);

        return new CaptureListResponse(items, page.ContinuationToken);
    }

    public Task<CaptureCounts> CountsAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => store.CountAsync(scope, query, cancellationToken);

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

        return (await WithProblemsAsync(await WithSuggestionsAsync([CaptureListItem.From(item)], cancellationToken), cancellationToken))[0];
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
        return item with { Steps = CaptureStep.LatestPerStep(history), Problem = problem };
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

        await queue.EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Reprocess, fromStep, Lane: fromStep is PipelineSteps.Follow or PipelineSteps.Distil or PipelineSteps.Repos or PipelineSteps.Confirm ? QueueLanes.Knowledge : QueueLanes.For(item.SourceType, item.Url)), cancellationToken);
        return new CaptureResponse(id, item.Status);
    }

    public async Task<TagListResponse> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) =>
        new(await store.ListTagsAsync(scope, cancellationToken));

    /// <summary>The 409 message (D100): it says the id is taken and names no other user's data.</summary>
    private const string IdTakenMessage = "An item with this id already exists for another user. Do not resend this id; drop the entry or capture again with a new id.";
}
