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

    /// <summary>Raised under the store lock when an item is deleted, so other in-memory stores drop its rows, like the PostgreSQL foreign keys.</summary>
    internal event Action<string>? ItemDeleted;

    /// <summary>Runs <paramref name="action"/> while the item exists and cannot be deleted. False, without running it, when no item has this id.</summary>
    internal bool WithItem(string id, Action action)
    {
        lock (gate)
        {
            if (!items.ContainsKey(id))
            {
                return false;
            }

            action();
            return true;
        }
    }

    internal T Locked<T>(Func<Func<string, CaptureItem?>, T> action)
    {
        lock (gate)
        {
            return action(items.GetValueOrDefault);
        }
    }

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

    private Task<CapturePage> ListPage(OwnerScope? scope, CaptureQuery query) => Task.FromResult(Page(scope, query, _ => true));

    internal IReadOnlyList<CaptureItem> All(OwnerScope scope)
    {
        lock (gate)
        {
            return items.Values.Where(i => InScope(i, scope)).ToList();
        }
    }

    internal CapturePage Page(OwnerScope? scope, CaptureQuery query, Func<CaptureItem, bool> shown)
    {
        var after = query.ContinuationToken is null ? null : SortKey(KeysetToken.Decode(query, query.ContinuationToken));
        List<CaptureItem> matches;
        lock (gate)
        {
            matches = items.Values
                .Where(i => scope is null || InScope(i, scope))
                .Where(query.Matches)
                .Where(shown)
                .Where(i => after is null || string.CompareOrdinal(SortKey(i), after) < 0)
                .OrderByDescending(SortKey, StringComparer.Ordinal)
                .Take(query.PageSize + 1)
                .ToList();
        }

        var page = matches.Take(query.PageSize).Select(CaptureListItem.From).ToList();
        var next = matches.Count > query.PageSize ? KeysetToken.Encode(query, page[^1].CapturedAt, page[^1].Id) : null;
        return new CapturePage(page, next);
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

            return Task.FromResult(Remove(id));
        }
    }

    /// <summary>Deletes the items of <paramref name="owner"/> with their contents and steps. Returns their ids.</summary>
    internal HashSet<string> DeleteOwner(ItemOwner owner)
    {
        lock (gate)
        {
            var ids = items.Values.Where(i => i.Owner == owner).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                Remove(id);
            }

            return ids;
        }
    }

    internal (int Items, int SameAddress) CountOwner(ItemOwner from, ItemOwner into)
    {
        lock (gate)
        {
            var urls = items.Values.Where(i => i.Owner == into).Select(i => i.Url).ToHashSet(StringComparer.Ordinal);
            var theirs = items.Values.Where(i => i.Owner == from).ToList();
            return (theirs.Count, theirs.Count(i => urls.Contains(i.Url)));
        }
    }

    internal void MoveOwner(ItemOwner from, ItemOwner into)
    {
        lock (gate)
        {
            foreach (var item in items.Values.Where(i => i.Owner == from).ToList())
            {
                items[item.Id] = item with { Owner = into };
            }
        }
    }

    /// <summary>Deletes one item and what hangs on it. The caller holds the lock.</summary>
    private bool Remove(string id)
    {
        foreach (var key in contents.Keys.Where(k => k.ItemId == id).ToList())
        {
            contents.Remove(key);
        }

        steps.Remove(id);
        ItemDeleted?.Invoke(id);
        return items.Remove(id);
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

    public Task<bool> AddIfCountAsync(string itemId, CaptureStep step, int count, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if ((steps.GetValueOrDefault(itemId)?.Count(s => s.Step == step.Step) ?? 0) != count)
            {
                return Task.FromResult(false);
            }

            return AddAsync(itemId, step, cancellationToken);
        }
    }

    public Task<IReadOnlyList<string>> ListItemIdsAsync(string step, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>(steps.Where(h => h.Value.Any(s => s.Step == step)).Select(h => h.Key).ToList());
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

/// <summary>
/// ReadingQueueStore adapter in process memory, for development and tests (D104). It joins the in-memory capture store for the
/// settled rule and the filters, and the in-memory knowledge store for the topic filter. Thread-safe. Data is lost on restart.
/// </summary>
public sealed class InMemoryReadingQueueStore : IReadingQueueStore
{
    private readonly InMemoryCaptureStore items;
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly TimeProvider time;

    // Lock order: the capture store's lock before this one. Never call the capture store while holding it.
    private readonly Lock gate = new();
    private readonly Dictionary<(ItemOwner Owner, string ItemId), Entry> entries = [];

    public InMemoryReadingQueueStore(InMemoryCaptureStore items, InMemoryKnowledgeStore knowledge, TimeProvider time)
    {
        this.items = items;
        this.knowledge = knowledge;
        this.time = time;
        items.ItemDeleted += Remove;
    }

    public Task<bool> AddAsync(ItemOwner owner, string itemId, CancellationToken ct) =>
        Task.FromResult(items.WithItem(itemId, () =>
        {
            lock (gate)
            {
                entries[(owner, itemId)] = entries.TryGetValue((owner, itemId), out var entry)
                    ? entry with { Done = false }
                    : new Entry(CaptureValidator.FormatTimestamp(time.GetUtcNow()), false, null);
            }
        }));

    public Task<bool> AddIfMissingAsync(ItemOwner owner, string itemId, CancellationToken ct)
    {
        var added = false;
        items.WithItem(itemId, () =>
        {
            lock (gate)
            {
                added = entries.TryAdd((owner, itemId), new Entry(CaptureValidator.FormatTimestamp(time.GetUtcNow()), false, null));
            }
        });
        return Task.FromResult(added);
    }

    public Task<bool> MarkDoneAsync(ItemOwner owner, string itemId, CancellationToken ct)
    {
        lock (gate)
        {
            if (!entries.TryGetValue((owner, itemId), out var entry) || entry.Done)
            {
                return Task.FromResult(false);
            }

            entries[(owner, itemId)] = entry with { Done = true };
            return Task.FromResult(true);
        }
    }

    public async Task<QueuePage> ListAsync(ItemOwner owner, QueueQuery query, CancellationToken ct)
    {
        var after = query.ContinuationToken is null ? null : KeysetToken.Decode(query, query.ContinuationToken);
        var oldest = query.Sort == QueueQuery.Oldest;

        List<(string ItemId, Entry Entry)> unread;
        lock (gate)
        {
            unread = entries.Where(e => e.Key.Owner == owner && !e.Value.Done).Select(e => (e.Key.ItemId, e.Value)).ToList();
        }

        // The count covers every settled entry; the token and the filters only limit the page.
        var settled = new List<(CaptureItem Item, Entry Entry)>();
        foreach (var (itemId, entry) in unread)
        {
            if (await items.GetAsync(itemId, ct) is { } item && item.Status is not (CaptureStatus.Captured or CaptureStatus.Processing))
            {
                settled.Add((item, entry));
            }
        }

        var unreadCount = settled.Count;

        // queuedAt is fixed-width UTC, so ordinal order is time order.
        int Compare((string QueuedAt, string Id) left, (string QueuedAt, string Id) right)
        {
            var byTime = string.CompareOrdinal(left.QueuedAt, right.QueuedAt);
            return byTime != 0 ? (oldest ? byTime : -byTime) : string.CompareOrdinal(left.Id, right.Id);
        }

        if (after is not null)
        {
            var position = (CaptureValidator.FormatTimestamp(after.CapturedAt), after.Id);
            settled.RemoveAll(e => Compare((e.Entry.QueuedAt, e.Item.Id), position) <= 0);
        }

        settled.Sort((left, right) => Compare((left.Entry.QueuedAt, left.Item.Id), (right.Entry.QueuedAt, right.Item.Id)));

        var inTopic = query.TopicId is null ? null : knowledge.Snapshot(new KnowledgeOwner(owner.Provider, owner.UserId)).Links
            .Where(l => l.Kind == "item-topic" && l.ToId == query.TopicId)
            .Select(l => l.FromId)
            .ToHashSet(StringComparer.Ordinal);

        var matches = settled
            .Where(e => inTopic?.Contains(e.Item.Id) != false && (query.Tag is null || e.Item.Tags.Contains(query.Tag, StringComparer.Ordinal)))
            .Take(query.PageSize + 1)
            .Select(e => new QueueEntryView(e.Item.Id, e.Item.Title, e.Item.DisplayTitle, e.Item.SourceType, e.Item.Summary, e.Item.Tags, e.Entry.QueuedAt, e.Entry.Estimate))
            .ToList();
        if (matches.Count <= query.PageSize)
        {
            return new QueuePage(matches, null, unreadCount);
        }

        var page = matches.Take(query.PageSize).ToList();
        return new QueuePage(page, KeysetToken.Encode(query, page[^1].QueuedAt, page[^1].Id), unreadCount);
    }

    public Task<IReadOnlyDictionary<string, QueueState>> StatesAsync(ItemOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        lock (gate)
        {
            var states = new Dictionary<string, QueueState>(StringComparer.Ordinal);
            foreach (var itemId in itemIds)
            {
                if (entries.TryGetValue((owner, itemId), out var entry))
                {
                    states[itemId] = new QueueState(!entry.Done, entry.Estimate);
                }
            }

            return Task.FromResult<IReadOnlyDictionary<string, QueueState>>(states);
        }
    }

    public Task<int> SetEstimateAsync(string itemId, ReadingEstimate estimate, CancellationToken ct)
    {
        lock (gate)
        {
            var keys = entries.Keys.Where(k => k.ItemId == itemId).ToList();
            foreach (var key in keys)
            {
                entries[key] = entries[key] with { Estimate = estimate };
            }

            return Task.FromResult(keys.Count);
        }
    }

    internal void DeleteOwner(ItemOwner owner)
    {
        lock (gate)
        {
            foreach (var key in entries.Keys.Where(k => k.Owner == owner).ToList())
            {
                entries.Remove(key);
            }
        }
    }

    /// <summary>An entry keeps its time. An item that both have stays once, unread when one of the two entries is.</summary>
    internal void MoveOwner(ItemOwner from, ItemOwner into)
    {
        lock (gate)
        {
            foreach (var key in entries.Keys.Where(k => k.Owner == from).ToList())
            {
                var entry = entries[key];
                entries.Remove(key);
                if (!entries.TryAdd((into, key.ItemId), entry) && !entry.Done)
                {
                    entries[(into, key.ItemId)] = entries[(into, key.ItemId)] with { Done = false };
                }
            }
        }
    }

    private void Remove(string itemId)
    {
        lock (gate)
        {
            foreach (var key in entries.Keys.Where(k => k.ItemId == itemId).ToList())
            {
                entries.Remove(key);
            }
        }
    }

    private sealed record Entry(string QueuedAt, bool Done, ReadingEstimate? Estimate);
}

/// <summary>AskStore adapter in process memory, for development and tests (D108). Thread-safe. Data is lost on restart.</summary>
public sealed class InMemoryAskStore(TimeProvider time) : IAskStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Ask> asks = [];

    public Task<Ask> CreateAsync(ItemOwner owner, string question, CancellationToken ct)
    {
        var ask = new Ask(Guid.NewGuid().ToString(), owner, question, AskStatus.Pending, null, [], null,
            CaptureValidator.FormatTimestamp(time.GetUtcNow()), null, null);
        lock (gate)
        {
            asks.Add(ask.Id, ask);
        }

        return Task.FromResult(ask);
    }

    public async Task<Ask?> GetAsync(ItemOwner owner, string id, CancellationToken ct) =>
        await GetForWorkerAsync(id, ct) is { } ask && ask.Owner == owner ? ask : null;

    public Task<Ask?> GetForWorkerAsync(string id, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult(asks.GetValueOrDefault(id));
        }
    }

    public Task<AskPage> ListAsync(ItemOwner owner, string? continuationToken, int pageSize, CancellationToken ct)
    {
        var after = continuationToken is null ? null : KeysetToken.DecodeAsks(continuationToken);
        // createdAt is fixed-width UTC, so ordinal order is time order.
        var afterAt = after is null ? null : CaptureValidator.FormatTimestamp(after.CapturedAt);
        List<Ask> matches;
        lock (gate)
        {
            matches = asks.Values
                .Where(a => a.Owner == owner)
                .Where(a => after is null || string.CompareOrdinal(a.CreatedAt, afterAt) is var byTime
                    && (byTime < 0 || (byTime == 0 && string.CompareOrdinal(a.Id, after.Id) > 0)))
                .OrderByDescending(a => a.CreatedAt, StringComparer.Ordinal)
                .ThenBy(a => a.Id, StringComparer.Ordinal)
                .Take(pageSize + 1)
                .ToList();
        }

        if (matches.Count <= pageSize)
        {
            return Task.FromResult(new AskPage(matches, null));
        }

        var page = matches.Take(pageSize).ToList();
        return Task.FromResult(new AskPage(page, KeysetToken.EncodeAsks(page[^1].CreatedAt, page[^1].Id)));
    }

    /// <summary>Deletes the asks of <paramref name="owner"/>. Returns their ids.</summary>
    internal HashSet<string> DeleteOwner(ItemOwner owner)
    {
        lock (gate)
        {
            var ids = asks.Values.Where(a => a.Owner == owner).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                asks.Remove(id);
            }

            return ids;
        }
    }

    internal void MoveOwner(ItemOwner from, ItemOwner into)
    {
        lock (gate)
        {
            foreach (var ask in asks.Values.Where(a => a.Owner == from).ToList())
            {
                asks[ask.Id] = ask with { Owner = into };
            }
        }
    }

    public Task<bool> SetStatusAsync(string id, string status, string? error, CancellationToken ct) =>
        Task.FromResult(Update(id, ask => ask with { Status = status, Error = error }));

    public Task<bool> CompleteAsync(string id, string answer, IReadOnlyList<string> citations, string evidenceJson, CancellationToken ct)
    {
        string[] kept = [.. citations];
        return Task.FromResult(Update(id, ask => ask with
        {
            Status = AskStatus.Answered,
            Answer = answer,
            Citations = kept,
            EvidenceJson = evidenceJson,
            AnsweredAt = CaptureValidator.FormatTimestamp(time.GetUtcNow()),
            Error = null,
        }));
    }

    private bool Update(string id, Func<Ask, Ask> change)
    {
        lock (gate)
        {
            if (!asks.TryGetValue(id, out var current) || current.Status is AskStatus.Answered or AskStatus.Failed)
            {
                return false;
            }

            asks[id] = change(current);
            return true;
        }
    }
}

