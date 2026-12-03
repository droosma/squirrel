using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

public enum CaptureOutcome
{
    Created,
    Existing,
    Invalid,
}

/// <summary>Result of a capture. Error is set only when Outcome is Invalid. Response is set otherwise.</summary>
public sealed record CaptureResult(CaptureOutcome Outcome, CaptureResponse? Response, ErrorResponse? Error);

/// <summary>
/// The Capture port. Implements the "Order of writes" of the pipeline contract.
/// <paramref name="steps"/> is the step history; the Azure host has none (D47), and then an item shows its stored steps.
/// </summary>
public sealed class CaptureService(ICaptureStore store, IProcessingQueue queue, TimeProvider time, ILogger<CaptureService> logger, IStepStore? steps = null)
{
    public async Task<CaptureResult> CaptureAsync(CaptureRequest? request, CancellationToken cancellationToken)
    {
        if (!CaptureValidator.TryBuildItem(request, time.GetUtcNow(), out var item, out var error))
        {
            return new CaptureResult(CaptureOutcome.Invalid, null, error);
        }

        var created = await store.CreateIfAbsentAsync(item, cancellationToken);
        if (!created.Created)
        {
            return new CaptureResult(CaptureOutcome.Existing, new CaptureResponse(item.Id, created.Status), null);
        }

        try
        {
            await queue.EnqueueAsync(new ProcessingMessage(item.Id, ProcessingReason.Captured), cancellationToken);
        }
        catch (Exception ex)
        {
            // The item is stored. The sweep (D19) re-enqueues items that stay in "captured".
            logger.LogError(ex, "Enqueue failed for capture {ItemId}. The item is stored with status captured.", item.Id);
        }

        return new CaptureResult(CaptureOutcome.Created, new CaptureResponse(item.Id, CaptureStatus.Captured), null);
    }

    public async Task<CaptureListResponse> ListAsync(CaptureQuery query, CancellationToken cancellationToken)
    {
        var page = await store.ListAsync(query, cancellationToken);
        var withSummary = page.Items.Where(i => i.Summary is not null).Select(i => i.Id).ToList();
        var latest = steps is null || withSummary.Count == 0
            ? new Dictionary<string, CaptureStep>()
            : await steps.LatestStepsAsync(withSummary, PipelineSteps.Summarise, cancellationToken);
        var items = page.Items
            .Select(i => latest.TryGetValue(i.Id, out var s) && s.Status == StepStatus.Done ? i with { SuggestedTags = SuggestedTag.FromResult(s.Result) } : i)
            .ToList();

        return new CaptureListResponse(items, page.ContinuationToken);
    }

    /// <summary>Adds the summary step's suggested tags (contract v3). Only an item with a summary can have them; the Azure host has no step store.</summary>
    private async Task<CaptureListItem> WithSuggestionsAsync(CaptureListItem item, CancellationToken cancellationToken)
    {
        if (steps is null || item.Summary is null)
        {
            return item;
        }

        var latest = CaptureStep.LatestPerStep(await steps.ListAsync(item.Id, cancellationToken));
        var summarise = latest.FirstOrDefault(s => s.Step == PipelineSteps.Summarise && s.Status == StepStatus.Done);
        return summarise is null ? item : item with { SuggestedTags = SuggestedTag.FromResult(summarise.Result) };
    }

    /// <summary>Applies the patch. Does not enqueue and does not change the pipeline fields. Null when no item has this id.</summary>
    public async Task<CaptureListItem?> UpdateAsync(string id, CapturePatch patch, CancellationToken cancellationToken) =>
        await store.UpdateAsync(id, item => patch.Apply(item, time.GetUtcNow()), cancellationToken) is { } item
            ? await WithSuggestionsAsync(CaptureListItem.From(item), cancellationToken)
            : null;

    /// <summary>The full item with the latest step result per step name (contract v3). Null when no item has this id.</summary>
    public async Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(id, cancellationToken) is not { } item)
        {
            return null;
        }

        var history = steps is null ? item.Steps : await steps.ListAsync(id, cancellationToken);
        return item with { Steps = CaptureStep.LatestPerStep(history) };
    }

    /// <summary>Hard delete. Queued jobs stay: the worker completes a job whose item does not exist.</summary>
    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken) => store.DeleteAsync(id, cancellationToken);

    /// <summary>Queues the item for the pipeline again (reason reprocess). Does not change the item. Null when no item has this id.</summary>
    public async Task<CaptureResponse?> ReprocessAsync(string id, string? fromStep, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(id, cancellationToken) is not { } item)
        {
            return null;
        }

        await queue.EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Reprocess, fromStep), cancellationToken);
        return new CaptureResponse(id, item.Status);
    }

    public async Task<TagListResponse> ListTagsAsync(CancellationToken cancellationToken) =>
        new(await store.ListTagsAsync(cancellationToken));
}
