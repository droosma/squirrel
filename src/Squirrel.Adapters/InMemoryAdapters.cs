using System.Globalization;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// CaptureStore adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.
/// Keyset paging (<see cref="KeysetToken"/>), so new items do not shift later pages.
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
        var after = query.ContinuationToken is null ? null : SortKey(KeysetToken.Decode(query.ContinuationToken));
        List<CaptureItem> matches;
        lock (gate)
        {
            matches = items.Values
                .Where(query.Matches)
                .Where(i => after is null || string.CompareOrdinal(SortKey(i), after) < 0)
                .OrderByDescending(SortKey, StringComparer.Ordinal)
                .Take(query.PageSize + 1)
                .ToList();
        }

        var page = matches.Take(query.PageSize).ToList();
        var next = matches.Count > query.PageSize ? KeysetToken.Encode(page[^1]) : null;
        return Task.FromResult(new CapturePage(page, next));
    }

    public Task<CaptureItem?> UpdateAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!items.TryGetValue(id, out var current))
            {
                return Task.FromResult<CaptureItem?>(null);
            }

            var stored = current.WithUserFields(change(current));
            items[id] = stored;
            return Task.FromResult<CaptureItem?>(stored);
        }
    }

    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(items.Remove(id));
        }
    }

    public Task<IReadOnlyList<TagSummary>> ListTagsAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(TagStatistics.Summarize(items.Values.Select(i => (i.Tags, i.Url, i.UpdatedAt))));
        }
    }

    // capturedAt is fixed-width UTC, so ordinal order is time order. The id breaks ties.
    private static string SortKey(CaptureItem item) => item.CapturedAt + "|" + item.Id;

    private static string SortKey(KeysetToken.Position position) => CaptureValidator.FormatTimestamp(position.CapturedAt) + "|" + position.Id;
}

/// <summary>ProcessingQueue adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.</summary>
public sealed class InMemoryProcessingQueue(TimeProvider time) : IProcessingQueue
{
    private readonly Lock gate = new();
    private readonly List<Job> jobs = [];
    private readonly List<ProcessingMessage> poison = [];
    private long nextId;

    public InMemoryProcessingQueue()
        : this(TimeProvider.System)
    {
    }

    /// <summary>The messages of all jobs that are not complete or poisoned, oldest first.</summary>
    public IReadOnlyList<ProcessingMessage> Messages
    {
        get
        {
            lock (gate)
            {
                return jobs.Select(j => j.Message).ToList();
            }
        }
    }

    /// <summary>The messages of poisoned jobs.</summary>
    public IReadOnlyList<ProcessingMessage> PoisonMessages
    {
        get
        {
            lock (gate)
            {
                return poison.ToList();
            }
        }
    }

    public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            jobs.Add(new Job((++nextId).ToString(CultureInfo.InvariantCulture), message) { VisibleAt = time.GetUtcNow() });
        }

        return Task.CompletedTask;
    }

    public Task<QueueJob?> ClaimAsync(TimeSpan lease, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            var job = jobs.Where(j => j.VisibleAt <= now).OrderBy(j => j.VisibleAt).FirstOrDefault();
            if (job is null)
            {
                return Task.FromResult<QueueJob?>(null);
            }

            job.VisibleAt = now + lease;
            job.Attempts++;
            job.LeaseToken = Guid.NewGuid().ToString();
            return Task.FromResult<QueueJob?>(new QueueJob(job.Id, job.Message, job.Attempts, job.LeaseToken));
        }
    }

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) =>
        Task.FromResult(WithLease(job, held => jobs.Remove(held)));

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        Task.FromResult(WithLease(job, held =>
        {
            held.VisibleAt = time.GetUtcNow() + delay;
            held.LeaseToken = null;
        }));

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) =>
        Task.FromResult(WithLease(job, held =>
        {
            jobs.Remove(held);
            poison.Add(held.Message);
        }));

    /// <summary>Runs <paramref name="action"/> on the stored job when <paramref name="job"/> still holds its lease.</summary>
    private bool WithLease(QueueJob job, Action<Job> action)
    {
        lock (gate)
        {
            var held = jobs.Find(j => j.Id == job.Id && j.LeaseToken == job.LeaseToken);
            if (held is null)
            {
                return false;
            }

            action(held);
            return true;
        }
    }

    private sealed class Job(string id, ProcessingMessage message)
    {
        public string Id { get; } = id;

        public ProcessingMessage Message { get; } = message;

        public DateTimeOffset VisibleAt { get; set; }

        public int Attempts { get; set; }

        public string? LeaseToken { get; set; }
    }
}
