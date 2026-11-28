using System.Collections.Concurrent;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// CaptureStore adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.
/// The continuation token holds the sort key of the last item, so new items do not shift later pages.
/// </summary>
public sealed class InMemoryCaptureStore : ICaptureStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, CaptureItem> items = [];

    public Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (items.TryGetValue(item.Id, out var existing))
            {
                return Task.FromResult(new CreateResult(false, existing.Status));
            }

            items[item.Id] = item;
            return Task.FromResult(new CreateResult(true, item.Status));
        }
    }

    public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken)
    {
        List<CaptureItem> matches;
        lock (gate)
        {
            matches = items.Values
                .Where(i => query.Status is null || i.Status == query.Status)
                .Where(i => query.SourceType is null || i.SourceType == query.SourceType)
                .Where(i => query.ContinuationToken is null || string.CompareOrdinal(SortKey(i), query.ContinuationToken) < 0)
                .OrderByDescending(SortKey, StringComparer.Ordinal)
                .Take(query.PageSize + 1)
                .ToList();
        }

        var page = matches.Take(query.PageSize).ToList();
        var next = matches.Count > query.PageSize ? SortKey(page[^1]) : null;
        return Task.FromResult(new CapturePage(page, next));
    }

    // capturedAt is fixed-width UTC, so ordinal order is time order. The id breaks ties.
    private static string SortKey(CaptureItem item) => item.CapturedAt + "|" + item.Id;
}

/// <summary>ProcessingQueue adapter in process memory, for development and tests. Thread-safe. Nothing reads it yet.</summary>
public sealed class InMemoryProcessingQueue : IProcessingQueue
{
    private readonly ConcurrentQueue<ProcessingMessage> messages = new();

    public IReadOnlyList<ProcessingMessage> Messages => messages.ToArray();

    public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
    {
        messages.Enqueue(message);
        return Task.CompletedTask;
    }
}
