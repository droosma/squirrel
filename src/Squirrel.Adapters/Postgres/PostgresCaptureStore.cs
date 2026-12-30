using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>CaptureStore adapter: PostgreSQL through EF Core. Same behavior as the Cosmos adapter; keyset paging on (captured_at, id).</summary>
public sealed partial class PostgresCaptureStore(IDbContextFactory<SquirrelDbContext> contexts) : ICaptureStore
{
    public async Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        // One atomic statement. A concurrent insert of the same id waits, then inserts nothing and returns no row.
        DateTimeOffset? archivedAt = item.ArchivedAt is null ? null : SquirrelDbContext.ToTimestamp(item.ArchivedAt);
        var inserted = await db.Database.SqlQuery<string>($"""
            INSERT INTO captures (id, schema_version, url, title, text, note, source_type, status, captured_at, received_at, client, summary,
                                  tags, archived_at, updated_at, display_title, owner_provider, owner_user_id)
            VALUES ({item.Id}, {item.SchemaVersion}, {item.Url}, {item.Title}, {item.Text}, {item.Note}, {item.SourceType}, {item.Status},
                    {SquirrelDbContext.ToTimestamp(item.CapturedAt)}, {SquirrelDbContext.ToTimestamp(item.ReceivedAt)}, {item.Client}, {item.Summary},
                    {item.Tags.ToArray()}, {archivedAt}, {SquirrelDbContext.ToTimestamp(item.UpdatedAt)}, {item.DisplayTitle}, {item.OwnerProvider}, {item.OwnerUserId})
            ON CONFLICT (id) DO NOTHING
            RETURNING status AS "Value"
            """).ToListAsync(cancellationToken);
        if (inserted.Count == 1)
        {
            return new CreateResult(true, inserted[0]);
        }

