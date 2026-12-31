using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>In-memory CaptureStore, ContentStore and StepStore. The continuation token is "filter key|index of the next item"; the key binds it to the filter set it came from (contract), like the real stores.</summary>
public sealed class InMemoryCaptureStore : ICaptureStore, IContentStore, IStepStore
{
    public Dictionary<string, CaptureItem> Items { get; } = [];

    public List<(string ItemId, CaptureStep Step)> History { get; } = [];

    public Task<bool> AddAsync(string itemId, CaptureStep step, CancellationToken cancellationToken)
    {
        if (!Items.ContainsKey(itemId))
        {
            return Task.FromResult(false);
        }

        History.Add((itemId, step));
        return Task.FromResult(true);
    }

    /// <summary>Runs once before the next compare of AddIfCountAsync, as a second writer would.</summary>
    public Action? BeforeAddIfCount { get; set; }

    public Task<bool> AddIfCountAsync(string itemId, CaptureStep step, int count, CancellationToken cancellationToken)
    {
        var other = BeforeAddIfCount;
        BeforeAddIfCount = null;
        other?.Invoke();
        return History.Count(h => h.ItemId == itemId && h.Step.Step == step.Step) == count
            ? AddAsync(itemId, step, cancellationToken)
            : Task.FromResult(false);
    }

    public Task<IReadOnlyList<string>> ListItemIdsAsync(string step, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(History.Where(h => h.Step.Step == step).Select(h => h.ItemId).Distinct().ToList());

    Task<IReadOnlyList<CaptureStep>> IStepStore.ListAsync(string itemId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CaptureStep>>(History.Where(h => h.ItemId == itemId).Select(h => h.Step).ToList());

    /// <summary>How many times LatestStepsAsync ran.</summary>
    public int LatestStepsCalls { get; private set; }

    Task<IReadOnlyDictionary<string, CaptureStep>> IStepStore.LatestStepsAsync(IReadOnlyCollection<string> itemIds, string step, CancellationToken cancellationToken)
    {
        LatestStepsCalls++;
        return Task.FromResult<IReadOnlyDictionary<string, CaptureStep>>(itemIds.Distinct()
            .Select(id => (id, last: History.LastOrDefault(h => h.ItemId == id && h.Step.Step == step).Step))
            .Where(x => x.last is not null).ToDictionary(x => x.id, x => x.last));
    }

    /// <summary>How many times LatestProblemStepsAsync ran.</summary>
    public int LatestProblemStepsCalls { get; private set; }

    Task<IReadOnlyDictionary<string, CaptureStep>> IStepStore.LatestProblemStepsAsync(IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        LatestProblemStepsCalls++;
        return Task.FromResult<IReadOnlyDictionary<string, CaptureStep>>(itemIds.Distinct()
            .Select(id => (id, last: History.LastOrDefault(h => h.ItemId == id && h.Step.Status != StepStatus.Done).Step))
            .Where(x => x.last is not null).ToDictionary(x => x.id, x => x.last));
    }

    public List<(string ItemId, string Name, string Text)> Contents { get; } = [];

    public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken)
    {
        if (!Items.ContainsKey(itemId))
        {
            return Task.FromResult(false);
        }

        Contents.RemoveAll(c => c.ItemId == itemId && c.Name == name);
        Contents.Add((itemId, name, text));
        return Task.FromResult(true);
    }

    public Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken) =>
        Task.FromResult(Contents.Where(c => c.ItemId == itemId && c.Name == name).Select(c => c.Text).FirstOrDefault());

    public Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        if (Items.TryGetValue(item.Id, out var existing))
        {
            return Task.FromResult(new CreateResult(false, existing.Status, existing.Owner));
        }

