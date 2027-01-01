using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>KnowledgeStore adapter: the topics, entities, entity_aliases, claims and links tables (D80). Plain tables, no extension (D81).</summary>
public sealed class PostgresKnowledgeStore(IDbContextFactory<SquirrelDbContext> contexts) : IKnowledgeStore
{
    /// <summary>The longest list of ids in one question.</summary>
    private const int IdsPerQuestion = 1000;

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string Format(DateTimeOffset value) => CaptureValidator.FormatTimestamp(value);

    private static KnowledgeTopic ToTopic(TopicRow t) => new(t.Id, t.Name, t.Kind, t.State, t.Description, t.Digest, t.Tag, Format(t.CreatedAt), Format(t.UpdatedAt), t.BuiltFromItemCount, t.DigestVersion, t.DigestLastItemId);

    private static IQueryable<TopicRow> Mine(SquirrelDbContext db, KnowledgeOwner o) => db.Topics.Where(t => t.Provider == o.Provider && t.UserId == o.UserId);

    private sealed record HeldItem(string? Provider, string? UserId);

    private sealed class Hold(SquirrelDbContext db, ItemOwner? owner) : IItemHold
    {
        public ItemOwner? Owner => owner;

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    /// <summary>A transaction that only holds the row lock: disposing the context rolls it back and releases the lock.</summary>
    public async Task<IItemHold?> HoldItemAsync(string itemId, CancellationToken cancellationToken)
    {
        var db = await contexts.CreateDbContextAsync(cancellationToken);
        try
        {
            await db.Database.BeginTransactionAsync(cancellationToken);
            // KEY SHARE: updates of the item and the foreign key checks of the writes under the hold go on.
            var found = await db.Database.SqlQuery<HeldItem>($"SELECT owner_provider AS provider, owner_user_id AS user_id FROM captures WHERE id = {itemId} FOR KEY SHARE").ToListAsync(cancellationToken);
            if (found.Count > 0)
            {
                return new Hold(db, found[0] is { Provider: { } provider, UserId: { } userId } ? new ItemOwner(provider, userId) : null);
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }

        await db.DisposeAsync();
        return null;
    }

    public async Task<KnowledgeTopic?> CreateTopicAsync(KnowledgeOwner owner, string name, string kind, string state, string? description, string? tag, CancellationToken cancellationToken)
    {
        name = KnowledgeModel.RequireName(name);
        KnowledgeModel.Require(KnowledgeModel.TopicKinds, kind, nameof(kind));
        KnowledgeModel.Require(KnowledgeModel.TopicStates, state, nameof(state));
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var row = new TopicRow
        {
            Id = NewId(), Provider = owner.Provider, UserId = owner.UserId, Name = name, NameKey = KnowledgeModel.Key(name), Kind = kind, State = state,
            Description = description, Tag = tag, CreatedAt = now, UpdatedAt = now,
        };
        db.Topics.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return null;
        }

        return ToTopic(row);
    }

    public async Task<bool> SetTopicStateAsync(KnowledgeOwner owner, string topicId, string state, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(KnowledgeModel.TopicStates, state, nameof(state));
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        return await Mine(db, owner).Where(t => t.Id == topicId).ExecuteUpdateAsync(s => s.SetProperty(t => t.State, state).SetProperty(t => t.UpdatedAt, now), cancellationToken) == 1;
    }

    public async Task<bool> SetDigestAsync(KnowledgeOwner owner, string topicId, string digest, string? lastItemId, int? builtFromItemCount, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await WriteDigestAsync(db, owner, topicId, digest, lastItemId, builtFromItemCount, cancellationToken);
    }

    private static async Task<bool> WriteDigestAsync(SquirrelDbContext db, KnowledgeOwner owner, string topicId, string digest, string? lastItemId, int? builtFromItemCount, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return await Mine(db, owner).Where(t => t.Id == topicId).ExecuteUpdateAsync(
            s => s.SetProperty(t => t.Digest, digest).SetProperty(t => t.DigestLastItemId, lastItemId).SetProperty(t => t.BuiltFromItemCount, builtFromItemCount)
                .SetProperty(t => t.DigestVersion, t => (t.DigestVersion ?? 0) + 1).SetProperty(t => t.UpdatedAt, now), cancellationToken) == 1;
    }