        // A new statement sees the committed row of the other insert.
        var existing = await db.Captures.Where(c => c.Id == item.Id).Select(c => new { c.Status, c.OwnerProvider, c.OwnerUserId }).SingleAsync(cancellationToken);
        return new CreateResult(false, existing.Status, existing.OwnerProvider is { } provider && existing.OwnerUserId is { } userId ? new ItemOwner(provider, userId) : null);
    }

    public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) =>
        ListPageAsync(scope, query, cancellationToken);

    /// <summary>Unscoped worker read: every item that matches the filters, whatever its owner (the sweep, the knowledge counts).</summary>
    public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken) =>
        ListPageAsync(null, query, cancellationToken);

    private async Task<CapturePage> ListPageAsync(OwnerScope? scope, CaptureQuery query, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await PageAsync(db, scope, query, captures => captures, cancellationToken);
    }

    internal static async Task<CapturePage> PageAsync(SquirrelDbContext db, OwnerScope? scope, CaptureQuery query,
        Func<IQueryable<CaptureItem>, IQueryable<CaptureItem>> narrow, CancellationToken cancellationToken)
    {
        var after = query.ContinuationToken is null ? null : KeysetToken.Decode(query, query.ContinuationToken);
        // The token values go in as parameters, so a crafted token cannot change the query (SEC: a bad token is a 400, never a 500).
        var captures = (after is null
            ? db.Captures
            : db.Captures.FromSqlInterpolated($"SELECT * FROM captures WHERE (captured_at, id) < ({after.CapturedAt}, {after.Id})")).AsNoTracking();

        captures = narrow(Filter(captures, scope, query));

        // The list projection (contract v3, BUG-9): text and steps are not read. The owner is stored, never returned (contract v8).
        var matches = await captures.OrderByDescending(c => c.CapturedAt).ThenByDescending(c => c.Id).Take(query.PageSize + 1)
            .Select(c => new
            {
                c.Id, c.SchemaVersion, c.Url, c.Title, c.Note, c.SourceType, c.Status, c.CapturedAt, c.ReceivedAt, c.Client, c.Summary, c.Tags, c.ArchivedAt,
                c.UpdatedAt, c.Links, c.DisplayTitle, c.Progress,
            })
            .ToListAsync(cancellationToken);
        var page = matches.Take(query.PageSize)
            .Select(c => new CaptureListItem(
                c.Id, c.SchemaVersion, c.Url, c.Title, c.Note, c.SourceType, c.Status, c.CapturedAt, c.ReceivedAt, c.Client, c.Summary, c.Tags, c.ArchivedAt,
                c.UpdatedAt ?? c.ReceivedAt, c.Links, DisplayTitle: c.DisplayTitle, Progress: c.Progress))
            .ToList();
        return new CapturePage(page, matches.Count > query.PageSize ? KeysetToken.Encode(query, page[^1].CapturedAt, page[^1].Id) : null);
    }

    public async Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var total = await Filter(db.Captures.AsNoTracking(), scope, query).CountAsync(cancellationToken);
        var status = await Filter(db.Captures.AsNoTracking(), scope, query with { Statuses = [] })
            .GroupBy(c => c.Status).Select(g => new { Key = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        var sourceType = await Filter(db.Captures.AsNoTracking(), scope, query with { SourceTypes = [] })
            .GroupBy(c => c.SourceType).Select(g => new { Key = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        return new CaptureCounts(total, status.ToDictionary(x => x.Key, x => x.Count), sourceType.ToDictionary(x => x.Key, x => x.Count));
    }

    /// <summary>
    /// The owner filter (D97, D98): the items of the scope's owner, and, when the scope includes them, the items stored before ownership with no owner.
    /// The captured values go in as parameters, like every other filter value. A null scope is the worker path: no owner filter at all.
    /// </summary>
    internal static Expression<Func<CaptureItem, bool>> ScopeFilter(OwnerScope scope)
    {
        var (provider, userId) = (scope.Owner.Provider, scope.Owner.UserId);
        var includeUnowned = scope.IncludeUnowned;
        return c => (c.OwnerProvider == provider && c.OwnerUserId == userId) || (includeUnowned && c.OwnerProvider == null);
    }

    private static IQueryable<CaptureItem> Filter(IQueryable<CaptureItem> captures, OwnerScope? scope, CaptureQuery query)
    {
        if (scope is { } owner)
        {
            captures = captures.Where(ScopeFilter(owner));
        }

        if (query.Statuses.Count > 0)
        {
            captures = captures.Where(c => query.Statuses.Contains(c.Status));
        }

        if (query.SourceTypes.Count > 0)
        {
            captures = captures.Where(c => query.SourceTypes.Contains(c.SourceType));
        }

        // Case-insensitive substring per term (ILIKE). \ escapes %, _ and \ itself, so every character is literal.
        foreach (var term in query.Terms)
        {
            var pattern = "%" + LikeEscape().Replace(term, @"\$0") + "%";
            captures = captures.Where(c =>
                EF.Functions.ILike(c.Note!, pattern, @"\") || EF.Functions.ILike(c.Title!, pattern, @"\") || EF.Functions.ILike(c.DisplayTitle!, pattern, @"\") || EF.Functions.ILike(c.Url, pattern, @"\")
                || EF.Functions.ILike(c.Summary!, pattern, @"\") || EF.Functions.ILike(string.Join(" ", c.Tags), pattern, @"\")); // terms hold no whitespace, so the join cannot create a false match
        }

        if (query.Tags.Count > 0)
        {
            var tags = query.Tags.ToArray();
            captures = captures.Where(c => tags.All(t => c.Tags.Contains(t)));
        }

        if (query.Untagged)
        {
            captures = captures.Where(c => c.Tags.Count == 0);
        }

        captures = query.Archived switch
        {
            ArchivedFilter.NotArchived => captures.Where(c => c.ArchivedAt == null),
            ArchivedFilter.Archived => captures.Where(c => c.ArchivedAt != null),
            _ => captures,
        };

        return captures;
    }

    public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) =>
        UpdateRowAsync(id, scope, current => current.WithUserFields(change(current)), stored => set => set
            .SetProperty(c => c.Note, stored.Note)
            .SetProperty(c => c.Tags, stored.Tags)
            .SetProperty(c => c.ArchivedAt, stored.ArchivedAt)
            .SetProperty(c => c.UpdatedAt, stored.UpdatedAt), cancellationToken);

    public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) =>
        UpdateRowAsync(id, null, current => current.WithPipelineFields(change(current)), stored => set => set
            .SetProperty(c => c.Status, stored.Status)
            .SetProperty(c => c.Summary, stored.Summary)
            .SetProperty(c => c.Links, stored.Links)
            .SetProperty(c => c.DisplayTitle, stored.DisplayTitle)
            .SetProperty(c => c.Progress, stored.Progress), cancellationToken);

    public async Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await db.Captures.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        return row?.WithV2Defaults();
    }

    public async Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await db.Captures.AsNoTracking().Where(ScopeFilter(scope)).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        return row?.WithV2Defaults();
    }

    public async Task<IReadOnlySet<string>> ExistingIdsAsync(OwnerScope scope, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return new HashSet<string>();
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var wanted = ids.ToArray();
        var existing = await db.Captures.Where(ScopeFilter(scope)).Where(c => wanted.Contains(c.Id)).Select(c => c.Id).ToListAsync(cancellationToken);
        return existing.ToHashSet(StringComparer.Ordinal);
    }

    public async Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await PostgresLearningStore.DeleteItemAsync(db, id, db.Captures.Where(ScopeFilter(scope)).Where(c => c.Id == id), cancellationToken);
    }

    /// <summary>
    /// The owner-backfill (D98, docs/pipeline-contract.md "Owner backfill"): assigns the owner to items stored before ownership, at most <paramref name="max"/> per call.
    /// Two guards keep two concurrent backfills from overwriting each other's work. The <c>MATERIALIZED</c> CTE picks and locks the rows in one
    /// pass (<c>FOR UPDATE SKIP LOCKED</c>: a second backfill skips the locked rows and takes other rows; the fence makes the planner run the
    /// locking query exactly once, never per candidate row). The outer <c>owner_provider IS NULL</c> is then checked again on each row before the
    /// write, so a row that another backfill filled in between keeps its owner and is not counted twice.
    /// </summary>
    public async Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var assigned = await db.Database.SqlQuery<string>($"""
            WITH picked AS MATERIALIZED (SELECT id FROM captures WHERE owner_provider IS NULL LIMIT {max} FOR UPDATE SKIP LOCKED)
            UPDATE captures SET owner_provider = {owner.Provider}, owner_user_id = {owner.UserId}
            WHERE owner_provider IS NULL
              AND id IN (SELECT id FROM picked)
            RETURNING id AS "Value"
            """).ToListAsync(cancellationToken);
        return assigned.Count;
    }

    /// <summary>
    /// Reads tags, url and updatedAt of the tagged items in the scope and counts them in process, because the host rule (punycode, www.) is .NET code.
    /// Fine for one user's items.
    /// </summary>
    public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) =>
        ReadTagsAsync(scope, cancellationToken);

    private async Task<IReadOnlyList<TagSummary>> ReadTagsAsync(OwnerScope? scope, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var tagged = await (scope is { } owner ? db.Captures.Where(ScopeFilter(owner)) : db.Captures)
            .Where(c => c.Tags.Count > 0)
            .Select(c => new { c.Tags, c.Url, c.UpdatedAt, c.ReceivedAt })
            .ToListAsync(cancellationToken);
        return TagStatistics.Summarize(tagged.Select(c => (c.Tags, c.Url, c.UpdatedAt ?? c.ReceivedAt)));
    }

    /// <summary>
    /// Reads the row with a row lock, changes it and writes the columns that <paramref name="setters"/> names, in one transaction:
    /// a concurrent update waits for the commit. Null when no row has this id or the row is out of <paramref name="scope"/> (null: the worker path, unscoped).
    /// </summary>
    private async Task<CaptureItem?> UpdateRowAsync(
        string id,
        OwnerScope? scope,
        Func<CaptureItem, CaptureItem> change,
        Func<CaptureItem, Action<UpdateSettersBuilder<CaptureItem>>> setters,
        CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The owner filter stays inside the interpolated string, so every value goes in as a parameter (the scoped user write; null: the worker path).
        var locked = scope is { }
            ? db.Captures.FromSql($"SELECT * FROM captures WHERE id = {id} AND ((owner_provider = {scope.Owner.Provider} AND owner_user_id = {scope.Owner.UserId}) OR ({scope.IncludeUnowned} AND owner_provider IS NULL)) FOR UPDATE")
            : db.Captures.FromSql($"SELECT * FROM captures WHERE id = {id} FOR UPDATE");
        var rows = await locked.AsNoTracking().ToListAsync(cancellationToken);
        if (rows is not [var row])
        {
            return null;
        }

        var stored = change(row.WithV2Defaults());
        await db.Captures.Where(c => c.Id == id).ExecuteUpdateAsync(setters(stored), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return stored;
    }

    [GeneratedRegex(@"[\\%_]", RegexOptions.CultureInvariant)]
    private static partial Regex LikeEscape();
}
