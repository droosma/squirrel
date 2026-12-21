using System.Globalization;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// CaptureStore, ContentStore and StepStore adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.
/// Keyset paging (<see cref="KeysetToken"/>), so new items do not shift later pages.
/// </summary>
public sealed class InMemoryCaptureStore : ICaptureStore, IContentStore, IStepStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, CaptureItem> items = [];
    private readonly Dictionary<(string ItemId, string Name), string> contents = [];
    private readonly Dictionary<string, List<CaptureStep>> steps = [];

    public Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (items.TryGetValue(item.Id, out var existing))
            {
                return Task.FromResult(new CreateResult(false, existing.Status, existing.Owner));
            }

            items[item.Id] = item;
            return Task.FromResult(new CreateResult(true, item.Status));
        }
    }

    public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => ListPage(scope, query);

    /// <summary>Unscoped worker read: every item that matches the filters, whatever its owner.</summary>
    public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken) => ListPage(null, query);

    private Task<CapturePage> ListPage(OwnerScope? scope, CaptureQuery query)
    {
        var after = query.ContinuationToken is null ? null : SortKey(KeysetToken.Decode(query, query.ContinuationToken));
        List<CaptureItem> matches;
        lock (gate)
        {
            matches = items.Values
                .Where(i => scope is null || InScope(i, scope))
                .Where(query.Matches)
                .Where(i => after is null || string.CompareOrdinal(SortKey(i), after) < 0)
                .OrderByDescending(SortKey, StringComparer.Ordinal)
                .Take(query.PageSize + 1)
                .ToList();
        }

        var page = matches.Take(query.PageSize).Select(CaptureListItem.From).ToList();
        var next = matches.Count > query.PageSize ? KeysetToken.Encode(query, page[^1].CapturedAt, page[^1].Id) : null;
        return Task.FromResult(new CapturePage(page, next));
    }

    public Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(CaptureCounts.From(items.Values.Where(i => InScope(i, scope)), query));
        }
    }

    public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) =>
        Task.FromResult(Update(id, current => InScope(current, scope), current => current.WithUserFields(change(current))));

    public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) =>
        Task.FromResult(Update(id, _ => true, current => current.WithPipelineFields(change(current))));

    public Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(items.GetValueOrDefault(id));
        }
    }

    public Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var item = items.GetValueOrDefault(id);
            return Task.FromResult(item is not null && InScope(item, scope) ? item : null);
        }
    }

    public Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!items.TryGetValue(id, out var item) || !InScope(item, scope))
            {
                return Task.FromResult(false);
            }

            foreach (var key in contents.Keys.Where(k => k.ItemId == id).ToList())
            {
                contents.Remove(key);
            }

            steps.Remove(id);

            return Task.FromResult(items.Remove(id));
        }
    }

    public Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var missing = items.Values.Where(i => i.Owner is null).Take(max).ToList();
            foreach (var item in missing)
            {
                items[item.Id] = item with { Owner = owner };
            }

            return Task.FromResult(missing.Count);
        }
    }

    public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!items.ContainsKey(itemId))
            {
                return Task.FromResult(false);
            }

            contents[(itemId, name)] = text;
            return Task.FromResult(true);
        }
    }

    public Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(contents.GetValueOrDefault((itemId, name)));
        }
    }

    public Task<bool> AddAsync(string itemId, CaptureStep step, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!items.ContainsKey(itemId))
            {
                return Task.FromResult(false);
            }

            if (!steps.TryGetValue(itemId, out var history))
            {
                steps[itemId] = history = [];
            }

            history.Add(step);
            return Task.FromResult(true);
        }
    }

    Task<IReadOnlyList<CaptureStep>> IStepStore.ListAsync(string itemId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<CaptureStep>>(steps.GetValueOrDefault(itemId)?.ToList() ?? []);
        }
    }

    Task<IReadOnlyDictionary<string, CaptureStep>> IStepStore.LatestStepsAsync(IReadOnlyCollection<string> itemIds, string step, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, CaptureStep>>(itemIds.Distinct()
                .Select(id => (id, last: steps.GetValueOrDefault(id)?.LastOrDefault(s => s.Step == step)))
                .Where(x => x.last is not null).ToDictionary(x => x.id, x => x.last!));
        }
    }

    Task<IReadOnlyDictionary<string, CaptureStep>> IStepStore.LatestProblemStepsAsync(IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, CaptureStep>>(itemIds.Distinct()
                .Select(id => (id, last: steps.GetValueOrDefault(id)?.LastOrDefault(s => s.Status != StepStatus.Done)))
                .Where(x => x.last is not null).ToDictionary(x => x.id, x => x.last!));
        }
    }

    public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) => ListTags(scope);

    /// <summary>Unscoped worker read: every tag in use across every item, whatever its owner.</summary>
    public Task<IReadOnlyList<TagSummary>> ListTagsAsync(CancellationToken cancellationToken) => ListTags(null);

    private Task<IReadOnlyList<TagSummary>> ListTags(OwnerScope? scope)
    {
        lock (gate)
        {
            return Task.FromResult(TagStatistics.Summarize(items.Values.Where(i => scope is null || InScope(i, scope)).Select(i => (i.Tags, i.Url, i.UpdatedAt))));
        }
    }

    /// <summary>Reads, changes and stores the item in one step under the lock. Null when no item has this id or <paramref name="inScope"/> refuses it.</summary>
    private CaptureItem? Update(string id, Func<CaptureItem, bool> inScope, Func<CaptureItem, CaptureItem> change)
    {
        lock (gate)
        {
            if (!items.TryGetValue(id, out var current) || !inScope(current))
            {
                return null;
            }

            var stored = change(current);
            items[id] = stored;
            return stored;
        }
    }

    /// <summary>
    /// The read-time rule (D97, D98): the items of the scope's owner, and, when the scope includes them, the items stored before ownership with no owner.
    /// </summary>
    private static bool InScope(CaptureItem item, OwnerScope scope) =>
        (item.Owner is { } owner && owner == scope.Owner) || (scope.IncludeUnowned && item.Owner is null);

    // capturedAt is fixed-width UTC, so ordinal order is time order. The id breaks ties.
    private static string SortKey(CaptureItem item) => item.CapturedAt + "|" + item.Id;

    private static string SortKey(KeysetToken.Position position) => CaptureValidator.FormatTimestamp(position.CapturedAt) + "|" + position.Id;
}