    public async Task<bool> SetDigestAsync(KnowledgeOwner owner, string topicId, string digest, string? lastItemId, int? builtFromItemCount, string runId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The lock on the run waits for a merge of users that ends it, and holds that one back until the digest is written.
        var running = await db.Database.SqlQuery<string>($"SELECT id AS \"Value\" FROM digest_runs WHERE id = {runId} AND provider = {owner.Provider} AND user_id = {owner.UserId} AND status = 'running' FOR SHARE").ToListAsync(cancellationToken);
        if (running.Count == 0)
        {
            return false;
        }

        var written = await WriteDigestAsync(db, owner, topicId, digest, lastItemId, builtFromItemCount, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return written;
    }

    private static DigestRun ToRun(DigestRunRow r) =>
        new(r.Id, r.Status, Format(r.RequestedAt), r.StartedAt is { } s ? Format(s) : null, r.FinishedAt is { } f ? Format(f) : null, r.TopicsUpdated, r.ItemsFolded, r.Skipped);

    private static IQueryable<DigestRunRow> Runs(SquirrelDbContext db, KnowledgeOwner o) => db.DigestRuns.Where(r => r.Provider == o.Provider && r.UserId == o.UserId);

    public async Task<(DigestRun Run, bool Created)> RequestDigestRunAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var open = await Runs(db, owner).AsNoTracking().FirstOrDefaultAsync(r => r.Status == DigestRunStatus.Requested || r.Status == DigestRunStatus.Running, cancellationToken);
        if (open is not null)
        {
            return (ToRun(open), false);
        }

        var row = new DigestRunRow { Id = NewId(), Provider = owner.Provider, UserId = owner.UserId, Status = DigestRunStatus.Requested, RequestedAt = DateTimeOffset.UtcNow };
        db.DigestRuns.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return (ToRun(row), true);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A parallel press won the partial unique index: return its run.
            await using var again = await contexts.CreateDbContextAsync(cancellationToken);
            return (ToRun(await Runs(again, owner).AsNoTracking().FirstAsync(r => r.Status == DigestRunStatus.Requested || r.Status == DigestRunStatus.Running, cancellationToken)), false);
        }
    }

