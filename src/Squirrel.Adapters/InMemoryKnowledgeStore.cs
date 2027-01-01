using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>KnowledgeStore adapter in process memory, for development and tests (D80). Items are checked against the capture store. Thread-safe.</summary>
public sealed class InMemoryKnowledgeStore(ICaptureStore items) : IKnowledgeStore
{
    private sealed class TopicData { public required KnowledgeTopic Topic; public required KnowledgeOwner Owner; }

    private sealed class EntityData
    {
        public required string Id; public required KnowledgeOwner Owner; public required string Type; public required string Name;
        public List<string> Aliases = []; public DateTimeOffset CreatedAt = DateTimeOffset.UtcNow; public string? MergedInto; public string? Url; public string? Status; public string? CheckedAt;
    }

    private sealed record LinkData(KnowledgeOwner Owner, KnowledgeLink Link, DateTimeOffset CreatedAt, long Number);

    private readonly Lock gate = new();
    private readonly Dictionary<string, TopicData> topics = [];
    private readonly Dictionary<string, EntityData> entities = [];
    private readonly List<LinkData> links = [];
    private long lastLink;
    private readonly List<(KnowledgeOwner Owner, KnowledgeClaim Claim)> claims = [];
    private readonly List<(KnowledgeOwner Owner, DigestRun Run)> runs = [];

    /// <summary>Taken by a hold on an item and by the delete of a user. One for all items: they run one at a time.</summary>
    internal SemaphoreSlim HoldGate { get; } = new(1, 1);

    private sealed class Hold(SemaphoreSlim gate, ItemOwner? owner) : IItemHold
    {
        private SemaphoreSlim? held = gate;

        public ItemOwner? Owner => owner;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref held, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }

    public async Task<IItemHold?> HoldItemAsync(string itemId, CancellationToken cancellationToken)
    {
        await HoldGate.WaitAsync(cancellationToken);
        try
        {
            if (await items.GetAsync(itemId, cancellationToken) is { } item)
            {
                return new Hold(HoldGate, item.Owner);
            }
        }
        catch
        {
            HoldGate.Release();
            throw;
        }

        HoldGate.Release();
        return null;
    }

    /// <summary>Drops the claims and evidence links of deleted items, like the foreign keys of the PostgreSQL adapter.</summary>
    private async Task PurgeAsync(CancellationToken cancellationToken)
    {
        string[] ids;
        lock (gate)
        {
            ids = claims.Select(c => c.Claim.ItemId).Concat(links.Select(l => l.Link.SourceItemId).OfType<string>()).Distinct().ToArray();
        }

        foreach (var id in ids)
        {
            if (await items.GetAsync(id, cancellationToken) is null)
            {
                lock (gate)
                {
                    claims.RemoveAll(c => c.Claim.ItemId == id);
                    links.RemoveAll(l => l.Link.SourceItemId == id);
                }
            }
        }
    }

    /// <summary>Deletes the whole graph and the digest runs of <paramref name="owner"/>. Returns the ids of the runs.</summary>
    internal HashSet<string> DeleteOwner(KnowledgeOwner owner)
    {
        lock (gate)
        {
            var runIds = runs.Where(r => r.Owner == owner).Select(r => r.Run.Id).ToHashSet(StringComparer.Ordinal);
            runs.RemoveAll(r => r.Owner == owner);
            links.RemoveAll(l => l.Owner == owner);
            claims.RemoveAll(c => c.Owner == owner);
            foreach (var id in topics.Where(t => t.Value.Owner == owner).Select(t => t.Key).ToList())
            {
                topics.Remove(id);
            }

            foreach (var id in entities.Where(e => e.Value.Owner == owner).Select(e => e.Key).ToList())
            {
                entities.Remove(id);
            }

            return runIds;
        }
    }

