using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>CaptureStore adapter: PostgreSQL through EF Core. Same behavior as the Cosmos adapter; keyset paging on (captured_at, id).</summary>
public sealed class PostgresCaptureStore(IDbContextFactory<SquirrelDbContext> contexts) : ICaptureStore
{
    public async Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        // One atomic statement. A concurrent insert of the same id waits, then inserts nothing and returns no row.
        var steps = JsonSerializer.Serialize(item.Steps, SquirrelJson.Options);
        var inserted = await db.Database.SqlQuery<string>($"""
            INSERT INTO captures (id, schema_version, url, title, text, note, source_type, status, captured_at, received_at, client, summary, steps)
            VALUES ({item.Id}, {item.SchemaVersion}, {item.Url}, {item.Title}, {item.Text}, {item.Note}, {item.SourceType}, {item.Status},
                    {SquirrelDbContext.ToTimestamp(item.CapturedAt)}, {SquirrelDbContext.ToTimestamp(item.ReceivedAt)}, {item.Client}, {item.Summary}, {steps}::jsonb)
            ON CONFLICT (id) DO NOTHING
            RETURNING status AS "Value"
            """).ToListAsync(cancellationToken);
        if (inserted.Count == 1)
        {
            return new CreateResult(true, inserted[0]);
        }

        // A new statement sees the committed row of the other insert.
        var status = await db.Captures.Where(c => c.Id == item.Id).Select(c => c.Status).SingleAsync(cancellationToken);
        return new CreateResult(false, status);
    }

    public async Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var after = query.ContinuationToken is null ? null : KeysetToken.Decode(query.ContinuationToken);
        var captures = (after is null
            ? db.Captures
            : db.Captures.FromSql($"SELECT * FROM captures WHERE (captured_at, id) < ({after.CapturedAt.ToUniversalTime()}, {after.Id})")).AsNoTracking();

        if (query.Status is not null)
        {
            captures = captures.Where(c => c.Status == query.Status);
        }

        if (query.SourceType is not null)
        {
            captures = captures.Where(c => c.SourceType == query.SourceType);
        }

        var matches = await captures.OrderByDescending(c => c.CapturedAt).ThenByDescending(c => c.Id).Take(query.PageSize + 1).ToListAsync(cancellationToken);
        var page = matches.Take(query.PageSize).ToList();
        return new CapturePage(page, matches.Count > query.PageSize ? KeysetToken.Encode(page[^1]) : null);
    }
}
