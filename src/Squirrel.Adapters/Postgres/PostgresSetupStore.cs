using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>SetupStore adapter: the one-row table setup_state (D124); a claim also writes users and instance_settings (D127). Changes of one database are safe across processes.</summary>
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

    public async Task<ItemOwner?> ClaimAsync(string epoch, AppUser account, IReadOnlySet<string> on,
        Func<ItemOwner, StoredSetting?, StoredSetting?> instanceOwner, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The row stays locked until the commit, so a second claim waits and then sees that setup is completed.
        var row = (await db.SetupStates.FromSql($"SELECT * FROM setup_state WHERE id = 1 FOR UPDATE").AsNoTracking().ToListAsync(ct)).SingleOrDefault();
        if (row?.Epoch != epoch
            || (!row.Reopened && await db.Users.AnyAsync(u => u.Role == UserRole.Admin && u.Status == UserStatus.Active, ct)))
        {
            return null;
        }

        var user = await PostgresUserLogins.ApplyAsync(db,
            rules => rules.Restore(account.Provider, account.UserId, on, time.GetUtcNow().ToUniversalTime())?.User, ct)
            ?? new ItemOwner(account.Provider, account.UserId);
        var admin = account with { Provider = user.Provider, UserId = user.UserId };
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO users (provider, user_id, login, name, role, status, created_at)
            VALUES ({admin.Provider}, {admin.UserId}, {admin.Login}, {admin.Name}, {PostgresUserStore.Text(UserRole.Admin)},
                {PostgresUserStore.Text(UserStatus.Active)}, {admin.CreatedAt.ToUniversalTime()})
            ON CONFLICT (provider, user_id) DO UPDATE SET role = excluded.role, status = excluded.status
            """, ct);

        await PostgresSettingsStore.LockVersionAsync(db, ct);
        var stored = await db.InstanceSettings.AsNoTracking().SingleOrDefaultAsync(r => r.Name == SettingsCatalogue.InstanceOwner, ct);
        if (instanceOwner(user, stored is null ? null : new StoredSetting(stored.Name, stored.Data, stored.Last4, stored.UpdatedAt)) is { } setting)
        {
            await PostgresSettingsStore.NextVersionAsync(db, ct);
            await PostgresSettingsStore.UpsertAsync(db, SettingsCatalogue.InstanceOwner, setting, ct);
        }

        var now = time.GetUtcNow().ToUniversalTime();
        var next = Guid.NewGuid().ToString("N");
        await db.Database.ExecuteSqlAsync($"UPDATE setup_state SET key_hash = NULL, key_expires_at = NULL, epoch = {next}, reopened = FALSE, completed_at = {now} WHERE id = 1", ct);
        await transaction.CommitAsync(ct);
        return user;
    }
}