    public async Task<DigestRun?> GetDigestRunAsync(KnowledgeOwner owner, string runId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await Runs(db, owner).AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);
        return row is null ? null : ToRun(row);
    }

    public async Task<DigestRun?> GetLatestDigestRunAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await Runs(db, owner).AsNoTracking().OrderByDescending(r => r.RequestedAt).FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : ToRun(row);
    }

    public async Task<KnowledgeOwner?> GetDigestRunOwnerAsync(string runId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await db.DigestRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);
        return row is null ? null : new KnowledgeOwner(row.Provider, row.UserId);
    }

    public async Task MoveToItemOwnersAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        // The function of the migration KnowledgePerItemOwner: one statement, so one transaction.
        await db.Database.ExecuteSqlRawAsync("SELECT squirrel_move_knowledge_to_item_owners()", cancellationToken);
    }

    public async Task<bool> StartDigestRunAsync(KnowledgeOwner owner, string runId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        return await Runs(db, owner).Where(r => r.Id == runId && (r.Status == DigestRunStatus.Requested || r.Status == DigestRunStatus.Running))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DigestRunStatus.Running).SetProperty(r => r.StartedAt, r => r.StartedAt ?? now), cancellationToken) == 1;
    }

    public async Task<bool> FinishDigestRunAsync(KnowledgeOwner owner, string runId, string status, int topicsUpdated, int itemsFolded, int skipped, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(DigestRunStatus.Finished, status, nameof(status));
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        return await Runs(db, owner).Where(r => r.Id == runId && (r.Status == DigestRunStatus.Requested || r.Status == DigestRunStatus.Running)).ExecuteUpdateAsync(
            s => s.SetProperty(r => r.Status, status).SetProperty(r => r.FinishedAt, now).SetProperty(r => r.TopicsUpdated, topicsUpdated)
                .SetProperty(r => r.ItemsFolded, itemsFolded).SetProperty(r => r.Skipped, skipped), cancellationToken) == 1;
    }

    // to_type adds nothing to the result; with it the index on the to end serves the read.
    private static IQueryable<LinkRow> TopicLinks(SquirrelDbContext db, KnowledgeOwner owner, string topicId) =>
        db.Links.Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.ToType == KnowledgeModel.Topic && l.ToId == topicId && l.Kind == "item-topic");

    public async Task<IReadOnlyList<CaptureItem>> ListItemsAfterAsync(KnowledgeOwner owner, string topicId, string? afterItemId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var topicLinks = TopicLinks(db, owner, topicId);
        var afterLink = afterItemId is null ? 0 : await topicLinks.Where(l => l.FromId == afterItemId).Select(l => l.Id).FirstOrDefaultAsync(cancellationToken);
        return await topicLinks.Where(l => l.Id > afterLink).OrderBy(l => l.Id)
            .Join(db.Captures, l => l.FromId, c => c.Id, (l, c) => new { l.Id, Item = c })
            .OrderBy(x => x.Id).Select(x => x.Item).AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListTopicItemIdsAsync(KnowledgeOwner owner, string topicId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await TopicLinks(db, owner, topicId).Join(db.Captures, l => l.FromId, c => c.Id, (l, c) => new { l.Id, ItemId = c.Id })
            .OrderBy(x => x.Id).Select(x => x.ItemId).ToListAsync(cancellationToken);
    }

    public async Task<TopicItemPage> ListTopicItemsAsync(KnowledgeOwner owner, string topicId, string? continuationToken, int limit, CancellationToken cancellationToken)
    {
        var before = KeysetToken.DecodeTopicItems(continuationToken);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await PartAsync(db, TopicLinks(db, owner, topicId), before, limit, cancellationToken);
    }

    public async Task<TopicItemPage> ListEntityTopicItemsAsync(KnowledgeOwner owner, string topicId, string entityId, string? continuationToken, int limit, CancellationToken cancellationToken)
    {
        var before = KeysetToken.DecodeTopicItems(continuationToken);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var named = db.Links.Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.ToType == KnowledgeModel.Entity && l.ToId == entityId
            && l.FromType == KnowledgeModel.Item).Select(l => l.FromId);
        return await PartAsync(db, TopicLinks(db, owner, topicId).Where(l => named.Contains(l.FromId)), before, limit, cancellationToken);
    }

    private static async Task<TopicItemPage> PartAsync(SquirrelDbContext db, IQueryable<LinkRow> links, long before, int limit, CancellationToken cancellationToken)
    {
        var joined = links.Join(db.Captures, l => l.FromId, c => c.Id, (l, c) => new { l.Id, Item = c });
        var total = await joined.CountAsync(cancellationToken);
        var rows = await joined.Where(x => x.Id < before).OrderByDescending(x => x.Id).Take(limit + 1).AsNoTracking().ToListAsync(cancellationToken);
        var next = rows.Count > limit ? KeysetToken.EncodeTopicItems(rows[limit - 1].Id) : null;
        return new TopicItemPage([.. rows.Take(limit).Select(x => x.Item)], next, total);
    }

    public async Task<int> CountItemsWithoutTopicAsync(OwnerScope scope, CancellationToken cancellationToken)
    {
        var (owner, includeUnowned) = (scope.Owner, scope.IncludeUnowned);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.Captures.CountAsync(c => c.Summary != null
            && ((c.OwnerProvider == owner.Provider && c.OwnerUserId == owner.UserId) || (includeUnowned && c.OwnerProvider == null))
            && !db.Links.Any(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == "item-topic" && l.FromId == c.Id), cancellationToken);
    }

    public async Task<IReadOnlyList<KnowledgeTopicSummary>> ListTopicsAsync(KnowledgeOwner owner, string? state, CancellationToken cancellationToken)
    {
        if (state is not null)
        {
            KnowledgeModel.Require(KnowledgeModel.TopicStates, state, nameof(state));
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await Mine(db, owner).Where(t => state == null || t.State == state)
            .OrderBy(t => t.NameKey).ThenBy(t => t.Id)
            .Select(t => new
            {
                Topic = t,
                Count = db.Links.Count(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.ToType == KnowledgeModel.Topic && l.ToId == t.Id && l.Kind == "item-topic"),
            })
            .AsNoTracking().ToListAsync(cancellationToken);
        return rows.Select(r => new KnowledgeTopicSummary(ToTopic(r.Topic), r.Count)).ToList();
    }

    public async Task<IReadOnlyDictionary<string, string>> ListLastCapturedAtAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.Links.Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == "item-topic")
            .Join(db.Captures, l => l.FromId, c => c.Id, (l, c) => new { l.ToId, c.CapturedAt })
            .GroupBy(x => x.ToId)
            .Select(g => new { TopicId = g.Key, Last = g.Max(x => x.CapturedAt) })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.TopicId, r => r.Last!);
    }

    public async Task<IReadOnlyList<ItemTopic>> ListTopicsOfItemAsync(KnowledgeOwner owner, string itemId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await Mine(db, owner)
            .Where(t => db.Links.Any(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == "item-topic" && l.FromId == itemId && l.ToId == t.Id))
            .OrderBy(t => t.NameKey).ThenBy(t => t.Id)
            .Select(t => new ItemTopic(t.Id, t.Name))
            .ToListAsync(cancellationToken);
    }

    public async Task<KnowledgeTopic?> GetTopicAsync(KnowledgeOwner owner, string topicId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await Mine(db, owner).AsNoTracking().SingleOrDefaultAsync(t => t.Id == topicId, cancellationToken);
        return row is null ? null : ToTopic(row);
    }

    public async Task<KnowledgeEntity> UpsertEntityAsync(KnowledgeOwner owner, string type, string name, IReadOnlyCollection<string> aliases, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(KnowledgeModel.EntityTypes, type, nameof(type));
        name = KnowledgeModel.RequireName(name);
        var key = KnowledgeModel.Key(name);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        // Single owner, one worker: a concurrent insert of the same name loses to the unique index and throws; the caller's job retries.
        var found = await Entities(db, owner).Where(e => e.Type == type && (e.NameKey == key || db.EntityAliases.Any(a => a.EntityId == e.Id && a.AliasKey == key)))
            .OrderBy(e => e.MergedInto != null).FirstOrDefaultAsync(cancellationToken);
        var entity = found is null ? null : await ResolveAsync(db, found, cancellationToken);
        if (entity is null)
        {
            entity = new EntityRow { Id = NewId(), Provider = owner.Provider, UserId = owner.UserId, Type = type, Name = name, NameKey = key, CreatedAt = DateTimeOffset.UtcNow };
            db.Entities.Add(entity);
        }

        var known = (await db.EntityAliases.Where(a => a.EntityId == entity.Id).Select(a => a.AliasKey).ToListAsync(cancellationToken)).Append(entity.NameKey).ToHashSet();
        foreach (var alias in aliases.Select(a => a.Trim()).Where(a => a.Length > 0))
        {
            if (known.Add(KnowledgeModel.Key(alias)))
            {
                db.EntityAliases.Add(new EntityAliasRow { EntityId = entity.Id, Alias = alias, AliasKey = KnowledgeModel.Key(alias) });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return await ToEntityAsync(db, entity, cancellationToken);
    }

    public async Task<KnowledgeEntity?> GetEntityAsync(KnowledgeOwner owner, string entityId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await Entities(db, owner).SingleOrDefaultAsync(e => e.Id == entityId, cancellationToken);
        return row is null ? null : await ToEntityAsync(db, await ResolveAsync(db, row, cancellationToken), cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, KnowledgeEntity>> GetEntitiesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var targets = await ResolveManyAsync(db, owner, entityIds, cancellationToken);
        var aliases = new List<EntityAliasRow>();
        foreach (var chunk in targets.Values.Select(r => r.Id).Distinct().Chunk(IdsPerQuestion))
        {
            aliases.AddRange(await db.EntityAliases.AsNoTracking().Where(a => chunk.Contains(a.EntityId)).ToListAsync(cancellationToken));
        }

        var byEntity = aliases.ToLookup(a => a.EntityId, a => a.Alias);
        return targets.ToDictionary(t => t.Key, t => ToEntity(t.Value, byEntity[t.Value.Id]));
    }

    public async Task<bool> SetEntityCheckAsync(KnowledgeOwner owner, string entityId, string? url, string status, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require(EntityStatus.All, status, nameof(status));
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await Entities(db, owner).SingleOrDefaultAsync(e => e.Id == entityId, cancellationToken);
        if (row is null)
        {
            return false;
        }

        var target = await ResolveAsync(db, row, cancellationToken);
        (target.Url, target.Status, target.CheckedAt) = (url, status, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> MergeEntityAsync(KnowledgeOwner owner, string fromId, string intoId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var fromRow = await Entities(db, owner).SingleOrDefaultAsync(e => e.Id == fromId, cancellationToken);
        var intoRow = await Entities(db, owner).SingleOrDefaultAsync(e => e.Id == intoId, cancellationToken);
        if (fromRow is null || intoRow is null)
        {
            return false;
        }

        var from = await ResolveAsync(db, fromRow, cancellationToken);
        var into = await ResolveAsync(db, intoRow, cancellationToken);
        if (from.Id == into.Id || from.Type != into.Type)
        {
            return false;
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        // Names become aliases of the target (the ones it lacks), the aliases of the source move over.
        var taken = await db.EntityAliases.Where(a => a.EntityId == into.Id).Select(a => a.AliasKey).ToListAsync(cancellationToken);
        var moving = await db.EntityAliases.Where(a => a.EntityId == from.Id).ToListAsync(cancellationToken);
        var add = moving.Select(a => (Alias: a.Alias, AliasKey: a.AliasKey)).Append((Alias: from.Name, AliasKey: from.NameKey)).Where(a => a.AliasKey != into.NameKey && !taken.Contains(a.AliasKey)).DistinctBy(a => a.AliasKey).ToList();
        db.EntityAliases.RemoveRange(moving);
        await db.SaveChangesAsync(cancellationToken);
        db.EntityAliases.AddRange(add.Select(a => new EntityAliasRow { EntityId = into.Id, Alias = a.Alias, AliasKey = a.AliasKey }));
        await db.SaveChangesAsync(cancellationToken);

        // Links move to the target. A link that would equal an existing one is deleted instead.
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM links l WHERE l.provider = {owner.Provider} AND l.user_id = {owner.UserId}
              AND ((l.from_type = 'entity' AND l.from_id = {from.Id}) OR (l.to_type = 'entity' AND l.to_id = {from.Id}))
              AND EXISTS (SELECT 1 FROM links o WHERE o.provider = l.provider AND o.user_id = l.user_id AND o.kind = l.kind AND o.id <> l.id
                AND o.from_id = CASE WHEN l.from_type = 'entity' AND l.from_id = {from.Id} THEN {into.Id} ELSE l.from_id END
                AND o.to_id = CASE WHEN l.to_type = 'entity' AND l.to_id = {from.Id} THEN {into.Id} ELSE l.to_id END)
            """, cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE links SET from_id = CASE WHEN from_type = 'entity' AND from_id = {from.Id} THEN {into.Id} ELSE from_id END,
                             to_id = CASE WHEN to_type = 'entity' AND to_id = {from.Id} THEN {into.Id} ELSE to_id END
            WHERE provider = {owner.Provider} AND user_id = {owner.UserId}
              AND ((from_type = 'entity' AND from_id = {from.Id}) OR (to_type = 'entity' AND to_id = {from.Id}))
            """, cancellationToken);
        await db.Database.ExecuteSqlAsync($"UPDATE claims SET subject_entity_id = {into.Id} WHERE subject_entity_id = {from.Id}", cancellationToken);
        await db.Database.ExecuteSqlAsync($"UPDATE entities SET merged_into = {into.Id} WHERE id = {from.Id}", cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<KnowledgeEntity>> FindEntityCandidatesAsync(KnowledgeOwner owner, string text, int limit, CancellationToken cancellationToken)
    {
        var prefix = KnowledgeModel.Key(text);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await Entities(db, owner).Where(e => e.MergedInto == null && (e.NameKey.StartsWith(prefix) || db.EntityAliases.Any(a => a.EntityId == e.Id && a.AliasKey.StartsWith(prefix))))
            .OrderBy(e => e.NameKey).ThenBy(e => e.Id).Take(limit).ToListAsync(cancellationToken);
        var result = new List<KnowledgeEntity>();
        foreach (var row in rows)
        {
            result.Add(await ToEntityAsync(db, row, cancellationToken));
        }

        return result;
    }

    public async Task<bool> AddLinkAsync(KnowledgeOwner owner, KnowledgeLink link, CancellationToken cancellationToken)
    {
        if (!KnowledgeModel.LinkKinds.TryGetValue(link.Kind, out var types))
        {
            throw new ArgumentException($"Link kind '{link.Kind}' is not one of: {string.Join(", ", KnowledgeModel.LinkKinds.Keys)}.", nameof(link));
        }

        KnowledgeModel.Require(KnowledgeModel.Origins, link.Origin, "origin");
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        if (link.Kind == KnowledgeModel.Mentions)
        {
            // Two different items that exist and have no other owner.
            if (link.FromId == link.ToId || await db.Captures.CountAsync(c => (c.Id == link.FromId || c.Id == link.ToId)
                    && (c.OwnerProvider == null || (c.OwnerProvider == owner.Provider && c.OwnerUserId == owner.UserId)), cancellationToken) != 2)
            {
                return false;
            }

            link = link with { SourceItemId = link.FromId };
        }

        var from = await NodeIdAsync(db, owner, types.From, link.FromId, cancellationToken);
        var to = await NodeIdAsync(db, owner, types.To, link.ToId, cancellationToken);
        if (from is null || to is null || link.SourceItemId is not null && !await db.Captures.AnyAsync(c => c.Id == link.SourceItemId, cancellationToken))
        {
            return false;
        }

        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO links (provider, user_id, kind, from_type, from_id, to_type, to_id, origin, source_item_id, confidence, created_at)
            VALUES ({owner.Provider}, {owner.UserId}, {link.Kind}, {types.From}, {from}, {types.To}, {to}, {link.Origin}, {link.SourceItemId}, {link.Confidence}, now())
            ON CONFLICT (provider, user_id, kind, from_id, to_id) DO NOTHING
            """, cancellationToken) == 1;
    }

    public async Task RemoveLinksAsync(KnowledgeOwner owner, string kind, string fromId, string keepToId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Links
            .Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == kind && l.FromId == fromId && l.ToId != keepToId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ItemEdge>> ListItemEdgesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        var ids = itemIds.ToArray();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.Links
            .Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == KnowledgeModel.Mentions && (ids.Contains(l.FromId) || ids.Contains(l.ToId))
                && db.Captures.Any(c => c.Id == l.FromId) && db.Captures.Any(c => c.Id == l.ToId))
            .OrderBy(l => l.CreatedAt).ThenBy(l => l.Id)
            .Select(l => new ItemEdge(l.FromId, l.ToId, l.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> ListCreatorNamesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        var ids = itemIds.ToArray();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var found = await db.Links
            .Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == KnowledgeModel.CreatedBy && ids.Contains(l.FromId))
            .Join(Entities(db, owner), l => l.ToId, e => e.Id, (l, e) => new { l.FromId, e.Name, l.CreatedAt, l.Id })
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        return found.GroupBy(x => x.FromId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Name, StringComparer.Ordinal);
    }

    public async Task<ItemCreator?> GetCreatorAsync(OwnerScope scope, string itemId, CancellationToken cancellationToken)
    {
        var (owner, includeUnowned) = (scope.Owner, scope.IncludeUnowned);
        var knowledgeOwner = new KnowledgeOwner(owner.Provider, owner.UserId);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var made = db.Links.Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == KnowledgeModel.CreatedBy);
        var creator = await made.Where(l => l.FromId == itemId)
            .Join(Entities(db, knowledgeOwner), l => l.ToId, e => e.Id, (l, e) => new { l.Id, l.ToId, e.Name })
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (creator is null)
        {
            return null;
        }

        var others = await db.Captures.AsNoTracking()
            .Where(c => c.Id != itemId
                && ((c.OwnerProvider == owner.Provider && c.OwnerUserId == owner.UserId) || (includeUnowned && c.OwnerProvider == null))
                && made.Any(l => l.ToId == creator.ToId && l.FromId == c.Id))
            .OrderByDescending(c => c.CapturedAt).ThenBy(c => EF.Functions.Collate(c.Id, "C"))
            .Take(ItemCreator.MaxItems)
            .Select(c => new { c.Id, c.DisplayTitle, c.Title, c.Url, c.SourceType, c.CapturedAt })
            .ToListAsync(cancellationToken);
        return new ItemCreator(creator.Name, others.Select(c => new CreatorItem(c.Id, c.DisplayTitle ?? c.Title, c.Url, c.SourceType, creator.Name, c.CapturedAt)).ToList());
    }

    public async Task<IReadOnlyList<KnowledgeNeighbour>> NeighboursAsync(KnowledgeOwner owner, string nodeType, string nodeId, int depth, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require([KnowledgeModel.Item, KnowledgeModel.Topic, KnowledgeModel.Entity], nodeType, nameof(nodeType));
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, KnowledgeModel.MaxDepth);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        if (nodeType == KnowledgeModel.Entity)
        {
            nodeId = await NodeIdAsync(db, owner, nodeType, nodeId, cancellationToken) ?? nodeId;
        }

        var seen = new HashSet<(string, string)> { (nodeType, nodeId) };
        var frontier = new List<(string Type, string Id)> { (nodeType, nodeId) };
        var result = new List<KnowledgeNeighbour>();
        for (var d = 1; d <= depth && frontier.Count > 0; d++)
        {
            var rows = await LinksAtAsync(db, owner, frontier.Select(f => f.Type).ToArray(), frontier.Select(f => f.Id).ToArray(), cancellationToken);
            var next = new List<(string, string)>();
            foreach (var l in rows)
            {
                var a = (l.FromType, l.FromId);
                var b = (l.ToType, l.ToId);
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

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<KnowledgeNeighbour>>> NeighboursOfAsync(KnowledgeOwner owner, string nodeType,
        IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken)
    {
        KnowledgeModel.Require([KnowledgeModel.Item, KnowledgeModel.Topic, KnowledgeModel.Entity], nodeType, nameof(nodeType));
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var merged = nodeType == KnowledgeModel.Entity ? await ResolveManyAsync(db, owner, nodeIds, cancellationToken) : [];
        var nodes = nodeIds.Distinct().ToDictionary(id => id, id => merged.TryGetValue(id, out var row) ? row.Id : id);
        var near = nodes.Values.Distinct().ToDictionary(id => id, _ => new HashSet<(string Type, string Id)>());
        foreach (var chunk in near.Keys.Chunk(IdsPerQuestion))
        {
            foreach (var l in await LinksAtAsync(db, owner, Enumerable.Repeat(nodeType, chunk.Length).ToArray(), chunk, cancellationToken))
            {
                var a = (l.FromType, l.FromId);
                var b = (l.ToType, l.ToId);
                foreach (var (from, to) in new[] { (a, b), (b, a) })
                {
                    if (from.Item1 == nodeType && from != to && near.TryGetValue(from.Item2, out var found))
                    {
                        found.Add(to);
                    }
                }
            }
        }

        return nodes.ToDictionary(n => n.Key, n => (IReadOnlyList<KnowledgeNeighbour>)near[n.Value]
            .OrderBy(f => f.Type, StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal)
            .Select(f => new KnowledgeNeighbour(f.Type, f.Id, 1)).ToList());
    }

    /// <summary>
    /// The owner's links with one of the nodes at either end, each once. One part for each end, so that each uses its index; LATERAL with
    /// OFFSET 0 keeps the planner from reading the whole table for a long list.
    /// </summary>
    private static Task<List<LinkRow>> LinksAtAsync(SquirrelDbContext db, KnowledgeOwner owner, string[] types, string[] ids, CancellationToken cancellationToken) =>
        db.Links.FromSql($"""
            SELECT l.* FROM unnest({types}, {ids}) AS f(t, i)
            CROSS JOIN LATERAL (SELECT * FROM links WHERE provider = {owner.Provider} AND user_id = {owner.UserId} AND from_type = f.t AND from_id = f.i OFFSET 0) AS l
            UNION
            SELECT l.* FROM unnest({types}, {ids}) AS f(t, i)
            CROSS JOIN LATERAL (SELECT * FROM links WHERE provider = {owner.Provider} AND user_id = {owner.UserId} AND to_type = f.t AND to_id = f.i OFFSET 0) AS l
            """).AsNoTracking().ToListAsync(cancellationToken);

    /// <summary>For each id of an entity of the owner, its row or the row of its merge target. One question for each step of the chains.</summary>
    private static async Task<Dictionary<string, EntityRow>> ResolveManyAsync(SquirrelDbContext db, KnowledgeOwner owner, IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken)
    {
        var rows = new Dictionary<string, EntityRow>();
        var wanted = ids.Distinct().ToArray();
        var from = Entities(db, owner);
        for (var ask = wanted; ask.Length > 0; from = db.Entities)
        {
            var level = new List<EntityRow>();
            foreach (var chunk in ask.Chunk(IdsPerQuestion))
            {
                level.AddRange(await from.AsNoTracking().Where(e => chunk.Contains(e.Id)).ToListAsync(cancellationToken));
            }

            foreach (var row in level)
            {
                rows[row.Id] = row;
            }

            ask = level.Select(r => r.MergedInto).OfType<string>().Where(id => !rows.ContainsKey(id)).Distinct().ToArray();
        }

        return wanted.Where(rows.ContainsKey).ToDictionary(id => id, id =>
        {
            var row = rows[id];
            while (row.MergedInto is { } next)
            {
                row = rows[next];
            }

            return row;
        });
    }

    public async Task<KnowledgeGraph> ReadGraphAsync(KnowledgeOwner owner, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var current = Entities(db, owner).AsNoTracking().Where(e => e.MergedInto == null);
        var rows = await current.ToListAsync(cancellationToken);
        var aliases = (await db.EntityAliases.AsNoTracking().Where(a => current.Any(e => e.Id == a.EntityId)).ToListAsync(cancellationToken))
            .ToLookup(a => a.EntityId, a => a.Alias);
        var entities = new List<VaultEntity>();
        foreach (var e in rows)
        {
            entities.Add(new VaultEntity(new KnowledgeEntity(e.Id, e.Type, e.Name, [.. aliases[e.Id].Order(StringComparer.Ordinal)], e.Url, e.Status,
                e.CheckedAt is { } at ? CaptureValidator.FormatTimestamp(at) : null), e.CreatedAt));
        }

        var links = await db.Links.AsNoTracking().Where(l => l.Provider == owner.Provider && l.UserId == owner.UserId).ToListAsync(cancellationToken);
        return new KnowledgeGraph(entities,
            [.. links.Select(l => new KnowledgeLink(l.Kind, l.FromId, l.ToId, l.Origin, l.SourceItemId, l.Confidence))]);
    }

    public async Task<KnowledgeClaim?> AddClaimAsync(KnowledgeOwner owner, string itemId, string text, string? quote, string? subjectEntityId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("A claim needs text.", nameof(text));
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        string? subject = null;
        if (subjectEntityId is not null)
        {
            subject = await NodeIdAsync(db, owner, KnowledgeModel.Entity, subjectEntityId, cancellationToken);
            if (subject is null)
            {
                return null;
            }
        }

        var row = new ClaimRow { Id = NewId(), Provider = owner.Provider, UserId = owner.UserId, ItemId = itemId, Text = text, Quote = quote, SubjectEntityId = subject, CreatedAt = DateTimeOffset.UtcNow };
        db.Claims.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            return null;
        }

        return new KnowledgeClaim(row.Id, itemId, text, quote, subject);
    }

    public async Task<IReadOnlyList<KnowledgeClaim>> ListClaimsAsync(KnowledgeOwner owner, string itemId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.Claims.Where(c => c.Provider == owner.Provider && c.UserId == owner.UserId && c.ItemId == itemId)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).AsNoTracking()
            .Select(c => new KnowledgeClaim(c.Id, c.ItemId, c.Text, c.Quote, c.SubjectEntityId)).ToListAsync(cancellationToken);
    }

    private static IQueryable<EntityRow> Entities(SquirrelDbContext db, KnowledgeOwner o) => db.Entities.Where(e => e.Provider == o.Provider && e.UserId == o.UserId);

    private static async Task<EntityRow> ResolveAsync(SquirrelDbContext db, EntityRow row, CancellationToken cancellationToken)
    {
        while (row.MergedInto is { } next)
        {
            row = await db.Entities.SingleAsync(e => e.Id == next, cancellationToken);
        }

        return row;
    }

    private static async Task<KnowledgeEntity> ToEntityAsync(SquirrelDbContext db, EntityRow row, CancellationToken cancellationToken)
    {
        var aliases = await db.EntityAliases.Where(a => a.EntityId == row.Id).Select(a => a.Alias).ToListAsync(cancellationToken);
        return ToEntity(row, aliases);
    }

    private static KnowledgeEntity ToEntity(EntityRow row, IEnumerable<string> aliases) =>
        new(row.Id, row.Type, row.Name, aliases.Order(StringComparer.Ordinal).ToList(), row.Url, row.Status, row.CheckedAt is { } at ? Format(at) : null);

    /// <summary>The id to store for a node: an entity resolves to its merge target. Null when a topic, entity or item is not there (or not the owner's).</summary>
    private static async Task<string?> NodeIdAsync(SquirrelDbContext db, KnowledgeOwner owner, string type, string id, CancellationToken cancellationToken)
    {
        switch (type)
        {
            case KnowledgeModel.Topic:
                return await Mine(db, owner).AnyAsync(t => t.Id == id, cancellationToken) ? id : null;
            case KnowledgeModel.Entity:
                var row = await Entities(db, owner).SingleOrDefaultAsync(e => e.Id == id, cancellationToken);
                return row is null ? null : (await ResolveAsync(db, row, cancellationToken)).Id;
            default:
                return await db.Captures.AnyAsync(c => c.Id == id, cancellationToken) ? id : null;
        }
    }
}
