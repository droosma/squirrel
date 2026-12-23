using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>HeartbeatStore adapter: the worker_heartbeats table, one row per worker (D37, BUG-8).</summary>
public sealed class PostgresHeartbeatStore(IDbContextFactory<SquirrelDbContext> contexts) : IHeartbeatStore
{
    public async Task BeatAsync(string worker, Heartbeat beat, CancellationToken cancellationToken)
    {
        var state = beat.Media?.State.ToString().ToLowerInvariant();
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO worker_heartbeats (worker, beat_at, media_state, media_reason)
            VALUES ({worker}, {beat.At.ToUniversalTime()}, {state}, {beat.Media?.Reason})
            ON CONFLICT (worker) DO UPDATE SET beat_at = excluded.beat_at, media_state = excluded.media_state, media_reason = excluded.media_reason
            """, cancellationToken);
    }

    public async Task<Heartbeat?> LastBeatAsync(string worker, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        if (await db.WorkerHeartbeats.AsNoTracking().SingleOrDefaultAsync(h => h.Worker == worker, cancellationToken) is not { } row)
        {
            return null;
        }

        // A state of a newer release is not known here.
        return new Heartbeat(row.BeatAt, Enum.TryParse<MediaState>(row.MediaState, ignoreCase: true, out var media)
            ? new MediaStatus(media, row.MediaReason)
            : null);
    }
}
