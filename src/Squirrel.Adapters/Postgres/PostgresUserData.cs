using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>UserDataStore adapter (D116): one transaction over every table with rows of a user.</summary>
public sealed class PostgresUserDataStore(
    IDbContextFactory<SquirrelDbContext> factory, TimeProvider time, Func<CancellationToken, Task<SettingsCipher?>> cipher) : IUserDataStore
{
    private readonly VaultTokens tokens = new(cipher);

    public async Task<MergeCounts> CountAsync(ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var items = db.Captures.Where(c => c.OwnerProvider == from.Provider && c.OwnerUserId == from.UserId);
        var theirs = db.Captures.Where(c => c.OwnerProvider == into.Provider && c.OwnerUserId == into.UserId);
        return new MergeCounts(
            await items.CountAsync(ct),
            await db.Learnings.CountAsync(l => l.OwnerProvider == from.Provider && l.OwnerUserId == from.UserId, ct),
            await items.CountAsync(c => theirs.Any(o => o.Url == c.Url), ct));
    }

    public async Task<bool> MergeAsync(ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        MergeRules.RequireTwoUsers(from, into);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // The users first, then the locks in the order of DeleteAllAsync: the items (which waits for the holds on them), then the learnings by id.
        await PostgresUserLogins.LockUsersAsync(db, ct);
        // Every change of a status takes the same lock, so both stay as they are until the commit.
        if (!await db.Users.AnyAsync(u => u.Provider == into.Provider && u.UserId == into.UserId && u.Status == UserStatus.Active, ct)
            || !await db.Users.AnyAsync(u => u.Provider == from.Provider && u.UserId == from.UserId
                && (u.Status == UserStatus.Active || u.Status == UserStatus.Requested), ct))
        {
            return false;
        }

        await db.Database.ExecuteSqlAsync($"SELECT id FROM captures WHERE (owner_provider = {from.Provider} AND owner_user_id = {from.UserId}) OR (owner_provider = {into.Provider} AND owner_user_id = {into.UserId}) FOR UPDATE", ct);
        await db.Database.ExecuteSqlAsync($"""SELECT id FROM learnings WHERE (owner_provider = {from.Provider} AND owner_user_id = {from.UserId}) OR (owner_provider = {into.Provider} AND owner_user_id = {into.UserId}) ORDER BY id COLLATE "C" FOR UPDATE""", ct);

        // Before the topics: a digest job locks its run before it writes a topic.
        await EndDigestRunsAsync(db, from, into, ct);
        var topics = await MergeTopicRowsAsync(db, from, into, ct);
        var entities = await MergeEntityRowsAsync(db, from, into, ct);
        await MergeResearchRowsAsync(db, from, into, topics, ct);
        await MergeLinkRowsAsync(db, from, into, topics, entities.Targets, ct);
        await DeleteEntityRowsAsync(db, entities, ct);
        var gone = topics.Keys.ToList();
        await db.Topics.Where(t => gone.Contains(t.Id)).ExecuteDeleteAsync(ct);
        await MoveRowsAsync(db, from, into, ct);
        await MergeVaultRowsAsync(db, from, into, topics, entities.Targets, ct);
        await MergeUserRowsAsync(db, from, into, ct);

        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task EndDigestRunsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        var open = db.DigestRuns.Where(r => ((r.Provider == from.Provider && r.UserId == from.UserId) || (r.Provider == into.Provider && r.UserId == into.UserId))
            && (r.Status == DigestRunStatus.Requested || r.Status == DigestRunStatus.Running));
        var ids = await open.Select(r => r.Id).ToListAsync(ct);
        var now = time.GetUtcNow().ToUniversalTime();
        await open.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DigestRunStatus.Failed).SetProperty(r => r.FinishedAt, now), ct);
        await db.QueueJobs.Where(j => j.Kind == JobKinds.TopicDigest && ids.Contains(j.ItemId)).ExecuteDeleteAsync(ct);
        await db.DigestRuns.Where(r => r.Provider == from.Provider && r.UserId == from.UserId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Provider, into.Provider).SetProperty(r => r.UserId, into.UserId), ct);
    }

    /// <summary>Folds the topics with the same name into those of <paramref name="into"/>. Returns which goes into which; the caller deletes them.</summary>
    private async Task<Dictionary<string, string>> MergeTopicRowsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        var theirs = await db.Topics.Where(t => t.Provider == from.Provider && t.UserId == from.UserId).OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToListAsync(ct);
        var mine = await db.Topics.Where(t => t.Provider == into.Provider && t.UserId == into.UserId).ToListAsync(ct);
        var map = MergeRules.Topics(
            theirs.Select(t => new MergeTopicNode(t.Id, t.Name, t.CreatedAt)).ToList(),
            mine.Select(t => new MergeTopicNode(t.Id, t.Name, t.CreatedAt)).ToList());
        foreach (var row in theirs.Where(t => map.ContainsKey(t.Id)))
        {
            var target = mine.Single(t => t.Id == map[row.Id]);
            var joined = MergeRules.Join(AsTopic(target), AsTopic(row));
            (target.State, target.Description, target.Digest, target.Tag) = (joined.State, joined.Description, joined.Digest, joined.Tag);
            (target.DigestLastItemId, target.BuiltFromItemCount, target.UpdatedAt) = (null, null, time.GetUtcNow().ToUniversalTime());
        }

        await db.SaveChangesAsync(ct);
        return map;

        static KnowledgeTopic AsTopic(TopicRow t) => new(t.Id, t.Name, t.Kind, t.State, t.Description, t.Digest, t.Tag, "", "");
    }

    /// <summary>Moves the names and claims of the entities that become one. Returns which goes into which, and the rows to delete.</summary>
    private static async Task<(Dictionary<string, string> Targets, HashSet<string> Removed)> MergeEntityRowsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        var theirs = await db.Entities.Where(e => e.Provider == from.Provider && e.UserId == from.UserId).ToListAsync(ct);
        var mine = await db.Entities.Where(e => e.Provider == into.Provider && e.UserId == into.UserId).ToListAsync(ct);
        var (targets, removed) = MergeRules.Entities(
            theirs.Select(e => new MergeEntityNode(e.Id, e.Type, e.NameKey, e.MergedInto)).ToList(),
            mine.Select(e => new MergeEntityNode(e.Id, e.Type, e.NameKey, e.MergedInto)).ToList());

        var moving = theirs.Where(e => targets.ContainsKey(e.Id)).OrderByDescending(e => e.MergedInto == null).ToList();
        var ids = targets.Keys.Concat(targets.Values).Distinct().ToList();
        var aliases = await db.EntityAliases.Where(a => ids.Contains(a.EntityId)).ToListAsync(ct);
        var taken = mine.Select(e => (e.Id, Key: e.NameKey)).Concat(aliases.Where(a => !targets.ContainsKey(a.EntityId)).Select(a => (Id: a.EntityId, Key: a.AliasKey))).ToHashSet();
        foreach (var row in moving)
        {
            var target = mine.Single(e => e.Id == targets[row.Id]);
            var own = aliases.Where(a => a.EntityId == row.Id).ToList();
            foreach (var (alias, key) in own.Select(a => (a.Alias, a.AliasKey)).Prepend((row.Name, row.NameKey)))
            {
                if (taken.Add((target.Id, key)))
                {
                    db.EntityAliases.Add(new EntityAliasRow { EntityId = target.Id, Alias = alias, AliasKey = key });
                }
            }

            db.EntityAliases.RemoveRange(own);
            if (target.Status is null)
            {
                (target.Url, target.Status, target.CheckedAt) = (row.Url, row.Status, row.CheckedAt);
            }

            row.MergedInto = removed.Contains(row.Id) ? null : target.Id;
        }

        await db.SaveChangesAsync(ct);
        foreach (var (id, target) in targets)
        {
            await db.Claims.Where(c => c.SubjectEntityId == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.SubjectEntityId, target), ct);
        }

        return (targets, removed);
    }

    private static async Task DeleteEntityRowsAsync(SquirrelDbContext db, (Dictionary<string, string> Targets, HashSet<string> Removed) entities, CancellationToken ct)
    {
        var removed = entities.Removed.ToList();
        await db.Entities.Where(e => removed.Contains(e.Id)).ExecuteDeleteAsync(ct);
    }

    /// <summary>Stops all but the newest research of a topic that two have now, and moves the research to the topics and the user that stay.</summary>
    private async Task MergeResearchRowsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into, Dictionary<string, string> topics, CancellationToken ct)
    {
        // Locked, so a job that writes one of them finishes first.
        await db.Database.ExecuteSqlAsync($"SELECT id FROM researches WHERE (owner_provider = {from.Provider} AND owner_user_id = {from.UserId}) OR (owner_provider = {into.Provider} AND owner_user_id = {into.UserId}) ORDER BY id FOR UPDATE", ct);
        var rows = await db.Researches.Where(r => (r.OwnerProvider == from.Provider && r.OwnerUserId == from.UserId) || (r.OwnerProvider == into.Provider && r.OwnerUserId == into.UserId)).ToListAsync(ct);
        var running = rows.Where(r => !r.Stopped).Select(r => new MergeResearch(r.Id, topics.GetValueOrDefault(r.TopicId) ?? r.TopicId, CaptureValidator.FormatTimestamp(r.CreatedAt)));
        var stop = MergeRules.Stopped(running).ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows.Where(r => stop.Contains(r.Id)))
        {
            (row.Stopped, row.Run, row.RunQueued, row.RunAgain, row.Error, row.NextLookAt) = (true, row.Run + 1, false, false, null, null);
            if (row.Status is ResearchStatus.Pending or ResearchStatus.Running or ResearchStatus.WaitingQuota)
            {
                row.Status = ResearchStatus.Ready;
            }
        }

        // The stops first: a topic has at most one research that is not stopped.
        await db.SaveChangesAsync(ct);
        var ended = stop.ToList();
        await db.ResearchQuestions.Where(q => ended.Contains(q.ResearchId) && q.State == QuestionState.Looking)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.State, QuestionState.Open), ct);
        foreach (var row in rows)
        {
            row.TopicId = topics.GetValueOrDefault(row.TopicId) ?? row.TopicId;
            (row.OwnerProvider, row.OwnerUserId) = (into.Provider, into.UserId);
        }

        await db.SaveChangesAsync(ct);
    }

    private static async Task MergeLinkRowsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into,
        Dictionary<string, string> topics, Dictionary<string, string> entities, CancellationToken ct)
    {
        var rows = await db.Links.Where(l => (l.Provider == from.Provider && l.UserId == from.UserId) || (l.Provider == into.Provider && l.UserId == into.UserId))
            .OrderBy(l => l.Id).ToListAsync(ct);
        var moved = rows.ToDictionary(l => l.Id, l => (Other: l.Provider == from.Provider && l.UserId == from.UserId,
            Ends: MergeRules.Ends(l.Kind, l.FromId, l.ToId, topics, entities)));
        var dropped = MergeRules.Dropped(rows.Select(l => new MergeLink<long>(l.Id, moved[l.Id].Other, l.Kind, moved[l.Id].Ends.From, moved[l.Id].Ends.To, l.Origin)));
        db.Links.RemoveRange(rows.Where(l => dropped.Contains(l.Id)));
        await db.SaveChangesAsync(ct);
        foreach (var row in rows.Where(l => !dropped.Contains(l.Id)))
        {
            (row.FromId, row.ToId) = moved[row.Id].Ends;
            (row.Provider, row.UserId) = (into.Provider, into.UserId);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>Every row that only changes its owner.</summary>
    private static async Task MoveRowsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        var (provider, userId) = from;
        var (toProvider, toUserId) = into;
        await db.Captures.Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.OwnerProvider, toProvider).SetProperty(c => c.OwnerUserId, toUserId), ct);

        // An item with no owner can be in both queues: one entry stays, unread when one of the two is.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE reading_queue q SET done_at = NULL FROM reading_queue o
            WHERE q.owner_provider = {toProvider} AND q.owner_user_id = {toUserId} AND o.owner_provider = {provider} AND o.owner_user_id = {userId}
              AND o.item_id = q.item_id AND o.done_at IS NULL
            """, ct);
        await db.ReadingQueue.Where(q => q.OwnerProvider == provider && q.OwnerUserId == userId
                && db.ReadingQueue.Any(o => o.OwnerProvider == toProvider && o.OwnerUserId == toUserId && o.ItemId == q.ItemId))
            .ExecuteDeleteAsync(ct);
        await db.ReadingQueue.Where(q => q.OwnerProvider == provider && q.OwnerUserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.OwnerProvider, toProvider).SetProperty(q => q.OwnerUserId, toUserId), ct);

        await db.Asks.Where(a => a.OwnerProvider == provider && a.OwnerUserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.OwnerProvider, toProvider).SetProperty(a => a.OwnerUserId, toUserId), ct);
        await db.ResearchLooks.Where(l => l.OwnerProvider == provider && l.OwnerUserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OwnerProvider, toProvider).SetProperty(l => l.OwnerUserId, toUserId), ct);
        await db.Learnings.Where(l => l.OwnerProvider == provider && l.OwnerUserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OwnerProvider, toProvider).SetProperty(l => l.OwnerUserId, toUserId), ct);
        await db.LearningPairs.Where(l => l.OwnerProvider == provider && l.OwnerUserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OwnerProvider, toProvider).SetProperty(l => l.OwnerUserId, toUserId), ct);
        await db.Topics.Where(t => t.Provider == provider && t.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Provider, toProvider).SetProperty(t => t.UserId, toUserId), ct);
        await db.Entities.Where(e => e.Provider == provider && e.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Provider, toProvider).SetProperty(e => e.UserId, toUserId), ct);
        await db.Claims.Where(c => c.Provider == provider && c.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Provider, toProvider).SetProperty(c => c.UserId, toUserId), ct);
        await db.AccessTokens.Where(t => t.Provider == provider && t.UserId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Provider, toProvider).SetProperty(t => t.UserId, toUserId), ct);
    }

    private async Task MergeVaultRowsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into,
        Dictionary<string, string> topics, Dictionary<string, string> entities, CancellationToken ct)
    {
        var (provider, userId) = from;
        var (toProvider, toUserId) = into;

        // The connections before the notes, as in DeleteAllAsync: their row locks wait for a change of the notes.
        var connections = await db.OneDriveConnections.FromSql($"""
            SELECT * FROM onedrive_connections
            WHERE (owner_provider = {provider} AND owner_user_id = {userId}) OR (owner_provider = {toProvider} AND owner_user_id = {toUserId})
            FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        var rows = await db.VaultNotes.AsNoTracking()
            .Where(n => (n.OwnerProvider == provider && n.OwnerUserId == userId) || (n.OwnerProvider == toProvider && n.OwnerUserId == toUserId))
            .ToListAsync(ct);
        var lists = rows.ToLookup(n => (Moving: n.OwnerProvider == provider && n.OwnerUserId == userId, n.AccountId), PostgresVaultStore.Note);
        var moved = lists.Where(l => l.Key.Moving)
            .SelectMany(l => MergeRules.Notes(from, l.ToList(), lists[(false, l.Key.AccountId)].ToList(), topics, entities)
                .Select(note => PostgresVaultStore.Row(into, l.Key.AccountId, note)))
            .ToList();
        await db.VaultNotes.Where(n => n.OwnerProvider == provider && n.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        db.VaultNotes.AddRange(moved);
        await db.SaveChangesAsync(ct);

        var coming = connections.SingleOrDefault(c => c.OwnerProvider == provider && c.OwnerUserId == userId);
        var kept = db.OneDriveConnections.Where(c => c.OwnerProvider == toProvider && c.OwnerUserId == toUserId);
        await db.OneDriveConnections.Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        if (await kept.AnyAsync(ct))
        {
            if (moved.Count > 0)
            {
                var now = time.GetUtcNow().ToUniversalTime();
                await kept.ExecuteUpdateAsync(s => s.SetProperty(c => c.SavedAt, now), ct);
            }
        }
        else if (coming is not null)
        {
            (coming.OwnerProvider, coming.OwnerUserId) = (toProvider, toUserId);
            coming.Token = await tokens.MoveAsync(from, into, coming.Token, ct);
            db.OneDriveConnections.Add(coming);
            await db.SaveChangesAsync(ct);
        }

        var vaultJobId = JobKinds.VaultSyncItemId(from);
        await db.QueueJobs.Where(j => j.Kind == JobKinds.VaultSync && j.ItemId == vaultJobId).ExecuteDeleteAsync(ct);
    }

    private async Task MergeUserRowsAsync(SquirrelDbContext db, ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        // The logins while both user rows are there: a login of a user that is gone counts as deleted.
        var now = time.GetUtcNow().ToUniversalTime();
        await PostgresUserLogins.ApplyAsync(db, rules => rules.Merge(from, into, now), ct);
        var old = db.Users.Where(u => u.Provider == from.Provider && u.UserId == from.UserId);
        if (await old.AnyAsync(u => u.Role == UserRole.Admin, ct))
        {
            await db.Users.Where(u => u.Provider == into.Provider && u.UserId == into.UserId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.Admin), ct);
        }

        await old.ExecuteDeleteAsync(ct);
    }

    public async Task DeleteAllAsync(ItemOwner owner, CancellationToken ct)
    {
        var (provider, userId) = owner;
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var captures = db.Captures.Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId);
        var asks = db.Asks.Where(a => a.OwnerProvider == provider && a.OwnerUserId == userId);
        var runs = db.DigestRuns.Where(r => r.Provider == provider && r.UserId == userId);
        var researches = db.Researches.Where(r => r.OwnerProvider == provider && r.OwnerUserId == userId);
        var messages = db.ResearchMessages.Where(m => researches.Any(r => r.Id == m.ResearchId));
        var questions = db.ResearchQuestions.Where(q => researches.Any(r => r.Id == q.ResearchId));

        // Lock the captures before anything else: this waits for the holds of PostgresKnowledgeStore.HoldItemAsync, so the
        // statements below see what was written under them. A later hold waits for the commit and finds no item.
        await db.Database.ExecuteSqlAsync($"SELECT id FROM captures WHERE owner_provider = {provider} AND owner_user_id = {userId} FOR UPDATE", ct);

        await db.Database.ExecuteSqlAsync($"""SELECT id FROM learnings WHERE owner_provider = {provider} AND owner_user_id = {userId} ORDER BY id COLLATE "C" FOR UPDATE""", ct);

        var vaultJobId = JobKinds.VaultSyncItemId(owner);

        // The jobs first: they name their item, ask, research, message or digest run, and the queue has no owner column.
        await db.QueueJobs.Where(j =>
                (j.Kind == null && captures.Any(c => c.Id == j.ItemId))
                || (j.Kind == JobKinds.Ask && asks.Any(a => a.Id == j.ItemId))
                || (j.Kind == JobKinds.TopicDigest && runs.Any(r => r.Id == j.ItemId))
                || (j.Kind == JobKinds.ResearchRun && researches.Any(r => r.Id == j.ItemId))
                || (j.Kind == JobKinds.ResearchChat && messages.Any(m => m.Id == j.ItemId))
                || (j.Kind == JobKinds.ResearchLook && (researches.Any(r => r.Id == j.ItemId) || questions.Any(q => q.Id == j.ItemId)))
                || (j.Kind == JobKinds.VaultSync && j.ItemId == vaultJobId))
            .ExecuteDeleteAsync(ct);

        await db.Learnings.Where(l => l.OwnerProvider == provider && l.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        // Claims before entities: a claim refers to its subject. Aliases go with their entity.
        await db.Links.Where(l => l.Provider == provider && l.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Claims.Where(c => c.Provider == provider && c.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Entities.Where(e => e.Provider == provider && e.UserId == userId).ExecuteDeleteAsync(ct);
        // Findings, questions, messages and suggestions go with their research (foreign keys).
        await researches.ExecuteDeleteAsync(ct);
        // After the research: this waits for a "Look" that holds a research row, so its row is seen.
        await db.ResearchLooks.Where(l => l.OwnerProvider == provider && l.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        await db.Topics.Where(t => t.Provider == provider && t.UserId == userId).ExecuteDeleteAsync(ct);
        await runs.ExecuteDeleteAsync(ct);
        await db.ReadingQueue.Where(q => q.OwnerProvider == provider && q.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        await asks.ExecuteDeleteAsync(ct);
        await db.AccessTokens.Where(t => t.Provider == provider && t.UserId == userId).ExecuteDeleteAsync(ct);
        // The connection before the notes: its row lock waits for a change of the notes (PostgresVaultStore.ChangeNotesAsync).
        await db.OneDriveConnections.Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        await db.VaultNotes.Where(n => n.OwnerProvider == provider && n.OwnerUserId == userId).ExecuteDeleteAsync(ct);
        // Contents and steps go with their capture (foreign keys).
        await captures.ExecuteDeleteAsync(ct);

        await transaction.CommitAsync(ct);
    }
}
