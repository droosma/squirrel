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
            INSERT INTO worker_heartbeats (worker, beat_at, media_state, media_reason, claude_token_set, media_enabled_set, speech_endpoint_set, speech_key_set, backfill_left, backfill_wait, backfill_wait_until)
            VALUES ({worker}, {beat.At.ToUniversalTime()}, {state}, {beat.Media?.Reason},
                {beat.Server?.ClaudeToken}, {beat.Server?.MediaEnabled}, {beat.Server?.SpeechEndpoint}, {beat.Server?.SpeechKey}, {beat.BackfillLeft},
                {beat.BackfillWait?.For}, {beat.BackfillWait?.Until?.ToUniversalTime()})
            ON CONFLICT (worker) DO UPDATE SET beat_at = excluded.beat_at, media_state = excluded.media_state, media_reason = excluded.media_reason,
                claude_token_set = excluded.claude_token_set, media_enabled_set = excluded.media_enabled_set,
                speech_endpoint_set = excluded.speech_endpoint_set, speech_key_set = excluded.speech_key_set, backfill_left = excluded.backfill_left,
                backfill_wait = excluded.backfill_wait, backfill_wait_until = excluded.backfill_wait_until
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
        var server = new ServerSettings(row.ClaudeTokenSet, row.MediaEnabledSet, row.SpeechEndpointSet, row.SpeechKeySet);
        return new Heartbeat(
            row.BeatAt,
            Enum.TryParse<MediaState>(row.MediaState, ignoreCase: true, out var media) ? new MediaStatus(media, row.MediaReason) : null,
            server == new ServerSettings(null, null, null, null) ? null : server,
            row.BackfillLeft,
            row.BackfillWait is null ? null : new BackfillWait(row.BackfillWait, row.BackfillWaitUntil));
    }
}
