using System.Data;
using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>SettingsStore adapter: the tables instance_settings and instance_settings_version (D118). Changes of one database are safe across processes.</summary>
public sealed class PostgresSettingsStore(IDbContextFactory<SquirrelDbContext> factory) : ISettingsStore
{
    public async Task<(long Version, IReadOnlyList<StoredSetting> Settings)> ReadAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // One snapshot, so the version and the settings are from the same moment.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var version = await db.SettingsVersions.Select(v => v.Version).SingleOrDefaultAsync(ct);
        var rows = await db.InstanceSettings.AsNoTracking().ToListAsync(ct);
        // Sorted here: the order of the port is ordinal, the order of the database depends on its collation.
        return (version, rows.OrderBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => new StoredSetting(r.Name, r.Data, r.Last4, r.UpdatedAt))
            .ToList());
    }

    public async Task<long> WriteAsync(IReadOnlyDictionary<string, StoredSetting?> changes, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // First: it locks the version row until the commit, so writes run one at a time.
        var version = await NextVersionAsync(db, ct);
        foreach (var (name, setting) in changes)
        {
            if (setting is null)
            {
                await db.InstanceSettings.Where(r => r.Name == name).ExecuteDeleteAsync(ct);
            }
            else
            {
                await UpsertAsync(db, name, setting, ct);
            }
        }

        await transaction.CommitAsync(ct);
        return version;
    }

    /// <summary>Locks the version row until the commit of the transaction, so no write runs meanwhile. The version stays.</summary>
    internal static Task LockVersionAsync(SquirrelDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO instance_settings_version (id, version) VALUES (1, 0)
            ON CONFLICT (id) DO UPDATE SET version = instance_settings_version.version
            """, ct);

    /// <summary>Raises the version, which the first write creates, and locks its row until the commit of the transaction.</summary>
    internal static async Task<long> NextVersionAsync(SquirrelDbContext db, CancellationToken ct) =>
        (await db.Database.SqlQuery<long>($"""
            INSERT INTO instance_settings_version (id, version) VALUES (1, 1)
            ON CONFLICT (id) DO UPDATE SET version = instance_settings_version.version + 1
            RETURNING version AS "Value"
            """).ToListAsync(ct)).Single();

    internal static Task UpsertAsync(SquirrelDbContext db, string name, StoredSetting setting, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO instance_settings (name, data, last4, updated_at)
            VALUES ({name}, {setting.Data}, {setting.Last4}, {setting.UpdatedAt.ToUniversalTime()})
            ON CONFLICT (name) DO UPDATE SET data = excluded.data, last4 = excluded.last4, updated_at = excluded.updated_at
            """, ct);
}
