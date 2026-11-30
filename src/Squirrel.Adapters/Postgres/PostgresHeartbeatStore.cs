using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>HeartbeatStore adapter: the worker_heartbeats table, one row per worker (D37, BUG-8).</summary>
public sealed class PostgresHeartbeatStore(IDbContextFactory<SquirrelDbContext> contexts) : IHeartbeatStore
{
    public async Task BeatAsync(string worker, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO worker_heartbeats (worker, beat_at) VALUES ({worker}, {at.ToUniversalTime()})
            ON CONFLICT (worker) DO UPDATE SET beat_at = excluded.beat_at
            """, cancellationToken);
    }

    public async Task<DateTimeOffset?> LastBeatAsync(string worker, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.WorkerHeartbeats.Where(h => h.Worker == worker).Select(h => (DateTimeOffset?)h.BeatAt).SingleOrDefaultAsync(cancellationToken);
    }
}
