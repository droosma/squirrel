using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>KnowledgeStore adapter in process memory, for development and tests (D80). Items are checked against the capture store. Thread-safe.</summary>
public sealed class InMemoryKnowledgeStore(ICaptureStore items) : IKnowledgeStore
{
    private sealed class TopicData { public required KnowledgeTopic Topic; public required KnowledgeOwner Owner; }

    private sealed class EntityData
    {
        public required string Id; public required KnowledgeOwner Owner; public required string Type; public required string Name;
        public List<string> Aliases = []; public string? MergedInto; public string? Url; public string? Status; public string? CheckedAt;
    }

    private sealed record LinkData(KnowledgeOwner Owner, KnowledgeLink Link);

    private readonly Lock gate = new();
    private readonly Dictionary<string, TopicData> topics = [];
    private readonly Dictionary<string, EntityData> entities = [];
    private readonly List<LinkData> links = [];
    private readonly List<(KnowledgeOwner Owner, KnowledgeClaim Claim)> claims = [];
    private readonly List<(KnowledgeOwner Owner, DigestRun Run)> runs = [];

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
        return Task.FromResult(UpdateRun(owner, runId, r => r with { Status = status, FinishedAt = Now(), TopicsUpdated = topicsUpdated, ItemsFolded = itemsFolded, Skipped = skipped }));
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

            links.Add(new LinkData(owner, link));
            return true;
        }
    }

    /// <summary>The id to store for a node: an entity resolves to its merge target. Null when a topic or entity is not the owner's. Items are checked by the caller.</summary>
    private string? NodeId(KnowledgeOwner owner, string type, string id) => type switch
    {
        KnowledgeModel.Topic => topics.TryGetValue(id, out var t) && t.Owner == owner ? id : null,
        KnowledgeModel.Entity => entities.TryGetValue(id, out var e) && e.Owner == owner ? Resolve(e).Id : null,
        _ => id,
    };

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