/// <summary>HeartbeatStore adapter in process memory, for development and tests.</summary>
public sealed class InMemoryHeartbeatStore : IHeartbeatStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Heartbeat> beats = new(StringComparer.Ordinal);

    public Task BeatAsync(string worker, Heartbeat beat, CancellationToken cancellationToken)
    {
        beats[worker] = beat;
        return Task.CompletedTask;
    }

    public Task<Heartbeat?> LastBeatAsync(string worker, CancellationToken cancellationToken) =>
        Task.FromResult(beats.GetValueOrDefault(worker));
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

    internal void DeleteOwner(ItemOwner owner)
    {
        lock (gate)
        {
            tokens.RemoveAll(t => t.Provider == owner.Provider && t.UserId == owner.UserId);
        }
    }

    internal void MoveOwner(ItemOwner from, ItemOwner into)
    {
        lock (gate)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Provider == from.Provider && tokens[i].UserId == from.UserId)
                {
                    tokens[i] = tokens[i] with { Provider = into.Provider, UserId = into.UserId };
                }
            }
        }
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

/// <summary>UserStore adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.</summary>
public sealed class InMemoryUserStore(TimeProvider time) : IUserStore, IUserLogins
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string Provider, string UserId), AppUser> users = [];
    private readonly Dictionary<ItemOwner, UserLoginRow> logins = [];

    public InMemoryUserStore()
        : this(TimeProvider.System)
    {
    }

    public Task<UserLogin?> FindAsync(string provider, string loginId, IReadOnlySet<string> on, CancellationToken ct) =>
        Logins(rules => rules.Find(provider, loginId, on));

    public Task<UserLogin?> StoredAsync(string provider, string loginId, CancellationToken ct) =>
        Logins(rules => rules.Stored(provider, loginId));

    public Task<IReadOnlyList<UserLogin>> AllAsync(IReadOnlySet<string> on, CancellationToken ct) => Logins(rules => rules.All(on));

    public Task SetNameAsync(string provider, string loginId, string name, CancellationToken ct) =>
        Logins(rules => rules.SetName(provider, loginId, name));

    public Task<IReadOnlyList<UserLogin>> ListAsync(ItemOwner user, IReadOnlySet<string> on, CancellationToken ct) =>
        Logins(rules => rules.List(user, on));

    public Task<LoginChange> AddAsync(UserLogin login, CancellationToken ct) => Logins(rules => rules.Add(login));

    public Task<LoginChange> RemoveAsync(ItemOwner user, string provider, IReadOnlySet<string> on, CancellationToken ct) =>
        Logins(rules => rules.Remove(user, provider, on, time.GetUtcNow()));

    private Task<T> Logins<T>(Func<LoginRules, T> operation)
    {
        lock (gate)
        {
            return Task.FromResult(operation(Rules()));
        }
    }

    /// <summary>Runs <paramref name="merge"/> while no user changes, only when the two users can be merged.</summary>
    internal bool MergeIfAllowed(ItemOwner from, ItemOwner into, Action merge)
    {
        lock (gate)
        {
            if (users.GetValueOrDefault((into.Provider, into.UserId)) is not { Status: UserStatus.Active }
                || users.GetValueOrDefault((from.Provider, from.UserId)) is not { Status: UserStatus.Active or UserStatus.Requested })
            {
                return false;
            }

            merge();
            return true;
        }
    }

    /// <summary>The logins and the user rows of a merge of two users.</summary>
    internal void Merge(ItemOwner from, ItemOwner into, DateTimeOffset now)
    {
        lock (gate)
        {
            Rules().Merge(from, into, now);
            if (users.Remove((from.Provider, from.UserId), out var old) && old.Role == UserRole.Admin
                && users.TryGetValue((into.Provider, into.UserId), out var kept))
            {
                users[(into.Provider, into.UserId)] = kept with { Role = UserRole.Admin };
            }
        }
    }

    private LoginRules Rules() => new(users.Values.ToDictionary(u => new ItemOwner(u.Provider, u.UserId)), logins);

    public Task<IReadOnlyList<AppUser>> ListAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<AppUser>>(users.Values
                .OrderBy(u => u.CreatedAt)
                .ThenBy(u => u.Provider, StringComparer.Ordinal)
                .ThenBy(u => u.UserId, StringComparer.Ordinal)
                .ToList());
        }
    }

    public Task<int> SeedAsync(IReadOnlyList<AppUser> users, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (this.users.Count > 0)
            {
                return Task.FromResult(0);
            }

            foreach (var user in users)
            {
                this.users.TryAdd((user.Provider, user.UserId), user);
            }

            return Task.FromResult(this.users.Count);
        }
    }

    public Task<bool> AddAsync(AppUser user, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var account = new ItemOwner(user.Provider, user.UserId);
            if (user.Status == UserStatus.Requested && logins.TryGetValue(account, out var login) && login.User != account
                && users.ContainsKey((login.User.Provider, login.User.UserId)))
            {
                return Task.FromResult(false);
            }

            if (users.TryAdd((user.Provider, user.UserId), user))
            {
                return Task.FromResult(true);
            }

            var stored = users[(user.Provider, user.UserId)];
            if (user.Status == UserStatus.Active && stored.Status is UserStatus.Requested or UserStatus.Declined)
            {
                users[(user.Provider, user.UserId)] = stored with { Status = UserStatus.Active };
            }

            return Task.FromResult(false);
        }
    }

    public Task FillLoginAsync(string provider, string userId, string login, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (users.TryGetValue((provider, userId), out var user) && string.IsNullOrEmpty(user.Login))
            {
                users[(provider, userId)] = user with { Login = login };
            }
        }

        return Task.CompletedTask;
    }

    internal bool HasAdmin()
    {
        lock (gate)
        {
            return users.Values.Any(u => u.IsAdmin);
        }
    }

    /// <summary>
    /// The users part of <see cref="ISetupStore.ClaimAsync"/>. <paramref name="first"/> gets the user before anything changes, and
    /// stops the claim when it throws.
    /// </summary>
    internal ItemOwner ClaimAdmin(AppUser account, IReadOnlySet<string> on, DateTimeOffset now, Action<ItemOwner> first)
    {
        lock (gate)
        {
            var rules = Rules();
            var user = rules.Find(account.Provider, account.UserId, on)?.User ?? new ItemOwner(account.Provider, account.UserId);
            first(user);
            rules.Restore(account.Provider, account.UserId, on, now);
            var key = (user.Provider, user.UserId);
            var admin = users.GetValueOrDefault(key, account with { Provider = user.Provider, UserId = user.UserId });
            users[key] = admin with { Role = UserRole.Admin, Status = UserStatus.Active };
            return user;
        }
    }

    public Task<UserChange> SetRoleAsync(string provider, string userId, UserRole role, CancellationToken cancellationToken) =>
        Change(provider, userId, user => user with { Role = role });

    public Task<UserChange> SetStatusAsync(string provider, string userId, UserStatus status, CancellationToken cancellationToken) =>
        Change(provider, userId, user => user with { Status = status });

    public Task<UserChange> DeleteAsync(string provider, string userId, CancellationToken cancellationToken) =>
        Change(provider, userId, _ => null);

    public Task<bool> DeleteRequestedAsync(string provider, string userId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!users.TryGetValue((provider, userId), out var user) || user.Status != UserStatus.Requested)
            {
                return Task.FromResult(false);
            }

            _ = Change(provider, userId, _ => null);
            return Task.FromResult(true);
        }
    }

    /// <summary>Applies <paramref name="change"/> (null: delete) unless it removes the last admin.</summary>
    private Task<UserChange> Change(string provider, string userId, Func<AppUser, AppUser?> change)
    {
        lock (gate)
        {
            if (!users.TryGetValue((provider, userId), out var user))
            {
                return Task.FromResult(UserChange.NotFound);
            }

            var changed = change(user);
            if (user.IsAdmin && changed is not { IsAdmin: true } && users.Values.Count(u => u.IsAdmin) == 1)
            {
                return Task.FromResult(UserChange.LastAdmin);
            }

            if (changed is null)
            {
                users.Remove((provider, userId));
                foreach (var login in logins.Values.Where(l => l.User == new ItemOwner(provider, userId)).ToList())
                {
                    logins.Remove(login.Key);
                }
            }
            else
            {
                users[(provider, userId)] = changed;
            }

            return Task.FromResult(UserChange.Done);
        }
    }
}

