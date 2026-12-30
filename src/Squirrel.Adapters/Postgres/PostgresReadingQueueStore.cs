using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>ReadingQueueStore adapter: the reading_queue table joined with captures and, for the topic filter, links (D104).</summary>
public sealed class PostgresReadingQueueStore(IDbContextFactory<SquirrelDbContext> contexts, TimeProvider time) : IReadingQueueStore
{
    public async Task<bool> AddAsync(ItemOwner owner, string itemId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // Millisecond precision, like the contract format, so a continuation token names the stored instant exactly.
        var now = SquirrelDbContext.ToTimestamp(CaptureValidator.FormatTimestamp(time.GetUtcNow()));
        // One atomic statement. FOR KEY SHARE holds off a concurrent delete of the item; a deleted or unknown item gives no row.
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO reading_queue (owner_provider, owner_user_id, item_id, queued_at)
            SELECT {owner.Provider}, {owner.UserId}, id, {now} FROM captures WHERE id = {itemId} FOR KEY SHARE
            ON CONFLICT (owner_provider, owner_user_id, item_id) DO UPDATE SET done_at = NULL
            """, ct) == 1;
    }

    public async Task<bool> AddIfMissingAsync(ItemOwner owner, string itemId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var now = SquirrelDbContext.ToTimestamp(CaptureValidator.FormatTimestamp(time.GetUtcNow()));
        return await db.Database.ExecuteSqlAsync($"""
            INSERT INTO reading_queue (owner_provider, owner_user_id, item_id, queued_at)
            SELECT {owner.Provider}, {owner.UserId}, id, {now} FROM captures WHERE id = {itemId} FOR KEY SHARE
            ON CONFLICT (owner_provider, owner_user_id, item_id) DO NOTHING
            """, ct) == 1;
    }

    public async Task<bool> MarkDoneAsync(ItemOwner owner, string itemId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        DateTimeOffset? now = time.GetUtcNow().ToUniversalTime();
        return await db.ReadingQueue
            .Where(q => q.OwnerProvider == owner.Provider && q.OwnerUserId == owner.UserId && q.ItemId == itemId && q.DoneAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.DoneAt, now), ct) == 1;
    }

    public async Task<QueuePage> ListAsync(ItemOwner owner, QueueQuery query, CancellationToken ct)
    {
        var after = query.ContinuationToken is null ? null : KeysetToken.Decode(query, query.ContinuationToken);
        var oldest = query.Sort == QueueQuery.Oldest;
        await using var db = await contexts.CreateDbContextAsync(ct);

        var entries = db.ReadingQueue.Where(q => q.OwnerProvider == owner.Provider && q.OwnerUserId == owner.UserId && q.DoneAt == null);

        var settled = db.Captures.Where(c => c.Status != "captured" && c.Status != "processing");
        // Before the token and the filters: they limit the page, not the count.
        var unreadCount = await entries.CountAsync(q => settled.Any(c => c.Id == q.ItemId), ct);

        // Ids compare and sort in the "C" collation: the contract orders ties by ordinal item id.
        if (after is not null)
        {
            var (at, id) = (after.CapturedAt, after.Id);
            entries = oldest
                ? entries.Where(q => q.QueuedAt > at || (q.QueuedAt == at && string.Compare(EF.Functions.Collate(q.ItemId, "C"), id) > 0))
                : entries.Where(q => q.QueuedAt < at || (q.QueuedAt == at && string.Compare(EF.Functions.Collate(q.ItemId, "C"), id) > 0));
        }

        if (query.TopicId is { } topicId)
        {
            entries = entries.Where(q => db.Links.Any(l =>
                l.Provider == owner.Provider && l.UserId == owner.UserId && l.Kind == "item-topic" && l.FromId == q.ItemId && l.ToId == topicId));
        }

        var items = settled;
        if (query.Tag is { } tag)
        {
            items = items.Where(c => c.Tags.Contains(tag));
        }

        var joined = entries.Join(items, q => q.ItemId, c => c.Id, (q, c) => new { Entry = q, Item = c });
        var ordered = oldest ? joined.OrderBy(x => x.Entry.QueuedAt) : joined.OrderByDescending(x => x.Entry.QueuedAt);
        var matches = await ordered.ThenBy(x => EF.Functions.Collate(x.Entry.ItemId, "C")).Take(query.PageSize + 1)
            .Select(x => new
            {
                x.Item.Id, x.Item.Title, x.Item.DisplayTitle, x.Item.SourceType, x.Item.Summary, x.Item.Tags,
                x.Entry.QueuedAt, x.Entry.EstimateSeconds, x.Entry.EstimateKind,
            })
            .ToListAsync(ct);

        var page = matches.Take(query.PageSize)
            .Select(x => new QueueEntryView(x.Id, x.Title, x.DisplayTitle, x.SourceType, x.Summary, x.Tags, CaptureValidator.FormatTimestamp(x.QueuedAt),
                x.EstimateSeconds is { } seconds && x.EstimateKind is { } kind ? new ReadingEstimate(seconds, kind) : null))
            .ToList();
        return new QueuePage(page, matches.Count > query.PageSize ? KeysetToken.Encode(query, page[^1].QueuedAt, page[^1].Id) : null, unreadCount);
    }

    public async Task<IReadOnlyDictionary<string, QueueState>> StatesAsync(ItemOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ids = itemIds.ToArray();
        var rows = await db.ReadingQueue.Where(q => q.OwnerProvider == owner.Provider && q.OwnerUserId == owner.UserId && ids.Contains(q.ItemId))
            .Select(q => new { q.ItemId, q.DoneAt, q.EstimateSeconds, q.EstimateKind })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.ItemId,
            r => new QueueState(r.DoneAt == null, r.EstimateSeconds is { } seconds && r.EstimateKind is { } kind ? new ReadingEstimate(seconds, kind) : null),
            StringComparer.Ordinal);
    }

    public async Task<int> SetEstimateAsync(string itemId, ReadingEstimate estimate, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        int? seconds = estimate.Seconds;
        return await db.ReadingQueue.Where(q => q.ItemId == itemId)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.EstimateSeconds, seconds).SetProperty(q => q.EstimateKind, estimate.Kind), ct);
    }
}