/// <summary>HeartbeatStore adapter in process memory, for development and tests.</summary>
public sealed class InMemoryHeartbeatStore : IHeartbeatStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> beats = new(StringComparer.Ordinal);

    public Task BeatAsync(string worker, DateTimeOffset at, CancellationToken cancellationToken)
    {
        beats[worker] = at;
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> LastBeatAsync(string worker, CancellationToken cancellationToken) =>
        Task.FromResult(beats.TryGetValue(worker, out var at) ? at : (DateTimeOffset?)null);
}

/// <summary>AccessTokenStore adapter in process memory, for development and tests.</summary>
public sealed class InMemoryAccessTokenStore : IAccessTokenStore
{
    private readonly Lock gate = new();
    private readonly List<AccessToken> tokens = [];

    public Task CreateAsync(AccessToken token, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (tokens.Any(t => t.Id == token.Id || t.Hash == token.Hash))
            {
                throw new InvalidOperationException("A token with this id or hash exists.");
            }

            tokens.Add(token);
        }

        return Task.CompletedTask;
    }

    public Task<AccessToken?> FindByHashAsync(string hash, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(tokens.FirstOrDefault(t => t.Hash == hash));
        }
    }

    public Task<IReadOnlyList<AccessToken>> ListAsync(string provider, string userId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<AccessToken>>(tokens.Where(t => t.Provider == provider && t.UserId == userId).OrderByDescending(t => t.CreatedAt).ToList());
        }
    }

    public Task<bool> RevokeAsync(string provider, string userId, string id, DateTimeOffset at, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var index = tokens.FindIndex(t => t.Id == id && t.Provider == provider && t.UserId == userId);
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            tokens[index] = tokens[index] with { RevokedAt = tokens[index].RevokedAt ?? at };
            return Task.FromResult(true);
        }
    }

    public Task TouchAsync(string id, DateTimeOffset at, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var index = tokens.FindIndex(t => t.Id == id);
            if (index >= 0)
            {
                tokens[index] = tokens[index] with { LastUsedAt = at };
            }
        }

        return Task.CompletedTask;
    }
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

    public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            var job = jobs.Where(j => j.VisibleAt <= now && j.Message.Lane == lane).OrderBy(j => j.VisibleAt).FirstOrDefault();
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

    public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) =>
        Task.FromResult(WithLease(job, held => held.VisibleAt = time.GetUtcNow() + lease) ? job : null);

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) =>
        Task.FromResult(WithLease(job, held => jobs.Remove(held)));

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        Task.FromResult(WithLease(job, held =>
        {
            held.VisibleAt = time.GetUtcNow() + delay;
            held.LeaseToken = null;
        }));

    public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        Task.FromResult(WithLease(job, held =>
        {
            held.VisibleAt = time.GetUtcNow() + delay;
            held.LeaseToken = null;
            held.Attempts--;
        }));

    public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(!jobs.Any(j => lanes.Contains(j.Message.Lane)));
        }
    }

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
