using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>
/// ProcessingQueue adapter: the queue_jobs table with leases (D29). A claim is one short statement (FOR UPDATE SKIP LOCKED):
/// it sets visible_at = now() + lease, adds one attempt and commits. No lock is held while the work runs.
/// Lanes and kinds are columns (null = default lane, pipeline run).
/// </summary>
public sealed class PostgresProcessingQueue(IDbContextFactory<SquirrelDbContext> contexts) : IProcessingQueue, IJobQueries
{
    public async Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO queue_jobs (item_id, reason, from_step, kind, lane, attempts)
            VALUES ({message.ItemId}, {message.Reason}, {message.FromStep}, {message.Kind}, {message.Lane}, 0)
            """, cancellationToken);
    }

    public async Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var token = Guid.NewGuid();
        var claimed = await db.QueueJobs.FromSql($"""
            UPDATE queue_jobs SET attempts = attempts + 1, visible_at = now() + {lease}, lease_token = {token}
            WHERE id = (SELECT id FROM queue_jobs WHERE poisoned_at IS NULL AND visible_at <= now() AND lane IS NOT DISTINCT FROM {lane}
                        ORDER BY visible_at, id LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).AsNoTracking().ToListAsync(cancellationToken);
        return claimed is [var job]
            ? new QueueJob(job.Id.ToString(CultureInfo.InvariantCulture), new ProcessingMessage(job.ItemId, job.Reason, job.FromStep, job.Kind, job.Lane), job.Attempts, token.ToString())
            : null;
    }

    public async Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) =>
        await WithLease(job, cancellationToken, (db, id, token) => db.Database.ExecuteSqlAsync(
            $"UPDATE queue_jobs SET visible_at = now() + {lease} WHERE id = {id} AND lease_token = {token}", cancellationToken)) ? job : null;

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) =>
        WithLease(job, cancellationToken, (db, id, token) => db.Database.ExecuteSqlAsync(
            $"DELETE FROM queue_jobs WHERE id = {id} AND lease_token = {token}", cancellationToken));

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        WithLease(job, cancellationToken, (db, id, token) => db.Database.ExecuteSqlAsync(
            $"UPDATE queue_jobs SET visible_at = now() + {delay}, lease_token = NULL WHERE id = {id} AND lease_token = {token}", cancellationToken));

    public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        WithLease(job, cancellationToken, (db, id, token) => db.Database.ExecuteSqlAsync(
            $"UPDATE queue_jobs SET visible_at = now() + {delay}, lease_token = NULL, attempts = attempts - 1 WHERE id = {id} AND lease_token = {token}", cancellationToken));

    public async Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return !await db.QueueJobs.AnyAsync(j => j.PoisonedAt == null && lanes.Contains(j.Lane), cancellationToken);
    }

    public async Task<bool> HasWaitingAsync(string kind, string itemId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.QueueJobs.AnyAsync(j => j.PoisonedAt == null && (j.LeaseToken == null || j.VisibleAt <= DateTimeOffset.UtcNow) && j.Kind == kind && j.ItemId == itemId, cancellationToken);
    }

    public async Task<bool> IsEmptyExceptAsync(IReadOnlyList<string?> lanes, IReadOnlyCollection<string> exceptKinds, CancellationToken cancellationToken)
    {
        var excluded = exceptKinds.ToArray();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return !await db.QueueJobs.AnyAsync(j => j.PoisonedAt == null && lanes.Contains(j.Lane) && (j.Kind == null || !excluded.Contains(j.Kind)), cancellationToken);
    }

    public async Task<int> CountDueOrLeasedAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.QueueJobs.CountAsync(j => j.PoisonedAt == null && lanes.Contains(j.Lane) && (j.LeaseToken != null || j.VisibleAt <= DateTimeOffset.UtcNow), cancellationToken);
    }

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) =>
        WithLease(job, cancellationToken, (db, id, token) => db.Database.ExecuteSqlAsync(
            $"UPDATE queue_jobs SET poisoned_at = now(), lease_token = NULL WHERE id = {id} AND lease_token = {token}", cancellationToken));

    /// <summary>Runs a statement that matches the job's row only while the lease token is the same. True when it changed one row.</summary>
    private async Task<bool> WithLease(QueueJob job, CancellationToken cancellationToken, Func<SquirrelDbContext, long, Guid, Task<int>> statement)
    {
        if (!long.TryParse(job.Id, out var id) || !Guid.TryParse(job.LeaseToken, out var token))
        {
            return false;
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await statement(db, id, token) == 1;
    }
}