/// <summary>ProcessingQueue adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.</summary>
public sealed class InMemoryProcessingQueue(TimeProvider time) : IProcessingQueue, IJobQueries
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

    /// <summary>Drops every job, poisoned ones too, whose message matches.</summary>
    internal void Remove(Predicate<ProcessingMessage> match)
    {
        lock (gate)
        {
            jobs.RemoveAll(j => match(j.Message));
            poison.RemoveAll(match);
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

    public Task<bool> HasWaitingAsync(string kind, string itemId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(jobs.Any(j => j.Message.Kind == kind && j.Message.ItemId == itemId && (j.LeaseToken is null || j.VisibleAt <= time.GetUtcNow())));
        }
    }

    public Task<bool> IsEmptyExceptAsync(IReadOnlyList<string?> lanes, IReadOnlyCollection<string> exceptKinds, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(!jobs.Any(j => lanes.Contains(j.Message.Lane) && !exceptKinds.Contains(j.Message.Kind)));
        }
    }

    public Task<int> CountDueOrLeasedAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            return Task.FromResult(jobs.Count(j => lanes.Contains(j.Message.Lane) && (j.LeaseToken is not null || j.VisibleAt <= now)));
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

/// <summary>SettingsStore adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.</summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    private readonly Lock gate = new();
    private readonly SortedDictionary<string, StoredSetting> settings = new(StringComparer.Ordinal);
    private long version;

    public Task<(long Version, IReadOnlyList<StoredSetting> Settings)> ReadAsync(CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<(long, IReadOnlyList<StoredSetting>)>((version, settings.Values.Select(Copy).ToList()));
        }
    }

    public Task<long> WriteAsync(IReadOnlyDictionary<string, StoredSetting?> changes, CancellationToken ct)
    {
        lock (gate)
        {
            foreach (var (name, setting) in changes)
            {
                if (setting is null)
                {
                    settings.Remove(name);
                }
                else
                {
                    settings[name] = Copy(setting);
                }
            }

            return Task.FromResult(++version);
        }
    }

    /// <summary>Writes what <paramref name="change"/> returns for the stored setting, as one write. Null writes nothing.</summary>
    internal void Change(string name, Func<StoredSetting?, StoredSetting?> change)
    {
        lock (gate)
        {
            if (change(settings.TryGetValue(name, out var stored) ? Copy(stored) : null) is { } next)
            {
                settings[name] = Copy(next);
                version++;
            }
        }
    }

    // A database gives its own bytes, so a caller that changes an array does not change the store.
    private static StoredSetting Copy(StoredSetting setting) => setting with { Data = [.. setting.Data] };
}

