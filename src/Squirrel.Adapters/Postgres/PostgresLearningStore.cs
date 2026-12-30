using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

public sealed class PostgresLearningStore(IDbContextFactory<SquirrelDbContext> contexts, TimeProvider time, bool readOnly = false) : ILearningStore
{
    private const string NoSource = "";

    private const string Mine = "l.owner_provider = {0} AND l.owner_user_id = {1}";

    private const string Shape = """
        SELECT l.id AS id, l.text AS text, l.why AS why, l.how AS how, count(s.item_id)::int AS links,
               CASE WHEN count(s.item_id) = 0 THEN 0 ELSE greatest(1, count(*) FILTER (WHERE r.from_id IS NULL)) END::int AS sources,
               l.done_at IS NOT NULL AS done, l.created_at AS created_at
        FROM learnings l LEFT JOIN learning_sources s ON s.learning_id = l.id
        LEFT JOIN (
            SELECT DISTINCT o.learning_id, k.from_id FROM links k JOIN learning_sources o ON o.item_id = k.to_id
            WHERE k.provider = {0} AND k.user_id = {1} AND k.kind = 'mentions') r ON r.learning_id = s.learning_id AND r.from_id = s.item_id
        WHERE l.owner_provider = {0} AND l.owner_user_id = {1}
        """;

    private const string InTopic = """
         AND (NOT {3} OR EXISTS (SELECT 1 FROM learning_sources a JOIN links t ON t.from_id = a.item_id
            WHERE a.learning_id = l.id AND t.provider = {0} AND t.user_id = {1} AND t.kind = 'item-topic' AND t.to_id = {2}))
        """;

    private const string MostHeard = " GROUP BY l.id ORDER BY sources DESC, l.created_at DESC, l.id COLLATE \"C\" LIMIT {3}";

    public async Task<IReadOnlyList<Learning>> CandidatesAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<string> texts, int limit, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        var had = await ReadAsync(db, Shape + """
             AND EXISTS (SELECT 1 FROM learning_sources i WHERE i.learning_id = l.id AND i.item_id = {2})
            GROUP BY l.id
            ORDER BY (SELECT i.position FROM learning_sources i WHERE i.learning_id = l.id AND i.item_id = {2}), l.id COLLATE "C"
            LIMIT {3}
            """, ct, owner.Provider, owner.UserId, itemId, limit);
        var sameTopic = await ReadAsync(db, Shape + """
             AND l.id IN (
                SELECT n.learning_id FROM links mine
                JOIN links near ON near.provider = {0} AND near.user_id = {1} AND near.kind = 'item-topic' AND near.to_id = mine.to_id
                JOIN learning_sources n ON n.item_id = near.from_id
                WHERE mine.provider = {0} AND mine.user_id = {1} AND mine.kind = 'item-topic' AND mine.from_id = {2})
            """ + MostHeard, ct, owner.Provider, owner.UserId, itemId, limit);
        var words = string.Join(" | ", texts.SelectMany(SearchWords.Of).Distinct(StringComparer.Ordinal));
        var sameWord = words.Length == 0
            ? []
            : await ReadAsync(db, Shape + " AND l.search @@ to_tsquery('simple', {2})" + MostHeard, ct, owner.Provider, owner.UserId, words, limit);

