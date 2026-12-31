using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>StepStore adapter: the capture_steps table (D51). Rows are only added. Its foreign key to captures deletes them with the item.</summary>
public sealed class PostgresStepStore(IDbContextFactory<SquirrelDbContext> contexts) : IStepStore
{
    public async Task<bool> AddAsync(string itemId, CaptureStep step, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var result = step.Result is { } json ? json.GetRawText() : null;
        try
        {
            return await db.Database.ExecuteSqlAsync($"""
                INSERT INTO capture_steps (item_id, run_id, step, handler, version, config_hash, status, started_at, finished_at, result, error)
                SELECT {itemId}, {step.RunId}, {step.Step}, {step.Handler}, {step.Version}, {step.ConfigHash}, {step.Status},
                       {Timestamp(step.StartedAt)}, {Timestamp(step.FinishedAt)}, {result}::json, {step.Error}
                WHERE EXISTS (SELECT 1 FROM captures WHERE id = {itemId})
                """, cancellationToken) == 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The item was deleted between the check and the insert.
            return false;
        }
    }

    public async Task<bool> AddIfCountAsync(string itemId, CaptureStep step, int count, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = step.Result is { } json ? json.GetRawText() : null;
        // The row lock makes writers take turns: the second one counts after the first one committed. A delete of the item waits too.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM captures WHERE id = {itemId} FOR NO KEY UPDATE", cancellationToken);
        var added = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO capture_steps (item_id, run_id, step, handler, version, config_hash, status, started_at, finished_at, result, error)
            SELECT {itemId}, {step.RunId}, {step.Step}, {step.Handler}, {step.Version}, {step.ConfigHash}, {step.Status},
                   {Timestamp(step.StartedAt)}, {Timestamp(step.FinishedAt)}, {result}::json, {step.Error}
            WHERE EXISTS (SELECT 1 FROM captures WHERE id = {itemId})
              AND (SELECT count(*) FROM capture_steps WHERE item_id = {itemId} AND step = {step.Step}) = {count}
            """, cancellationToken) == 1;
        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    public async Task<IReadOnlyList<string>> ListItemIdsAsync(string step, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.CaptureSteps.AsNoTracking().Where(s => s.Step == step).Select(s => s.ItemId).Distinct().ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CaptureStep>> ListAsync(string itemId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.CaptureSteps.AsNoTracking().Where(s => s.ItemId == itemId).OrderBy(s => s.Id).ToListAsync(cancellationToken);
        return rows.Select(r => new CaptureStep(
            r.Step, r.Handler, r.Version, r.Status, Format(r.StartedAt), Format(r.FinishedAt),
            r.Result is null ? null : JsonSerializer.Deserialize<JsonElement>(r.Result), r.Error, r.RunId, r.ConfigHash)).ToList();
    }

    public async Task<IReadOnlyDictionary<string, CaptureStep>> LatestStepsAsync(IReadOnlyCollection<string> itemIds, string step, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var ids = itemIds.ToArray();
        var rows = await db.CaptureSteps.FromSql($"""
            SELECT DISTINCT ON (item_id) * FROM capture_steps
            WHERE step = {step} AND item_id = ANY({ids})
            ORDER BY item_id, id DESC
            """).AsNoTracking().ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.ItemId, r => new CaptureStep(
            r.Step, r.Handler, r.Version, r.Status, Format(r.StartedAt), Format(r.FinishedAt),
            r.Result is null ? null : JsonSerializer.Deserialize<JsonElement>(r.Result), r.Error, r.RunId, r.ConfigHash));
    }

    public async Task<IReadOnlyDictionary<string, CaptureStep>> LatestProblemStepsAsync(IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var ids = itemIds.ToArray();
        var rows = await db.CaptureSteps.FromSql($"""
            SELECT DISTINCT ON (item_id) * FROM capture_steps
            WHERE status <> 'done' AND item_id = ANY({ids})
            ORDER BY item_id, id DESC
            """).AsNoTracking().ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.ItemId, r => new CaptureStep(
            r.Step, r.Handler, r.Version, r.Status, Format(r.StartedAt), Format(r.FinishedAt),
            r.Result is null ? null : JsonSerializer.Deserialize<JsonElement>(r.Result), r.Error, r.RunId, r.ConfigHash));
    }

    private static DateTimeOffset? Timestamp(string? value) => value is null ? null : SquirrelDbContext.ToTimestamp(value);

    private static string? Format(DateTimeOffset? value) => value is { } v ? CaptureValidator.FormatTimestamp(v) : null;
}