/// <summary>SetupStore adapter in process memory, for development and tests. Thread-safe. Data is lost on restart.</summary>
public sealed class InMemorySetupStore(TimeProvider time, InMemoryUserStore users, InMemorySettingsStore settings) : ISetupStore
{
    private readonly Lock gate = new();
    private byte[]? hash;
    private DateTimeOffset? expiresAt;
    private SetupState state = new(false, null, null);

    public Task<string> NewKeyAsync(TimeSpan lifetime, CancellationToken ct)
    {
        var key = SetupKey.New();
        lock (gate)
        {
            hash = SetupKey.Hash(key);
            expiresAt = time.GetUtcNow() + lifetime;
            state = state with { Reopened = true, Epoch = Guid.NewGuid().ToString("N") };
        }

        return Task.FromResult(key);
    }

    public Task<(KeyResult Result, string? Epoch)> UnlockAsync(string key, CancellationToken ct)
    {
        lock (gate)
        {
            var result = SetupKey.Judge(key, hash, expiresAt, time.GetUtcNow());
            if (result != KeyResult.Ok)
            {
                return Task.FromResult<(KeyResult, string?)>((result, null));
            }

            (hash, expiresAt) = (null, null);
            return Task.FromResult<(KeyResult, string?)>((result, state.Epoch));
        }
    }

