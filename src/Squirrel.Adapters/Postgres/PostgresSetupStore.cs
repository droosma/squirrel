using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>SetupStore adapter: the one-row table setup_state (D124). Changes of one database are safe across processes.</summary>
public sealed class PostgresSetupStore(IDbContextFactory<SquirrelDbContext> factory, TimeProvider time) : ISetupStore
{
    public async Task<string> NewKeyAsync(TimeSpan lifetime, CancellationToken ct)
    {
        var key = SetupKey.New();
        var hash = SetupKey.Hash(key);
        var expiresAt = time.GetUtcNow().ToUniversalTime() + lifetime;
        var epoch = Guid.NewGuid().ToString("N");
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO setup_state (id, key_hash, key_expires_at, epoch, reopened)
            VALUES (1, {hash}, {expiresAt}, {epoch}, TRUE)
            ON CONFLICT (id) DO UPDATE SET key_hash = excluded.key_hash, key_expires_at = excluded.key_expires_at,
                epoch = excluded.epoch, reopened = TRUE
            """, ct);
        return key;
    }

    public async Task<(KeyResult Result, string? Epoch)> UnlockAsync(string key, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The row stays locked until the commit, so a second unlock waits and then sees no hash. The hash is compared here, in constant time.
        var row = (await db.SetupStates.FromSql($"SELECT * FROM setup_state WHERE id = 1 FOR UPDATE").AsNoTracking().ToListAsync(ct)).SingleOrDefault();
        var result = SetupKey.Judge(key, row?.KeyHash, row?.KeyExpiresAt, time.GetUtcNow());
        if (result != KeyResult.Ok)
        {
            return (result, null);
        }

        await db.Database.ExecuteSqlAsync($"UPDATE setup_state SET key_hash = NULL, key_expires_at = NULL WHERE id = 1", ct);
        await transaction.CommitAsync(ct);
        return (result, row!.Epoch);
    }

    public async Task<SetupState> GetAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.SetupStates.AsNoTracking().SingleOrDefaultAsync(ct);
        return new SetupState(row?.Reopened ?? false, row?.Epoch, row?.CompletedAt);
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO setup_state (id, reopened, completed_at) VALUES (1, FALSE, {now})
            ON CONFLICT (id) DO UPDATE SET key_hash = NULL, key_expires_at = NULL, reopened = FALSE, completed_at = excluded.completed_at
            """, ct);
    }
}
