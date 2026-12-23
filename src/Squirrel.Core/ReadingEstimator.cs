using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>
/// Writes the time estimate of an item to its queue entries (docs/pipeline-contract.md "Estimate rules"). A failure is logged and not
/// thrown: the estimate is extra, and a later run or add writes it too.
/// </summary>
public static class ReadingEstimator
{
    /// <summary>After a run settled the item. Only the id and the source type of <paramref name="item"/> are read, so it can be the item of before the run.</summary>
    public static Task WriteAsync(CaptureItem item, IContentStore content, IReadingQueueStore queue, ILogger log, CancellationToken ct) =>
        GuardAsync(item.Id, () => ComputeAsync(item, content, queue, ct), log, ct);

    /// <summary>
    /// After the item entered a queue. Does nothing while it is not settled: the run then writes the estimate. Call it after the add,
    /// so that a run that settles in between finds the entry. Not cancellable: the entry is stored.
    /// </summary>
    public static Task WriteIfSettledAsync(ICaptureStore items, OwnerScope scope, string itemId, IContentStore content, IReadingQueueStore queue, ILogger log) =>
        GuardAsync(itemId, async () =>
        {
            if (await items.GetAsync(scope, itemId, CancellationToken.None) is { Status: not (CaptureStatus.Captured or CaptureStatus.Processing) } item)
            {
                await ComputeAsync(item, content, queue, CancellationToken.None);
            }
        }, log, CancellationToken.None);

    private static async Task ComputeAsync(CaptureItem item, IContentStore content, IReadingQueueStore queue, CancellationToken ct)
    {
        var estimate = ReadingEstimates.From(
            item.SourceType,
            await content.ReadAsync(item.Id, Artifacts.VideoJson, ct),
            await content.ReadAsync(item.Id, Artifacts.EpisodeJson, ct),
            (await content.ReadAsync(item.Id, Artifacts.Text, ct))?.Length);
        if (estimate is not null)
        {
            await queue.SetEstimateAsync(item.Id, estimate, ct);
        }
    }

    private static async Task GuardAsync(string itemId, Func<Task> write, ILogger log, CancellationToken ct)
    {
        try
        {
            await write();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "{ItemId}: the time estimate could not be written.", itemId);
        }
    }
}