    public Task<SetupState> GetAsync(CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult(state);
        }
    }

    public Task CompleteAsync(CancellationToken ct)
    {
        lock (gate)
        {
            Complete();
        }

        return Task.CompletedTask;
    }

    // The lock of this store, then that of the users or the settings; those stores take no other lock.
    public Task<ItemOwner?> ClaimAsync(string epoch, AppUser account, IReadOnlySet<string> on,
        Func<ItemOwner, StoredSetting?, StoredSetting?> instanceOwner, CancellationToken ct)
    {
        lock (gate)
        {
            if (state.Epoch != epoch || (!state.Reopened && users.HasAdmin()))
            {
                return Task.FromResult<ItemOwner?>(null);
            }

            // The setting first: it is the only step that can throw, and then nothing has changed.
            var user = users.ClaimAdmin(account, on, time.GetUtcNow(),
                owner => settings.Change(SettingsCatalogue.InstanceOwner, stored => instanceOwner(owner, stored)));
            Complete();
            state = state with { Epoch = Guid.NewGuid().ToString("N") };
            return Task.FromResult<ItemOwner?>(user);
        }
    }

    private void Complete()
    {
        (hash, expiresAt) = (null, null);
        state = state with { Reopened = false, CompletedAt = time.GetUtcNow() };
    }
}