    /// <summary>
    /// Brings the graph and the digest runs of <paramref name="from"/> to <paramref name="into"/>. Returns which topic went into which,
    /// and the runs that it ended.
    /// </summary>
    internal (IReadOnlyDictionary<string, string> Topics, IReadOnlyDictionary<string, string> Entities, HashSet<string> EndedRuns) MoveOwner(KnowledgeOwner from, KnowledgeOwner into)
    {
        lock (gate)
        {
            var ended = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < runs.Count; i++)
            {
                var (owner, run) = runs[i];
                if (owner != from && owner != into)
                {
                    continue;
                }

                if (!DigestRunStatus.Finished.Contains(run.Status))
                {
                    ended.Add(run.Id);
                    run = run with { Status = DigestRunStatus.Failed, FinishedAt = Now() };
                }

                runs[i] = (into, run);
            }

            var topicMap = MoveTopics(from, into);
            var entityMap = MoveEntities(from, into);
            MoveLinks(from, into, topicMap, entityMap);
            for (var i = 0; i < claims.Count; i++)
            {
                var (owner, claim) = claims[i];
                if (owner == from)
                {
                    var subject = claim.SubjectEntityId is { } id ? entityMap.GetValueOrDefault(id) ?? id : null;
                    claims[i] = (into, claim with { SubjectEntityId = subject });
                }
            }

            return (topicMap, entityMap, ended);
        }
    }

    private Dictionary<string, string> MoveTopics(KnowledgeOwner from, KnowledgeOwner into)
    {
        static MergeTopicNode Node(TopicData t) => new(t.Topic.Id, t.Topic.Name, CaptureValidator.ParseTimestamp(t.Topic.CreatedAt)!.Value);
        var theirs = topics.Values.Where(t => t.Owner == from).OrderBy(t => t.Topic.CreatedAt, StringComparer.Ordinal).ThenBy(t => t.Topic.Id, StringComparer.Ordinal).ToList();
        var map = MergeRules.Topics(theirs.Select(Node).ToList(), topics.Values.Where(t => t.Owner == into).Select(Node).ToList());
        foreach (var topic in theirs)
        {
            if (map.TryGetValue(topic.Topic.Id, out var target))
            {
                topics[target].Topic = MergeRules.Join(topics[target].Topic, topic.Topic) with { UpdatedAt = Now() };
                topics.Remove(topic.Topic.Id);
            }
            else
            {
                topic.Owner = into;
            }
        }

        return map;
    }

    private Dictionary<string, string> MoveEntities(KnowledgeOwner from, KnowledgeOwner into)
    {
        static MergeEntityNode Node(EntityData e) => new(e.Id, e.Type, KnowledgeModel.Key(e.Name), e.MergedInto);
        var theirs = entities.Values.Where(e => e.Owner == from).ToList();
        var (targets, removed) = MergeRules.Entities(theirs.Select(Node).ToList(), entities.Values.Where(e => e.Owner == into).Select(Node).ToList());
        foreach (var entity in theirs.OrderByDescending(e => e.MergedInto is null))
        {
            entity.Owner = into;
            if (!targets.TryGetValue(entity.Id, out var id))
            {
                continue;
            }

            var target = entities[id];
            foreach (var name in Names(entity).ToList())
            {
                if (!Keys(target).Contains(KnowledgeModel.Key(name)))
                {
                    target.Aliases.Add(name);
                }
            }

            if (target.Status is null)
            {
                (target.Url, target.Status, target.CheckedAt) = (entity.Url, entity.Status, entity.CheckedAt);
            }

            entity.Aliases = [];
            entity.MergedInto = id;
            if (removed.Contains(entity.Id))
            {
                entities.Remove(entity.Id);
            }
        }

        return targets;
    }

    private void MoveLinks(KnowledgeOwner from, KnowledgeOwner into, Dictionary<string, string> topicMap, Dictionary<string, string> entityMap)
    {
        var moved = links.Select((l, i) =>
        {
            if (l.Owner != from && l.Owner != into)
            {
                return (Data: l, Candidate: (MergeLink<int>?)null);
            }

            var (start, end) = MergeRules.Ends(l.Link.Kind, l.Link.FromId, l.Link.ToId, topicMap, entityMap);
            var data = l with { Owner = into, Link = l.Link with { FromId = start, ToId = end } };
            return (Data: data, Candidate: new MergeLink<int>(i, l.Owner == from, l.Link.Kind, start, end, l.Link.Origin));
        }).ToList();
        var dropped = MergeRules.Dropped(moved.Select(m => m.Candidate).OfType<MergeLink<int>>());
        links.Clear();
        links.AddRange(moved.Where((_, i) => !dropped.Contains(i)).Select(m => m.Data));
    }

    private static string Now() => CaptureValidator.FormatTimestamp(DateTimeOffset.UtcNow);

    public Task<KnowledgeTopic?> CreateTopicAsync(KnowledgeOwner owner, string name, string kind, string state, string? description, string? tag, CancellationToken cancellationToken)
    {
        name = KnowledgeModel.RequireName(name);
        KnowledgeModel.Require(KnowledgeModel.TopicKinds, kind, nameof(kind));
        KnowledgeModel.Require(KnowledgeModel.TopicStates, state, nameof(state));
        lock (gate)
        {
            if (topics.Values.Any(t => t.Owner == owner && KnowledgeModel.Key(t.Topic.Name) == KnowledgeModel.Key(name)))
            {
                return Task.FromResult<KnowledgeTopic?>(null);
            }

            var now = Now();
            var topic = new KnowledgeTopic(Guid.NewGuid().ToString("N"), name, kind, state, description, null, tag, now, now);
            topics[topic.Id] = new TopicData { Topic = topic, Owner = owner };
            return Task.FromResult<KnowledgeTopic?>(topic);
        }
    }

    public Task<bool> SetTopicStateAsync(KnowledgeOwner owner, string topicId, string state, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(KnowledgeModel.TopicStates, state, nameof(state));
        return Task.FromResult(Update(owner, topicId, t => t with { State = state }));
    }

    public Task<bool> SetDigestAsync(KnowledgeOwner owner, string topicId, string digest, string? lastItemId, int? builtFromItemCount, CancellationToken cancellationToken) =>
        Task.FromResult(Update(owner, topicId, t => t with { Digest = digest, DigestLastItemId = lastItemId, BuiltFromItemCount = builtFromItemCount, DigestVersion = (t.DigestVersion ?? 0) + 1 }));

    public Task<bool> SetDigestAsync(KnowledgeOwner owner, string topicId, string digest, string? lastItemId, int? builtFromItemCount, string runId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return runs.Any(r => r.Owner == owner && r.Run.Id == runId && r.Run.Status == DigestRunStatus.Running)
                ? SetDigestAsync(owner, topicId, digest, lastItemId, builtFromItemCount, cancellationToken)
                : Task.FromResult(false);
        }
    }

    public Task<(DigestRun Run, bool Created)> RequestDigestRunAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var open = runs.Where(r => r.Owner == owner && r.Run.Status is DigestRunStatus.Requested or DigestRunStatus.Running).Select(r => r.Run).FirstOrDefault();
            if (open is not null)
            {
                return Task.FromResult((open, false));
            }

            var run = new DigestRun(Guid.NewGuid().ToString("N"), DigestRunStatus.Requested, Now(), null, null, 0, 0, 0);
            runs.Add((owner, run));
            return Task.FromResult((run, true));
        }
    }

    public Task<DigestRun?> GetDigestRunAsync(KnowledgeOwner owner, string runId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<DigestRun?>(runs.Where(r => r.Owner == owner && r.Run.Id == runId).Select(r => r.Run).FirstOrDefault());
        }
    }

    public Task<DigestRun?> GetLatestDigestRunAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<DigestRun?>(runs.Where(r => r.Owner == owner).Select(r => r.Run).LastOrDefault());
        }
    }

    public Task<KnowledgeOwner?> GetDigestRunOwnerAsync(string runId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(runs.Where(r => r.Run.Id == runId).Select(r => (KnowledgeOwner?)r.Owner).FirstOrDefault());
        }
    }

    public Task<bool> StartDigestRunAsync(KnowledgeOwner owner, string runId, CancellationToken cancellationToken) =>
        Task.FromResult(UpdateRun(owner, runId, r => DigestRunStatus.Finished.Contains(r.Status) ? null : r with { Status = DigestRunStatus.Running, StartedAt = r.StartedAt ?? Now() }));

    public Task<bool> FinishDigestRunAsync(KnowledgeOwner owner, string runId, string status, int topicsUpdated, int itemsFolded, int skipped, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(DigestRunStatus.Finished, status, nameof(status));
        return Task.FromResult(UpdateRun(owner, runId, r => DigestRunStatus.Finished.Contains(r.Status) ? null : r with { Status = status, FinishedAt = Now(), TopicsUpdated = topicsUpdated, ItemsFolded = itemsFolded, Skipped = skipped }));
    }

    private bool UpdateRun(KnowledgeOwner owner, string runId, Func<DigestRun, DigestRun?> change)
    {
        lock (gate)
        {
            var index = runs.FindIndex(r => r.Owner == owner && r.Run.Id == runId);
            if (index < 0 || change(runs[index].Run) is not { } changed)
            {
                return false;
            }

            runs[index] = (owner, changed);
            return true;
        }
    }

    public async Task<IReadOnlyList<CaptureItem>> ListItemsAfterAsync(KnowledgeOwner owner, string topicId, string? afterItemId, CancellationToken cancellationToken)
    {
        string[] ids;
        lock (gate)
        {
            ids = links.Where(l => l.Owner == owner && l.Link.Kind == "item-topic" && l.Link.ToId == topicId).Select(l => l.Link.FromId).ToArray();
        }

        var after = afterItemId is null ? -1 : Array.IndexOf(ids, afterItemId);
        var result = new List<CaptureItem>();
        foreach (var id in ids.Skip(after + 1))
        {
            if (await items.GetAsync(id, cancellationToken) is { } item)
            {
                result.Add(item);
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<string>> ListTopicItemIdsAsync(KnowledgeOwner owner, string topicId, CancellationToken cancellationToken) =>
        (await TopicItemsAsync(owner, topicId, cancellationToken)).Select(x => x.Item.Id).ToList();

    public async Task<TopicItemPage> ListTopicItemsAsync(KnowledgeOwner owner, string topicId, string? continuationToken, int limit, CancellationToken cancellationToken)
    {
        var before = KeysetToken.DecodeTopicItems(continuationToken);
        return Part(await TopicItemsAsync(owner, topicId, cancellationToken), before, limit);
    }

    public async Task<TopicItemPage> ListEntityTopicItemsAsync(KnowledgeOwner owner, string topicId, string entityId, string? continuationToken, int limit, CancellationToken cancellationToken)
    {
        var before = KeysetToken.DecodeTopicItems(continuationToken);
        var all = await TopicItemsAsync(owner, topicId, cancellationToken);
        HashSet<string> named;
        lock (gate)
        {
            named = [.. links.Where(l => l.Owner == owner && l.Link.ToId == entityId && KnowledgeModel.LinkKinds[l.Link.Kind] == (KnowledgeModel.Item, KnowledgeModel.Entity))
                .Select(l => l.Link.FromId)];
        }

        return Part([.. all.Where(x => named.Contains(x.Item.Id))], before, limit);
    }

    private static TopicItemPage Part(List<(long Number, CaptureItem Item)> all, long before, int limit)
    {
        var rows = all.Where(x => x.Number < before).OrderByDescending(x => x.Number).Take(limit + 1).ToList();
        var next = rows.Count > limit ? KeysetToken.EncodeTopicItems(rows[limit - 1].Number) : null;
        return new TopicItemPage([.. rows.Take(limit).Select(x => x.Item)], next, all.Count);
    }

    /// <summary>The items of the topic that exist, with the number of their link, in the order they joined.</summary>
    private async Task<List<(long Number, CaptureItem Item)>> TopicItemsAsync(KnowledgeOwner owner, string topicId, CancellationToken cancellationToken)
    {
        (long Number, string Id)[] linked;
        lock (gate)
        {
            linked = links.Where(l => l.Owner == owner && l.Link.Kind == "item-topic" && l.Link.ToId == topicId).Select(l => (l.Number, l.Link.FromId)).ToArray();
        }

        var result = new List<(long, CaptureItem)>();
        foreach (var (number, id) in linked)
        {
            if (await items.GetAsync(id, cancellationToken) is { } item)
            {
                result.Add((number, item));
            }
        }

        return result;
    }

    public async Task<int> CountItemsWithoutTopicAsync(OwnerScope scope, CancellationToken cancellationToken)
    {
        var owner = new KnowledgeOwner(scope.Owner.Provider, scope.Owner.UserId);
        HashSet<string> linked;
        lock (gate)
        {
            linked = links.Where(l => l.Owner == owner && l.Link.Kind == "item-topic").Select(l => l.Link.FromId).ToHashSet();
        }

        var count = 0;
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
        do
        {
            var page = await items.ListAsync(scope, query, cancellationToken);
            count += page.Items.Count(i => i.Summary is not null && !linked.Contains(i.Id));
            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);
        return count;
    }

    private bool Update(KnowledgeOwner owner, string topicId, Func<KnowledgeTopic, KnowledgeTopic> change)
    {
        lock (gate)
        {
            if (!topics.TryGetValue(topicId, out var data) || data.Owner != owner)
            {
                return false;
            }

            data.Topic = change(data.Topic) with { UpdatedAt = Now() };
            return true;
        }
    }

    public async Task<IReadOnlyList<KnowledgeTopicSummary>> ListTopicsAsync(KnowledgeOwner owner, string? state, CancellationToken cancellationToken)
    {
        if (state is not null)
        {
            KnowledgeModel.Require(KnowledgeModel.TopicStates, state, nameof(state));
        }

        await PurgeAsync(cancellationToken);
        lock (gate)
        {
            IReadOnlyList<KnowledgeTopicSummary> list = topics.Values
                .Where(t => t.Owner == owner && (state is null || t.Topic.State == state))
                .OrderBy(t => KnowledgeModel.Key(t.Topic.Name), StringComparer.Ordinal).ThenBy(t => t.Topic.Id, StringComparer.Ordinal)
                .Select(t => new KnowledgeTopicSummary(t.Topic, links.Count(l => l.Owner == owner && l.Link.Kind == "item-topic" && l.Link.ToId == t.Topic.Id)))
                .ToList();
            return list;
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> ListLastCapturedAtAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        (string TopicId, string ItemId)[] linked;
        lock (gate)
        {
            linked = links.Where(l => l.Owner == owner && l.Link.Kind == "item-topic").Select(l => (l.Link.ToId, l.Link.FromId)).ToArray();
        }

        var last = new Dictionary<string, string>();
        foreach (var (topicId, itemId) in linked)
        {
            if (await items.GetAsync(itemId, cancellationToken) is { } item
                && (!last.TryGetValue(topicId, out var newest) || string.CompareOrdinal(item.CapturedAt, newest) > 0))
            {
                last[topicId] = item.CapturedAt;
            }
        }

        return last;
    }

    public async Task<IReadOnlyList<ItemTopic>> ListTopicsOfItemAsync(KnowledgeOwner owner, string itemId, CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        lock (gate)
        {
            var held = links.Where(l => l.Owner == owner && l.Link.Kind == "item-topic" && l.Link.FromId == itemId).Select(l => l.Link.ToId).ToHashSet(StringComparer.Ordinal);
            return topics.Values.Where(t => t.Owner == owner && held.Contains(t.Topic.Id))
                .OrderBy(t => KnowledgeModel.Key(t.Topic.Name), StringComparer.Ordinal).ThenBy(t => t.Topic.Id, StringComparer.Ordinal)
                .Select(t => new ItemTopic(t.Topic.Id, t.Topic.Name))
                .ToList();
        }
    }

    public Task<KnowledgeTopic?> GetTopicAsync(KnowledgeOwner owner, string topicId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(topics.TryGetValue(topicId, out var data) && data.Owner == owner ? data.Topic : null);
        }
    }

    public Task<KnowledgeEntity> UpsertEntityAsync(KnowledgeOwner owner, string type, string name, IReadOnlyCollection<string> aliases, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(KnowledgeModel.EntityTypes, type, nameof(type));
        name = KnowledgeModel.RequireName(name);
        lock (gate)
        {
            var key = KnowledgeModel.Key(name);
            var found = entities.Values.Where(e => e.Owner == owner && e.Type == type && Keys(e).Contains(key)).OrderBy(e => e.MergedInto is not null).FirstOrDefault();
            EntityData entity;
            if (found is null)
            {
                var id = Guid.NewGuid().ToString("N");
                entity = entities[id] = new EntityData { Id = id, Owner = owner, Type = type, Name = name };
            }
            else
            {
                entity = Resolve(found);
            }

            foreach (var alias in aliases.Select(a => a.Trim()).Where(a => a.Length > 0))
            {
                if (!Keys(entity).Contains(KnowledgeModel.Key(alias)))
                {
                    entity.Aliases.Add(alias);
                }
            }

            return Task.FromResult(ToEntity(entity));
        }
    }

    public Task<KnowledgeEntity?> GetEntityAsync(KnowledgeOwner owner, string entityId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(entities.TryGetValue(entityId, out var e) && e.Owner == owner ? ToEntity(Resolve(e)) : null);
        }
    }

    public async Task<IReadOnlyDictionary<string, KnowledgeEntity>> GetEntitiesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, KnowledgeEntity>();
        foreach (var id in entityIds.Distinct())
        {
            if (await GetEntityAsync(owner, id, cancellationToken) is { } entity)
            {
                found[id] = entity;
            }
        }

        return found;
    }

    public Task<bool> SetEntityCheckAsync(KnowledgeOwner owner, string entityId, string? url, string status, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(EntityStatus.All, status, nameof(status));
        lock (gate)
        {
            if (!entities.TryGetValue(entityId, out var e) || e.Owner != owner)
            {
                return Task.FromResult(false);
            }

            var target = Resolve(e);
            (target.Url, target.Status, target.CheckedAt) = (url, status, Now());
            return Task.FromResult(true);
        }
    }

    public Task<bool> MergeEntityAsync(KnowledgeOwner owner, string fromId, string intoId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!entities.TryGetValue(fromId, out var from) || !entities.TryGetValue(intoId, out var into) || from.Owner != owner || into.Owner != owner)
            {
                return Task.FromResult(false);
            }

            from = Resolve(from);
            into = Resolve(into);
            if (from == into || from.Type != into.Type)
            {
                return Task.FromResult(false);
            }

            foreach (var alias in Names(from).Where(n => !Keys(into).Contains(KnowledgeModel.Key(n))))
            {
                into.Aliases.Add(alias);
            }

            from.MergedInto = into.Id;
            for (var i = 0; i < links.Count; i++)
            {
                var l = links[i];
                var moved = l.Link with
                {
                    FromId = ToTarget(owner, KnowledgeModel.LinkKinds[l.Link.Kind].From, l.Link.FromId, from.Id, into.Id),
                    ToId = ToTarget(owner, KnowledgeModel.LinkKinds[l.Link.Kind].To, l.Link.ToId, from.Id, into.Id),
                };
                links[i] = l with { Link = moved };
            }

            for (var i = 0; i < claims.Count; i++)
            {
                if (claims[i].Claim.SubjectEntityId == from.Id)
                {
                    claims[i] = claims[i] with { Claim = claims[i].Claim with { SubjectEntityId = into.Id } };
                }
            }

            // Moving can make two links equal: keep the first.
            var seen = new HashSet<(KnowledgeOwner, string, string, string)>();
            links.RemoveAll(l => !seen.Add((l.Owner, l.Link.Kind, l.Link.FromId, l.Link.ToId)));
            return Task.FromResult(true);
        }
    }

    private static string ToTarget(KnowledgeOwner owner, string type, string id, string fromId, string intoId) =>
        type == KnowledgeModel.Entity && id == fromId ? intoId : id;

    public Task<IReadOnlyList<KnowledgeEntity>> FindEntityCandidatesAsync(KnowledgeOwner owner, string text, int limit, CancellationToken cancellationToken)
    {
        var prefix = KnowledgeModel.Key(text);
        lock (gate)
        {
            IReadOnlyList<KnowledgeEntity> list = entities.Values
                .Where(e => e.Owner == owner && e.MergedInto is null && Keys(e).Any(k => k.StartsWith(prefix, StringComparison.Ordinal)))
                .OrderBy(e => KnowledgeModel.Key(e.Name), StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal)
                .Take(limit).Select(ToEntity).ToList();
            return Task.FromResult(list);
        }
    }

    public async Task<bool> AddLinkAsync(KnowledgeOwner owner, KnowledgeLink link, CancellationToken cancellationToken)
    {
        if (!KnowledgeModel.LinkKinds.TryGetValue(link.Kind, out var types))
        {
            throw new ArgumentException($"Link kind '{link.Kind}' is not one of: {string.Join(", ", KnowledgeModel.LinkKinds.Keys)}.", nameof(link));
        }

        KnowledgeModel.Require(KnowledgeModel.Origins, link.Origin, "origin");
        if (link.Kind == KnowledgeModel.Mentions)
        {
            if (link.FromId == link.ToId || !await IsOwnItemAsync(owner, link.FromId, cancellationToken) || !await IsOwnItemAsync(owner, link.ToId, cancellationToken))
            {
                return false;
            }

            link = link with { SourceItemId = link.FromId };
        }

        if (link.SourceItemId is not null && await items.GetAsync(link.SourceItemId, cancellationToken) is null
            || types.From == KnowledgeModel.Item && await items.GetAsync(link.FromId, cancellationToken) is null
            || types.To == KnowledgeModel.Item && await items.GetAsync(link.ToId, cancellationToken) is null)
        {
            return false;
        }

        lock (gate)
        {
            var from = NodeId(owner, types.From, link.FromId);
            var to = NodeId(owner, types.To, link.ToId);
            if (from is null || to is null)
            {
                return false;
            }

            link = link with { FromId = from, ToId = to };
            if (links.Any(l => l.Owner == owner && l.Link.Kind == link.Kind && l.Link.FromId == from && l.Link.ToId == to))
            {
                return false;
            }

            links.Add(new LinkData(owner, link, DateTimeOffset.UtcNow, ++lastLink));
            return true;
        }
    }

    public Task RemoveLinksAsync(KnowledgeOwner owner, string kind, string fromId, string keepToId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            links.RemoveAll(l => l.Owner == owner && l.Link.Kind == kind && l.Link.FromId == fromId && l.Link.ToId != keepToId);
        }

        return Task.CompletedTask;
    }

    /// <summary>True when the item exists and has no other owner.</summary>
    private async Task<bool> IsOwnItemAsync(KnowledgeOwner owner, string id, CancellationToken cancellationToken) =>
        await items.GetAsync(id, cancellationToken) is { } item && (item.Owner is null || owner.For(item) == owner);

    public async Task<IReadOnlyList<ItemEdge>> ListItemEdgesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        var wanted = itemIds.ToHashSet(StringComparer.Ordinal);
        LinkData[] found;
        lock (gate)
        {
            found = links.Where(l => l.Owner == owner && l.Link.Kind == KnowledgeModel.Mentions && (wanted.Contains(l.Link.FromId) || wanted.Contains(l.Link.ToId)))
                .OrderBy(l => l.CreatedAt).ToArray();
        }

        var edges = new List<ItemEdge>();
        foreach (var l in found)
        {
            if (await items.GetAsync(l.Link.FromId, cancellationToken) is not null && await items.GetAsync(l.Link.ToId, cancellationToken) is not null)
            {
                edges.Add(new ItemEdge(l.Link.FromId, l.Link.ToId, l.CreatedAt));
            }
        }

        return edges;
    }

    /// <summary>The id to store for a node: an entity resolves to its merge target. Null when a topic or entity is not the owner's. Items are checked by the caller.</summary>
    private string? NodeId(KnowledgeOwner owner, string type, string id) => type switch
    {
        KnowledgeModel.Topic => topics.TryGetValue(id, out var t) && t.Owner == owner ? id : null,
        KnowledgeModel.Entity => entities.TryGetValue(id, out var e) && e.Owner == owner ? Resolve(e).Id : null,
        _ => id,
    };

    public async Task<IReadOnlyDictionary<string, string>> ListCreatorNamesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        lock (gate)
        {
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var l in links.Where(l => l.Owner == owner && l.Link.Kind == KnowledgeModel.CreatedBy && itemIds.Contains(l.Link.FromId)))
            {
                if (entities.TryGetValue(l.Link.ToId, out var entity))
                {
                    names[l.Link.FromId] = Resolve(entity).Name;
                }
            }

            return names;
        }
    }

    public async Task<ItemCreator?> GetCreatorAsync(OwnerScope scope, string itemId, CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        var owner = new KnowledgeOwner(scope.Owner.Provider, scope.Owner.UserId);
        string name;
        string[] ids;
        lock (gate)
        {
            var mine = links.Where(l => l.Owner == owner && l.Link.Kind == KnowledgeModel.CreatedBy).ToList();
            if (mine.LastOrDefault(l => l.Link.FromId == itemId) is not { } link || !entities.TryGetValue(link.Link.ToId, out var entity))
            {
                return null;
            }

            name = Resolve(entity).Name;
            ids = mine.Where(l => l.Link.ToId == link.Link.ToId && l.Link.FromId != itemId).Select(l => l.Link.FromId).Distinct(StringComparer.Ordinal).ToArray();
        }

        var others = new List<CaptureItem>();
        foreach (var id in ids)
        {
            if (await items.GetAsync(scope, id, cancellationToken) is { } item)
            {
                others.Add(item);
            }
        }

        return new ItemCreator(name, others.OrderByDescending(i => i.CapturedAt, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal)
            .Take(ItemCreator.MaxItems).Select(i => new CreatorItem(i.Id, i.DisplayTitle ?? i.Title, i.Url, i.SourceType, name, i.CapturedAt)).ToList());
    }

    public async Task<IReadOnlyList<KnowledgeNeighbour>> NeighboursAsync(KnowledgeOwner owner, string nodeType, string nodeId, int depth, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require([KnowledgeModel.Item, KnowledgeModel.Topic, KnowledgeModel.Entity], nodeType, nameof(nodeType));
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, KnowledgeModel.MaxDepth);
        await PurgeAsync(cancellationToken);
        lock (gate)
        {
            if (nodeType == KnowledgeModel.Entity && entities.TryGetValue(nodeId, out var e) && e.Owner == owner)
            {
                nodeId = Resolve(e).Id;
            }

            var seen = new HashSet<(string, string)> { (nodeType, nodeId) };
            var frontier = new List<(string Type, string Id)> { (nodeType, nodeId) };
            var result = new List<KnowledgeNeighbour>();
            for (var d = 1; d <= depth; d++)
            {
                var next = new List<(string, string)>();
                foreach (var l in links.Where(l => l.Owner == owner))
                {
                    var (ft, tt) = KnowledgeModel.LinkKinds[l.Link.Kind];
                    var a = (ft, l.Link.FromId);
                    var b = (tt, l.Link.ToId);
                    foreach (var (near, far) in new[] { (a, b), (b, a) })
                    {
                        if (frontier.Contains(near) && seen.Add(far))
                        {
                            next.Add(far);
                            result.Add(new KnowledgeNeighbour(far.Item1, far.Item2, d));
                        }
                    }
                }

                frontier = next;
            }

            return result.OrderBy(n => n.Depth).ThenBy(n => n.Type, StringComparer.Ordinal).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();
        }
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<KnowledgeNeighbour>>> NeighboursOfAsync(KnowledgeOwner owner, string nodeType,
        IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require([KnowledgeModel.Item, KnowledgeModel.Topic, KnowledgeModel.Entity], nodeType, nameof(nodeType));
        var result = new Dictionary<string, IReadOnlyList<KnowledgeNeighbour>>();
        foreach (var id in nodeIds.Distinct())
        {
            result[id] = await NeighboursAsync(owner, nodeType, id, 1, cancellationToken);
        }

        return result;
    }

    public async Task<KnowledgeGraph> ReadGraphAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        lock (gate)
        {
            return new KnowledgeGraph(
                [.. entities.Values.Where(e => e.Owner == owner && e.MergedInto is null)
                    .Select(e => new VaultEntity(new KnowledgeEntity(e.Id, e.Type, e.Name, [.. e.Aliases.Order(StringComparer.Ordinal)], e.Url, e.Status, e.CheckedAt), e.CreatedAt))],
                [.. links.Where(l => l.Owner == owner).Select(l => l.Link)]);
        }
    }

    public async Task<KnowledgeClaim?> AddClaimAsync(KnowledgeOwner owner, string itemId, string text, string? quote, string? subjectEntityId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("A claim needs text.", nameof(text));
        }

        if (await items.GetAsync(itemId, cancellationToken) is null)
        {
            return null;
        }

        lock (gate)
        {
            string? subject = null;
            if (subjectEntityId is not null)
            {
                subject = NodeId(owner, KnowledgeModel.Entity, subjectEntityId);
                if (subject is null)
                {
                    return null;
                }
            }

            var claim = new KnowledgeClaim(Guid.NewGuid().ToString("N"), itemId, text, quote, subject);
            claims.Add((owner, claim));
            return claim;
        }
    }

    public async Task<IReadOnlyList<KnowledgeClaim>> ListClaimsAsync(KnowledgeOwner owner, string itemId, CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        lock (gate)
        {
            return claims.Where(c => c.Owner == owner && c.Claim.ItemId == itemId).Select(c => c.Claim).ToList();
        }
    }

    public async Task MoveToItemOwnersAsync(CancellationToken cancellationToken)
    {
        await PurgeAsync(cancellationToken);
        string[] ids;
        lock (gate)
        {
            ids = claims.Select(c => c.Claim.ItemId).Concat(links.Select(l => ItemOf(l.Link)).OfType<string>()).Distinct().ToArray();
        }

        var owners = new Dictionary<string, KnowledgeOwner>();
        foreach (var id in ids)
        {
            if ((await items.GetAsync(id, cancellationToken))?.Owner is { } owner)
            {
                owners[id] = new KnowledgeOwner(owner.Provider, owner.UserId);
            }
        }

        lock (gate)
        {
            Move(owners);
        }
    }

    /// <summary>The item a link comes from: its evidence, else the item it starts at.</summary>
    private static string? ItemOf(KnowledgeLink link) =>
        link.SourceItemId ?? (KnowledgeModel.LinkKinds[link.Kind].From == KnowledgeModel.Item ? link.FromId : null);

    private void Move(Dictionary<string, KnowledgeOwner> owners)
    {
        KnowledgeOwner? TargetOf(string? item, KnowledgeOwner row) => item is not null && owners.TryGetValue(item, out var o) && o != row ? o : null;
        var movingLinks = links.Select(l => (Row: l, To: TargetOf(ItemOf(l.Link), l.Owner))).Where(m => m.To is not null).Select(m => (m.Row, To: m.To!.Value)).ToList();
        var movingClaims = claims.Select(c => (Row: c, To: TargetOf(c.Claim.ItemId, c.Owner))).Where(m => m.To is not null).Select(m => (m.Row, To: m.To!.Value)).ToList();
        var newTopics = new Dictionary<(string Old, KnowledgeOwner To), string>();
        var newEntities = new Dictionary<(string Old, KnowledgeOwner To), string>();

        string Counterpart(string type, string id, KnowledgeOwner to)
        {
            if (type == KnowledgeModel.Topic)
            {
                if (!newTopics.TryGetValue((id, to), out var topicId))
                {
                    var old = topics[id].Topic;
                    topicId = topics.Values.FirstOrDefault(t => t.Owner == to && KnowledgeModel.Key(t.Topic.Name) == KnowledgeModel.Key(old.Name))?.Topic.Id;
                    if (topicId is null)
                    {
                        topicId = Guid.NewGuid().ToString("N");
                        topics[topicId] = new TopicData { Owner = to, Topic = new KnowledgeTopic(topicId, old.Name, old.Kind, "proposed", null, null, null, old.CreatedAt, Now()) };
                    }

                    newTopics[(id, to)] = topicId;
                }

                return topicId;
            }

            if (type != KnowledgeModel.Entity)
            {
                return id;
            }

            if (!newEntities.TryGetValue((id, to), out var entityId))
            {
                var old = entities[id];
                var found = entities.Values.FirstOrDefault(e => e.Owner == to && e.Type == old.Type && KnowledgeModel.Key(e.Name) == KnowledgeModel.Key(old.Name));
                if (found is null)
                {
                    var created = Guid.NewGuid().ToString("N");
                    found = entities[created] = new EntityData { Id = created, Owner = to, Type = old.Type, Name = old.Name, Url = old.Url, Status = old.Status, CheckedAt = old.CheckedAt };
                }

                newEntities[(id, to)] = entityId = Resolve(found).Id;
            }

            return entityId;
        }

        var changedTopics = new HashSet<string>();
        foreach (var (row, to) in movingLinks)
        {
            var (fromType, toType) = KnowledgeModel.LinkKinds[row.Link.Kind];
            var link = row.Link with { FromId = Counterpart(fromType, row.Link.FromId, to), ToId = Counterpart(toType, row.Link.ToId, to) };
            if (link.Kind == "item-topic")
            {
                changedTopics.Add(row.Link.ToId);
                changedTopics.Add(link.ToId);
            }

            var index = links.FindIndex(l => ReferenceEquals(l, row));
            if (links.Any(l => l.Owner == to && l.Link.Kind == link.Kind && l.Link.FromId == link.FromId && l.Link.ToId == link.ToId))
            {
                links.RemoveAt(index);
            }
            else
            {
                links[index] = row with { Owner = to, Link = link };
            }
        }

        foreach (var (row, to) in movingClaims)
        {
            var subject = row.Claim.SubjectEntityId is { } id ? Counterpart(KnowledgeModel.Entity, id, to) : null;
            var index = claims.IndexOf(row);
            if (claims.Any(c => c.Owner == to && c.Claim.ItemId == row.Claim.ItemId && c.Claim.Text == row.Claim.Text))
            {
                claims.RemoveAt(index);
            }
            else
            {
                claims[index] = (to, row.Claim with { SubjectEntityId = subject });
            }
        }

        // A link between topics and entities is one row for all items that support it: the old graph keeps a copy when its items still use both ends.
        string? UsedBy(KnowledgeOwner owner, string node) =>
            links.FirstOrDefault(l => l.Owner == owner && l.Link.ToId == node && KnowledgeModel.LinkKinds[l.Link.Kind].From == KnowledgeModel.Item)?.Link.FromId
            ?? claims.FirstOrDefault(c => c.Owner == owner && c.Claim.SubjectEntityId == node).Claim?.ItemId;
        foreach (var (row, _) in movingLinks)
        {
            var (fromType, toType) = KnowledgeModel.LinkKinds[row.Link.Kind];
            if (fromType != KnowledgeModel.Item && toType != KnowledgeModel.Item
                && UsedBy(row.Owner, row.Link.FromId) is { } item && UsedBy(row.Owner, row.Link.ToId) is not null
                && !links.Any(l => l.Owner == row.Owner && l.Link.Kind == row.Link.Kind && l.Link.FromId == row.Link.FromId && l.Link.ToId == row.Link.ToId))
            {
                links.Add(row with { Link = row.Link with { Origin = "model", SourceItemId = item } });
            }
        }

        foreach (var id in changedTopics)
        {
            var data = topics[id];
            data.Topic = data.Topic with { Digest = null, DigestLastItemId = null, BuiltFromItemCount = null, UpdatedAt = Now() };
        }

        foreach (var id in newTopics.Keys.Select(k => k.Old).Distinct())
        {
            var topic = topics[id].Topic;
            if (topic is { State: "proposed", Description: null, Tag: null }
                && !links.Any(l => (KnowledgeModel.LinkKinds[l.Link.Kind].From == KnowledgeModel.Topic && l.Link.FromId == id)
                    || (KnowledgeModel.LinkKinds[l.Link.Kind].To == KnowledgeModel.Topic && l.Link.ToId == id)))
            {
                topics.Remove(id);
            }
        }

        // An entity and the entities merged into it are used, or not, as one.
        foreach (var targets in newEntities.GroupBy(p => p.Key.Old, p => p.Value))
        {
            var group = entities.Values.Where(e => Resolve(e).Id == targets.Key).ToList();
            if (group.Any(e => links.Any(l => (KnowledgeModel.LinkKinds[l.Link.Kind].From == KnowledgeModel.Entity && l.Link.FromId == e.Id)
                    || (KnowledgeModel.LinkKinds[l.Link.Kind].To == KnowledgeModel.Entity && l.Link.ToId == e.Id))
                || claims.Any(c => c.Claim.SubjectEntityId == e.Id)))
            {
                continue;
            }

            // Only when the entity goes to one user: an alias from one user's item must not reach another user's graph.
            if (targets.Count() == 1)
            {
                var target = entities[targets.Single()];
                target.Aliases.AddRange(entities[targets.Key].Aliases.Where(a => !Keys(target).Contains(KnowledgeModel.Key(a))).ToList());
            }

            foreach (var entity in group)
            {
                entities.Remove(entity.Id);
            }
        }
    }

    private EntityData Resolve(EntityData e)
    {
        while (e.MergedInto is { } next)
        {
            e = entities[next];
        }

        return e;
    }

    private static IEnumerable<string> Names(EntityData e) => e.Aliases.Prepend(e.Name);

    private static IEnumerable<string> Keys(EntityData e) => Names(e).Select(KnowledgeModel.Key);

    private static KnowledgeEntity ToEntity(EntityData e) => new(e.Id, e.Type, e.Name, e.Aliases.OrderBy(a => a, StringComparer.Ordinal).ToList(), e.Url, e.Status, e.CheckedAt);

    internal List<KnowledgeLink> LinksOf(KnowledgeOwner owner, string kind)
    {
        lock (gate)
        {
            return links.Where(l => l.Owner == owner && l.Link.Kind == kind).Select(l => l.Link).ToList();
        }
    }

    /// <summary>
    /// A scoped, read-only view of the owner's knowledge rows for the recall adapter (InMemoryRecallStore): the topics
    /// of every state, the entities that are not merged (a merged entity is its target, its old names now aliases),
    /// and the owner's links and claims.
    /// </summary>
    internal KnowledgeSnapshot Snapshot(KnowledgeOwner owner)
    {
        lock (gate)
        {
            return new KnowledgeSnapshot(
                topics.Values.Where(t => t.Owner == owner).Select(t => t.Topic).ToList(),
                entities.Values.Where(e => e.Owner == owner && e.MergedInto is null).Select(ToEntity).ToList(),
                links.Where(l => l.Owner == owner).Select(l => l.Link).ToList(),
                claims.Where(c => c.Owner == owner).Select(c => c.Claim).ToList());
        }
    }
}

/// <summary>The owner's knowledge rows at one moment, for the recall adapter (InMemoryKnowledgeStore.Snapshot).</summary>
internal sealed record KnowledgeSnapshot(
    IReadOnlyList<KnowledgeTopic> Topics,
    IReadOnlyList<KnowledgeEntity> Entities,
    IReadOnlyList<KnowledgeLink> Links,
    IReadOnlyList<KnowledgeClaim> Claims);