        return had.Concat(sameTopic).Concat(sameWord).DistinctBy(l => l.Id).Take(limit).Select(ToLearning).ToList();
    }

    public async Task<ReplaceResult> ReplaceForItemAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<LearningEntry> entries, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        var named = entries.SelectMany(e => new[] { e.JoinId, e.AskId }).OfType<string>().ToArray();
        return await LockedAsync(db,
            async () =>
            {
                var item = await db.Database.SqlQuery<ItemOwnerRow>($"SELECT owner_provider, owner_user_id FROM captures WHERE id = {itemId} FOR KEY SHARE").ToListAsync(ct);
                if (item is not [var found] || (found.OwnerProvider is not null && (found.OwnerProvider != owner.Provider || found.OwnerUserId != owner.UserId)))
                {
                    return null;
                }

                return [.. await HadAsync(db, owner, itemId, ct), .. named];
            },
            () => WriteAsync(db, owner, itemId, entries, ct), new ReplaceResult([]), ct);
    }

    public async Task<IReadOnlyList<Learning>> ListForItemAsync(KnowledgeOwner owner, string itemId, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        var rows = await db.Database.SqlQueryRaw<ItemLearningRow>("""
            SELECT v.*, i.text AS item_text, i.why AS item_why, i.how AS item_how, i.quote AS quote, i.position AS position,
                   NOT EXISTS (
                       SELECT 1 FROM learning_sources o
                       WHERE o.learning_id = v.id AND o.item_id <> i.item_id AND o.added_at < i.added_at
                         AND NOT EXISTS (
                             SELECT 1 FROM links k WHERE k.provider = {0} AND k.user_id = {1} AND k.kind = 'mentions'
                               AND ((k.from_id = i.item_id AND k.to_id = o.item_id) OR (k.from_id = o.item_id AND k.to_id = i.item_id)))) AS is_new
            FROM (
            """ + Shape + """
             AND EXISTS (SELECT 1 FROM learning_sources m WHERE m.learning_id = l.id AND m.item_id = {2})
            GROUP BY l.id) v
            JOIN learning_sources i ON i.learning_id = v.id AND i.item_id = {2}
            ORDER BY i.position, v.id COLLATE "C"
            """, owner.Provider, owner.UserId, itemId).ToListAsync(ct);
        return rows.Select(r => ToLearning(r) with { Item = new ItemLearning(r.ItemText, r.ItemWhy, r.ItemHow, r.Quote, r.Position, r.IsNew) }).ToList();
    }

    public async Task<IReadOnlyDictionary<string, ItemLearningCounts>> CountForItemsAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        var ids = itemIds.ToArray();
        var rows = await db.Database.SqlQuery<ItemCountRow>($"""
            SELECT i.item_id AS item_id, count(*)::int AS total,
                   count(*) FILTER (WHERE EXISTS (
                       SELECT 1 FROM learning_sources o
                       WHERE o.learning_id = i.learning_id AND o.item_id <> i.item_id AND o.added_at < i.added_at
                         AND NOT EXISTS (
                             SELECT 1 FROM links k WHERE k.provider = {owner.Provider} AND k.user_id = {owner.UserId} AND k.kind = 'mentions'
                               AND ((k.from_id = i.item_id AND k.to_id = o.item_id) OR (k.from_id = o.item_id AND k.to_id = i.item_id)))))::int AS known,
                   count(*) FILTER (WHERE l.done_at IS NULL AND NOT EXISTS (
                       SELECT 1 FROM learning_sources o
                       WHERE o.learning_id = i.learning_id AND o.item_id <> i.item_id AND o.added_at < i.added_at
                         AND NOT EXISTS (
                             SELECT 1 FROM links k WHERE k.provider = {owner.Provider} AND k.user_id = {owner.UserId} AND k.kind = 'mentions'
                               AND ((k.from_id = i.item_id AND k.to_id = o.item_id) OR (k.from_id = o.item_id AND k.to_id = i.item_id)))))::int AS new_open
            FROM learning_sources i JOIN learnings l ON l.id = i.learning_id
            WHERE l.owner_provider = {owner.Provider} AND l.owner_user_id = {owner.UserId} AND i.item_id = ANY({ids})
            GROUP BY i.item_id
            """).ToListAsync(ct);
        return rows.ToDictionary(r => r.ItemId, r => new ItemLearningCounts(r.Total, r.Known, r.NewOpen), StringComparer.Ordinal);
    }

    public async Task<LearningPage> ListAsync(KnowledgeOwner owner, LearningQuery query, CancellationToken ct)
    {
        var newest = query.Sort == LearningSorts.Newest;
        (int Sources, int Links, DateTimeOffset CreatedAt, string Id) after = (0, 0, default, "");
        if (query.ContinuationToken is { } token)
        {
            var position = KeysetToken.Decode(query, token);
            after = (newest ? 0 : position.Sources, newest ? 0 : position.Links, SquirrelDbContext.ToTimestamp(position.CreatedAt), position.Id);
        }

        await using var db = await OpenAsync(owner, ct);
        var (filtered, topicId) = (query.TopicId is not null, query.TopicId ?? "");
        var counts = await db.Database.SqlQueryRaw<CountRow>(
            "SELECT count(DISTINCT l.id)::int AS total, count(DISTINCT l.id) FILTER (WHERE l.done_at IS NOT NULL)::int AS done, "
            + "count(DISTINCT s.item_id)::int AS links FROM learnings l LEFT JOIN learning_sources s ON s.learning_id = l.id WHERE " + Mine + InTopic,
            owner.Provider, owner.UserId, topicId, filtered).SingleAsync(ct);
        var found = (await ReadAsync(db, "SELECT * FROM (" + Shape + InTopic + """
             GROUP BY l.id) v
            WHERE (NOT {4} OR NOT v.done)
              AND (NOT {5}
                OR (CASE WHEN {6} THEN 0 ELSE v.sources END, CASE WHEN {6} THEN 0 ELSE v.links END, v.created_at) < ({7}, {8}, {9})
                OR ((CASE WHEN {6} THEN 0 ELSE v.sources END, CASE WHEN {6} THEN 0 ELSE v.links END, v.created_at) = ({7}, {8}, {9}) AND v.id COLLATE "C" > {10}))
            ORDER BY CASE WHEN {6} THEN 0 ELSE v.sources END DESC, CASE WHEN {6} THEN 0 ELSE v.links END DESC, v.created_at DESC, v.id COLLATE "C"
            LIMIT {11}
            """, ct, owner.Provider, owner.UserId, topicId, filtered, query.Todo, query.ContinuationToken is not null, newest,
            after.Sources, after.Links, after.CreatedAt, after.Id, LearningPage.Size + 1)).Select(ToLearning).ToList();

        var page = found.Take(LearningPage.Size).ToList();
        var next = found.Count > page.Count ? KeysetToken.Encode(query, page[^1].Sources, page[^1].Links, page[^1].CreatedAt, page[^1].Id) : null;
        return new LearningPage(page, counts.Total, counts.Done, counts.Links, next);
    }

    public async Task<LearningDetail?> GetAsync(KnowledgeOwner owner, string id, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        if (await OneAsync(db, owner, id, ct) is not { } learning)
        {
            return null;
        }

        var sources = await db.Database.SqlQuery<SourceViewRow>($"""
            SELECT s.item_id AS item_id, s.text AS text, s.quote AS quote, s.item_id = l.text_item_id AS original,
                   (SELECT k.to_id FROM links k JOIN learning_sources o ON o.learning_id = l.id AND o.item_id = k.to_id
                    WHERE k.provider = {owner.Provider} AND k.user_id = {owner.UserId} AND k.kind = 'mentions' AND k.from_id = s.item_id
                    ORDER BY k.to_id COLLATE "C" LIMIT 1) AS about
            FROM learning_sources s JOIN learnings l ON l.id = s.learning_id
            WHERE l.id = {id}
            ORDER BY s.item_id <> l.text_item_id, s.added_at DESC, s.item_id COLLATE "C"
            """).ToListAsync(ct);
        var asks = await db.Database.SqlQuery<AskViewRow>($"""
            SELECT l.id AS id, l.text AS text, l.why AS why, p.differs AS differs
            FROM learning_pairs p JOIN learnings l ON l.id = CASE WHEN p.a_id = {id} THEN p.b_id ELSE p.a_id END
            WHERE (p.a_id = {id} OR p.b_id = {id}) AND p.state = 'asked'
            ORDER BY l.id COLLATE "C"
            """).ToListAsync(ct);
        return new LearningDetail(learning,
            sources.Select(s => new LearningSource(s.ItemId, s.Text, s.Quote, s.Original, s.About)).ToList(),
            asks.Select(a => new LearningAsk(a.Id, a.Text, a.Why, a.Differs)).ToList());
    }

    public async Task<IReadOnlyList<LearningDetail>> ListDetailsAsync(KnowledgeOwner owner, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        var found = await ReadAsync(db, "SELECT * FROM (" + Shape + """
             GROUP BY l.id) v
            ORDER BY v.created_at DESC, v.id COLLATE "C"
            """, ct, owner.Provider, owner.UserId);
        var sources = (await db.Database.SqlQuery<SourceOfRow>($"""
            SELECT l.id AS learning_id, s.item_id AS item_id, s.text AS text, s.quote AS quote, s.item_id = l.text_item_id AS original,
                   (SELECT k.to_id FROM links k JOIN learning_sources o ON o.learning_id = l.id AND o.item_id = k.to_id
                    WHERE k.provider = {owner.Provider} AND k.user_id = {owner.UserId} AND k.kind = 'mentions' AND k.from_id = s.item_id
                    ORDER BY k.to_id COLLATE "C" LIMIT 1) AS about
            FROM learning_sources s JOIN learnings l ON l.id = s.learning_id
            WHERE l.owner_provider = {owner.Provider} AND l.owner_user_id = {owner.UserId}
            ORDER BY s.item_id <> l.text_item_id, s.added_at DESC, s.item_id COLLATE "C"
            """).ToListAsync(ct)).ToLookup(s => s.LearningId, StringComparer.Ordinal);
        var asks = (await db.Database.SqlQuery<AskOfRow>($"""
            SELECT m.id AS learning_id, l.id AS id, l.text AS text, l.why AS why, p.differs AS differs
            FROM learning_pairs p JOIN learnings m ON m.id = p.a_id OR m.id = p.b_id
            JOIN learnings l ON l.id = CASE WHEN p.a_id = m.id THEN p.b_id ELSE p.a_id END
            WHERE m.owner_provider = {owner.Provider} AND m.owner_user_id = {owner.UserId} AND p.state = 'asked'
            ORDER BY l.id COLLATE "C"
            """).ToListAsync(ct)).ToLookup(a => a.LearningId, StringComparer.Ordinal);
        return [.. found.Select(ToLearning).Select(l => new LearningDetail(l,
            [.. sources[l.Id].Select(s => new LearningSource(s.ItemId, s.Text, s.Quote, s.Original, s.About))],
            [.. asks[l.Id].Select(a => new LearningAsk(a.Id, a.Text, a.Why, a.Differs))]))];
    }

    public async Task<Learning?> SetDoneAsync(KnowledgeOwner owner, string id, bool done, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        var now = time.GetUtcNow().ToUniversalTime();
        await Owned(db, owner).Where(l => l.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.DoneAt, l => done ? l.DoneAt ?? now : (DateTimeOffset?)null), ct);
        return await OneAsync(db, owner, id, ct);
    }

    public async Task<SplitResult> SplitAsync(KnowledgeOwner owner, string id, string itemId, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        return await LockedAsync(db, () => Task.FromResult<string[]?>([id]), async () =>
        {
            var sources = await db.LearningSources.AsNoTracking()
                .Where(s => s.LearningId == id && Owned(db, owner).Any(l => l.Id == id)).Select(s => s.ItemId).ToListAsync(ct);
            if (!sources.Contains(itemId))
            {
                return new SplitResult(SplitStatus.NotFound, null);
            }

            if (sources.Count == 1)
            {
                return new SplitResult(SplitStatus.LastSource, null);
            }

            var split = New(owner, itemId);
            db.Learnings.Add(split);
            await db.SaveChangesAsync(ct);
            await db.LearningSources.Where(s => s.LearningId == id && s.ItemId == itemId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LearningId, split.Id), ct);
            var (a, b) = Pair(id, split.Id);
            db.LearningPairs.Add(new LearningPairRow { OwnerProvider = owner.Provider, OwnerUserId = owner.UserId, AId = a, BId = b, State = LearningPairRow.Different });
            await db.SaveChangesAsync(ct);
            await SetWordsAsync(db, [id, split.Id], ct);
            return new SplitResult(SplitStatus.Split, split.Id);
        }, new SplitResult(SplitStatus.NotFound, null), ct);
    }

    public async Task<string?> AnswerAsync(KnowledgeOwner owner, string id, string otherId, bool same, CancellationToken ct)
    {
        await using var db = await OpenAsync(owner, ct);
        return await LockedAsync(db,
            async () =>
            {
                var partners = await db.LearningPairs.AsNoTracking()
                    .Where(p => p.AId == id || p.BId == id || p.AId == otherId || p.BId == otherId)
                    .Select(p => new { p.AId, p.BId }).ToListAsync(ct);
                return [id, otherId, .. partners.SelectMany(p => new[] { p.AId, p.BId })];
            },
            async () =>
            {
                if (id == otherId || await Owned(db, owner).CountAsync(l => l.Id == id || l.Id == otherId, ct) != 2)
                {
                    return null;
                }

                if (same)
                {
                    await JoinAsync(db, id, otherId, ct);
                }
                else
                {
                    var (a, b) = Pair(id, otherId);
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO learning_pairs (owner_provider, owner_user_id, a_id, b_id, state, reason_item_id)
                        VALUES ({owner.Provider}, {owner.UserId}, {a}, {b}, 'different', NULL)
                        ON CONFLICT (a_id, b_id) DO UPDATE SET state = 'different', reason_item_id = NULL, differs = NULL
                        """, ct);
                }

                return id;
            }, null, ct);
    }

    internal static async Task<bool> DeleteItemAsync(SquirrelDbContext db, string itemId, IQueryable<CaptureItem> item, CancellationToken ct) =>
        await LockedAsync(db,
            async () =>
            {
                if (!await item.AnyAsync(ct))
                {
                    return null;
                }

                await db.Database.ExecuteSqlAsync($"SELECT id FROM captures WHERE id = {itemId} FOR UPDATE", ct);
                return await db.LearningSources.Where(s => s.ItemId == itemId).Select(s => s.LearningId).ToArrayAsync(ct);
            },
            async () =>
            {
                var touched = await db.LearningSources.Where(s => s.ItemId == itemId).Select(s => s.LearningId).ToArrayAsync(ct);
                if (await item.ExecuteDeleteAsync(ct) == 0)
                {
                    return false;
                }

                await db.LearningPairs.Where(p => p.State == LearningPairRow.Asked && p.ReasonItemId == itemId).ExecuteDeleteAsync(ct);
                await SetWordsAsync(db, touched, ct);
                await DeleteWithoutSourceAsync(db, touched, ct);
                return true;
            }, false, ct);

    private static async Task<T> LockedAsync<T>(SquirrelDbContext db, Func<Task<string[]?>> touched, Func<Task<T>> write, T refused, CancellationToken ct)
    {
        while (true)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (await touched() is not { } ids)
            {
                return refused;
            }

            await db.Database.ExecuteSqlAsync($"""SELECT id FROM learnings WHERE id = ANY({ids}) ORDER BY id COLLATE "C" FOR UPDATE""", ct);
            if (await touched() is not { } now)
            {
                return refused;
            }

            if (now.Except(ids, StringComparer.Ordinal).Any())
            {
                continue;
            }

            var result = await write();
            await transaction.CommitAsync(ct);
            return result;
        }
    }

    private async Task<SquirrelDbContext> OpenAsync(KnowledgeOwner owner, CancellationToken ct)
    {
        var db = await contexts.CreateDbContextAsync(ct);
        try
        {
            if (!readOnly)
            {
                await RepairAsync(db, owner, ct);
            }

            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static async Task RepairAsync(SquirrelDbContext db, KnowledgeOwner owner, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM learning_pairs p
            WHERE p.owner_provider = {owner.Provider} AND p.owner_user_id = {owner.UserId} AND p.state = 'asked'
              AND NOT EXISTS (SELECT 1 FROM captures c WHERE c.id = p.reason_item_id)
            """, ct);
        var stale = await Owned(db, owner)
            .Where(l => l.TextItemId != NoSource && !db.LearningSources.Any(s => s.LearningId == l.Id && s.ItemId == l.TextItemId))
            .Select(l => l.Id).ToArrayAsync(ct);
        if (stale.Length == 0)
        {
            return;
        }

        await LockedAsync(db, () => Task.FromResult<string[]?>(stale), async () =>
        {
            await SetWordsAsync(db, stale, ct);
            await DeleteWithoutSourceAsync(db, stale, ct);
            return true;
        }, false, ct);
    }

    private async Task<ReplaceResult> WriteAsync(SquirrelDbContext db, KnowledgeOwner owner, string itemId, IReadOnlyList<LearningEntry> entries, CancellationToken ct)
    {
        var had = await HadAsync(db, owner, itemId, ct);
        var old = await db.LearningSources.AsNoTracking().Where(s => s.ItemId == itemId && had.Contains(s.LearningId))
            .ToDictionaryAsync(s => s.LearningId, StringComparer.Ordinal, ct);
        await db.LearningSources.Where(s => s.ItemId == itemId && had.Contains(s.LearningId)).ExecuteDeleteAsync(ct);

        var (targets, made) = await AssignAsync(db, owner, itemId, entries, had, old, ct);
        db.Learnings.AddRange(made);
        await db.SaveChangesAsync(ct);
        var now = time.GetUtcNow().ToUniversalTime();
        db.LearningSources.AddRange(entries.Select((entry, i) => new LearningSourceRow
        {
            LearningId = targets[i], ItemId = itemId, Text = entry.Text, Why = entry.Why, How = entry.How, Quote = entry.Quote, Position = entry.Position,
            AddedAt = old.TryGetValue(targets[i], out var before) ? before.AddedAt : now,
        }));
        await db.SaveChangesAsync(ct);

        string[] changed = [.. had.Union(targets, StringComparer.Ordinal)];
        await SetWordsAsync(db, changed, ct);
        await db.LearningPairs.Where(p => p.State == LearningPairRow.Asked && p.ReasonItemId == itemId).ExecuteDeleteAsync(ct);
        for (var i = 0; i < entries.Count; i++)
        {
            await AskAsync(db, owner, targets[i], entries[i], itemId, ct);
        }

        await Owned(db, owner).Where(l => had.Contains(l.Id) && l.DoneAt != null && !db.LearningSources.Any(s => s.LearningId == l.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.TextItemId, NoSource), ct);
        await DeleteWithoutSourceAsync(db, had, ct);
        return new ReplaceResult(targets);
    }

    private async Task<(string[] Targets, List<LearningRow> Made)> AssignAsync(SquirrelDbContext db, KnowledgeOwner owner, string itemId,
        IReadOnlyList<LearningEntry> entries, string[] had, Dictionary<string, LearningSourceRow> old, CancellationToken ct)
    {
        var joinIds = entries.Select(e => e.JoinId).OfType<string>().ToArray();
        var known = (await Owned(db, owner).Where(l => joinIds.Contains(l.Id)).Select(l => l.Id).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var different = (await db.LearningPairs.AsNoTracking()
                .Where(p => p.State == LearningPairRow.Different && (had.Contains(p.AId) || had.Contains(p.BId)))
                .Select(p => new { p.AId, p.BId }).ToListAsync(ct))
            .Select(p => (p.AId, p.BId)).ToHashSet();
        var targets = new string?[entries.Count];
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var refused = new List<(int Index, string[] Partners)>();

        bool Take(int index, string? id)
        {
            if (id is null || !taken.Add(id))
            {
                return false;
            }

            targets[index] = id;
            return true;
        }

        string? SameText(int index) => had.FirstOrDefault(id => !taken.Contains(id) && LearningWords.Same(old[id].Text, entries[index].Text));

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].JoinId is not { } join || !known.Contains(join))
            {
                Take(i, SameText(i));
                continue;
            }

            string[] partners = old.ContainsKey(join) ? [] : [.. had.Where(id => different.Contains(Pair(id, join)))];
            if (partners.Length > 0)
            {
                refused.Add((i, partners));
            }
            else
            {
                Take(i, join);
            }
        }

        foreach (var (index, partners) in refused)
        {
            if (!Take(index, partners.FirstOrDefault(p => !taken.Contains(p))))
            {
                Take(index, SameText(index));
            }
        }

        var made = new List<LearningRow>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (targets[i] is null)
            {
                var row = New(owner, itemId);
                made.Add(row);
                targets[i] = row.Id;
            }
        }

        return ([.. targets.OfType<string>()], made);
    }

    private static async Task AskAsync(SquirrelDbContext db, KnowledgeOwner owner, string id, LearningEntry entry, string itemId, CancellationToken ct)
    {
        var askId = entry.AskId;
        if (askId is null || askId == id || !await Owned(db, owner).AnyAsync(l => l.Id == askId, ct))
        {
            return;
        }

        var (a, b) = Pair(id, askId);
        if (await db.LearningPairs.AnyAsync(p => p.AId == a && p.BId == b, ct)
            || await Questions(db, id).CountAsync(ct) >= ILearningStore.MaxQuestions
            || await Questions(db, askId).CountAsync(ct) >= ILearningStore.MaxQuestions)
        {
            return;
        }

        db.LearningPairs.Add(new LearningPairRow
        {
            OwnerProvider = owner.Provider, OwnerUserId = owner.UserId, AId = a, BId = b, State = LearningPairRow.Asked, ReasonItemId = itemId,
            Differs = entry.AskReason,
        });
        await db.SaveChangesAsync(ct);
    }

    private static async Task JoinAsync(SquirrelDbContext db, string id, string otherId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            UPDATE learning_sources k SET added_at = least(k.added_at, g.added_at)
            FROM learning_sources g WHERE k.learning_id = {id} AND g.learning_id = {otherId} AND g.item_id = k.item_id
            """, ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE learning_sources SET learning_id = {id}
            WHERE learning_id = {otherId} AND item_id NOT IN (SELECT item_id FROM learning_sources WHERE learning_id = {id})
            """, ct);
        await db.Database.ExecuteSqlAsync($"UPDATE learnings SET done_at = NULL WHERE id = {id} AND (SELECT done_at FROM learnings WHERE id = {otherId}) IS NULL", ct);

        var pairs = await db.LearningPairs.AsNoTracking().Where(p => p.AId == id || p.BId == id || p.AId == otherId || p.BId == otherId).ToListAsync(ct);
        var existing = pairs.Where(p => p.AId != otherId && p.BId != otherId).ToDictionary(p => (p.AId, p.BId));
        var moved = new List<string>();
        await db.LearningPairs.Where(p => p.AId == otherId || p.BId == otherId).ExecuteDeleteAsync(ct);
        foreach (var pair in pairs.Where(p => p.AId == otherId || p.BId == otherId))
        {
            var third = pair.AId == otherId ? pair.BId : pair.AId;
            if (third == id)
            {
                continue;
            }

            var (a, b) = Pair(id, third);
            if (!existing.TryGetValue((a, b), out var target))
            {
                db.LearningPairs.Add(new LearningPairRow
                {
                    OwnerProvider = pair.OwnerProvider, OwnerUserId = pair.OwnerUserId, AId = a, BId = b, State = pair.State, ReasonItemId = pair.ReasonItemId,
                    Differs = pair.Differs,
                });
                if (pair.State == LearningPairRow.Asked)
                {
                    moved.Add(third);
                }
            }
            else if (pair.State == LearningPairRow.Different && target.State == LearningPairRow.Asked)
            {
                await db.LearningPairs.Where(p => p.AId == a && p.BId == b)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, LearningPairRow.Different).SetProperty(p => p.ReasonItemId, (string?)null).SetProperty(p => p.Differs, (string?)null), ct);
            }
        }

        await db.SaveChangesAsync(ct);
        var surplus = await Questions(db, id).CountAsync(ct) - ILearningStore.MaxQuestions;
        foreach (var third in moved.OrderByDescending(x => x, StringComparer.Ordinal).Take(Math.Max(surplus, 0)))
        {
            var (a, b) = Pair(id, third);
            await db.LearningPairs.Where(p => p.AId == a && p.BId == b).ExecuteDeleteAsync(ct);
        }

        await db.Learnings.Where(l => l.Id == otherId).ExecuteDeleteAsync(ct);
        await SetWordsAsync(db, [id], ct);
    }

    private static Task SetWordsAsync(SquirrelDbContext db, string[] ids, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            UPDATE learnings l SET text = w.text, why = w.why, how = w.how, text_item_id = w.item_id
            FROM (
                SELECT DISTINCT ON (s.learning_id) s.learning_id, s.item_id, s.text, s.why, s.how
                FROM learning_sources s
                JOIN learnings mine ON mine.id = s.learning_id
                JOIN captures c ON c.id = s.item_id
                WHERE s.learning_id = ANY({ids})
                ORDER BY s.learning_id, c.source_type = 'instagram',
                    NOT EXISTS (
                        SELECT 1 FROM links k JOIN learning_sources o ON o.learning_id = s.learning_id AND o.item_id = k.from_id
                        WHERE k.provider = mine.owner_provider AND k.user_id = mine.owner_user_id AND k.kind = 'mentions' AND k.to_id = s.item_id),
                    s.added_at, s.item_id COLLATE "C") w
            WHERE l.id = w.learning_id
            """, ct);

    private static Task DeleteWithoutSourceAsync(SquirrelDbContext db, string[] ids, CancellationToken ct) =>
        db.Learnings.Where(l => ids.Contains(l.Id) && l.TextItemId != NoSource && !db.LearningSources.Any(s => s.LearningId == l.Id)).ExecuteDeleteAsync(ct);

    private static IQueryable<LearningRow> Owned(SquirrelDbContext db, KnowledgeOwner owner) =>
        db.Learnings.AsNoTracking().Where(l => l.OwnerProvider == owner.Provider && l.OwnerUserId == owner.UserId);

    private static IQueryable<LearningPairRow> Questions(SquirrelDbContext db, string id) =>
        db.LearningPairs.Where(p => p.State == LearningPairRow.Asked && (p.AId == id || p.BId == id));

    private static Task<string[]> HadAsync(SquirrelDbContext db, KnowledgeOwner owner, string itemId, CancellationToken ct) =>
        Owned(db, owner).Where(l => db.LearningSources.Any(s => s.LearningId == l.Id && s.ItemId == itemId))
            .OrderBy(l => EF.Functions.Collate(l.Id, "C")).Select(l => l.Id).ToArrayAsync(ct);

    private LearningRow New(KnowledgeOwner owner, string itemId) => new()
    {
        Id = Guid.NewGuid().ToString("N"), OwnerProvider = owner.Provider, OwnerUserId = owner.UserId, Text = "", Why = "", TextItemId = itemId,
        CreatedAt = SquirrelDbContext.ToTimestamp(CaptureValidator.FormatTimestamp(time.GetUtcNow())),
    };

    private static (string A, string B) Pair(string x, string y) => string.CompareOrdinal(x, y) < 0 ? (x, y) : (y, x);

    private static Task<List<ViewRow>> ReadAsync(SquirrelDbContext db, string sql, CancellationToken ct, params object[] parameters) =>
        db.Database.SqlQueryRaw<ViewRow>(sql, parameters).ToListAsync(ct);

    private static async Task<Learning?> OneAsync(SquirrelDbContext db, KnowledgeOwner owner, string id, CancellationToken ct) =>
        (await ReadAsync(db, Shape + " AND l.id = {2} GROUP BY l.id", ct, owner.Provider, owner.UserId, id)).Select(ToLearning).SingleOrDefault();

    private static Learning ToLearning(ViewRow r) =>
        new(r.Id, r.Text, r.Why, r.How, r.Links, r.Sources, r.Done, CaptureValidator.FormatTimestamp(r.CreatedAt));

    private class ViewRow
    {
        public required string Id { get; set; }

        public required string Text { get; set; }

        public required string Why { get; set; }

        public string? How { get; set; }

        public int Links { get; set; }

        public int Sources { get; set; }

        public bool Done { get; set; }

        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class ItemLearningRow : ViewRow
    {
        public required string ItemText { get; set; }

        public required string ItemWhy { get; set; }

        public string? ItemHow { get; set; }

        public string? Quote { get; set; }

        public int Position { get; set; }

        public bool IsNew { get; set; }
    }

    private sealed record ItemCountRow(string ItemId, int Total, int Known, int NewOpen);

    private sealed record ItemOwnerRow(string? OwnerProvider, string? OwnerUserId);

    private sealed record CountRow(int Total, int Done, int Links);

    private sealed record SourceViewRow(string ItemId, string Text, string? Quote, bool Original, string? About);

    private sealed record AskViewRow(string Id, string Text, string Why, string? Differs);

    private sealed record SourceOfRow(string LearningId, string ItemId, string Text, string? Quote, bool Original, string? About);

    private sealed record AskOfRow(string LearningId, string Id, string Text, string Why, string? Differs);
}