        Items[item.Id] = item;
        return Task.FromResult(new CreateResult(true, item.Status));
    }

    public Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) =>
        Task.FromResult(CaptureCounts.From(Items.Values.Where(i => InScope(i, scope)), query));

    public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => ListPage(scope, query);

    public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken) => ListPage(null, query);

    private Task<CapturePage> ListPage(OwnerScope? scope, CaptureQuery query)
    {
        var start = 0;
        if (query.ContinuationToken is not null)
        {
            // A token from another filter set, malformed or without the key, is invalid (docs/capture-contract.md).
            // The key is a named serialisation of the filter set (see FilterKey); split at the last '|', the index after it is a number.
            var sep = query.ContinuationToken.LastIndexOf('|');
            if (sep < 0 || query.ContinuationToken[..sep] != FilterKey(query) || !int.TryParse(query.ContinuationToken[(sep + 1)..], out start))
            {
                throw new InvalidContinuationTokenException();
            }
        }

        var matches = Items.Values
            .Where(i => scope is null || InScope(i, scope))
            .Where(query.Matches)
            .OrderByDescending(i => i.CapturedAt, StringComparer.Ordinal)
            .ToList();
        var page = matches.Skip(start).Take(query.PageSize).Select(CaptureListItem.From).ToList();
        var next = start + page.Count < matches.Count ? FilterKey(query) + "|" + (start + page.Count) : null;
        return Task.FromResult(new CapturePage(page, next));
    }

    /// <summary>
    /// The key binds a token to its filter set, one named field per filter, each list sorted and deduplicated, the same
    /// canonical form as <c>KeysetToken.Fingerprint</c> (#450, finding 3). A flat join let <c>Statuses=["x"]</c> and
    /// <c>SourceTypes=["x"]</c> collide, so the fake accepted a token from another filter set.
    /// </summary>
    private static string FilterKey(CaptureQuery query)
    {
        static string[] Sorted(IReadOnlyList<string> values) => values.Order(StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToArray();
        return JsonSerializer.Serialize(new
        {
            archived = query.Archived.ToString(),
            sourceTypes = Sorted(query.SourceTypes),
            statuses = Sorted(query.Statuses),
            tags = Sorted(query.Tags),
            terms = Sorted(query.Terms),
            untagged = query.Untagged,
        });
    }

    public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken)
    {
        if (!Items.TryGetValue(id, out var current) || !InScope(current, scope))
        {
            return Task.FromResult<CaptureItem?>(null);
        }

        Items[id] = current.WithUserFields(change(current));
        return Task.FromResult<CaptureItem?>(Items[id]);
    }

    public Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken) => Task.FromResult(Items.GetValueOrDefault(id));

    public Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        var item = Items.GetValueOrDefault(id);
        return Task.FromResult(item is not null && InScope(item, scope) ? item : null);
    }

    public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken)
    {
        if (!Items.TryGetValue(id, out var current))
        {
            return Task.FromResult<CaptureItem?>(null);
        }

        Items[id] = current.WithPipelineFields(change(current));
        return Task.FromResult<CaptureItem?>(Items[id]);
    }

    public Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        if (!Items.TryGetValue(id, out var item) || !InScope(item, scope))
        {
            return Task.FromResult(false);
        }

        Contents.RemoveAll(c => c.ItemId == id);
        History.RemoveAll(h => h.ItemId == id);
        return Task.FromResult(Items.Remove(id));
    }

    public Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken)
    {
        var missing = Items.Values.Where(i => i.Owner is null).Take(max).ToList();
        foreach (var item in missing)
        {
            Items[item.Id] = item with { Owner = owner };
        }

        return Task.FromResult(missing.Count);
    }

    public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) => ListTags(scope);


    private Task<IReadOnlyList<TagSummary>> ListTags(OwnerScope? scope) =>
        Task.FromResult(TagStatistics.Summarize(Items.Values.Where(i => scope is null || InScope(i, scope)).Select(i => (i.Tags, i.Url, i.UpdatedAt))));

    /// <summary>The read-time rule (D97, D98), the same as the adapter: the owner's items, and the unowned items when the scope includes them.</summary>
    private static bool InScope(CaptureItem item, OwnerScope scope) =>
        (item.Owner is { } owner && owner == scope.Owner) || (scope.IncludeUnowned && item.Owner is null);
}

public sealed class FakeProcessingQueue : IProcessingQueue
{
    public List<ProcessingMessage> Messages { get; } = [];

    public Exception? FailWith { get; set; }

    public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }

        Messages.Add(message);
        return Task.CompletedTask;
    }

    // Core only enqueues. The shared adapter suite covers the lease operations.
    public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => throw new NotSupportedException();
}

public sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

public sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, exception, formatter(state, exception)));
}
