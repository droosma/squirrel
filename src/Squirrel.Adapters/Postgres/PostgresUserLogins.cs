using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>UserLogins adapter: the user_logins table (D1030). Changes of one database are safe across processes.</summary>
public sealed class PostgresUserLogins(IDbContextFactory<SquirrelDbContext> factory, TimeProvider time) : IUserLogins
{
    public Task<UserLogin?> FindAsync(string provider, string loginId, IReadOnlySet<string> on, CancellationToken ct) =>
        RunAsync(rules => rules.Find(provider, loginId, on), ct);

    public Task<UserLogin?> StoredAsync(string provider, string loginId, CancellationToken ct) =>
        RunAsync(rules => rules.Stored(provider, loginId), ct);

    public Task<IReadOnlyList<UserLogin>> AllAsync(IReadOnlySet<string> on, CancellationToken ct) =>
        RunAsync(rules => rules.All(on), ct);

    public Task SetNameAsync(string provider, string loginId, string name, CancellationToken ct) =>
        RunAsync(rules => rules.SetName(provider, loginId, name), ct);

    public Task<IReadOnlyList<UserLogin>> ListAsync(ItemOwner user, IReadOnlySet<string> on, CancellationToken ct) =>
        RunAsync(rules => rules.List(user, on), ct);

    public Task<LoginChange> AddAsync(UserLogin login, CancellationToken ct) =>
        RunAsync(rules => rules.Add(login with { AddedAt = login.AddedAt.ToUniversalTime() }), ct);

    public Task<LoginChange> RemoveAsync(ItemOwner user, string provider, IReadOnlySet<string> on, CancellationToken ct) =>
        RunAsync(rules => rules.Remove(user, provider, on, time.GetUtcNow().ToUniversalTime()), ct);

    /// <summary>The lock of the users, until the transaction ends. Every change of logins takes it, and so does a delete of a user.</summary>
    internal static Task LockUsersAsync(SquirrelDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext('squirrel.users'))", ct);

    // ponytail: reads both tables whole and lets one call run at a time. An instance has a handful of users; filter by key when it has many.
    private async Task<T> RunAsync<T>(Func<LoginRules, T> operation, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var result = await ApplyAsync(db, operation, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    /// <summary>Runs <paramref name="operation"/> and stores its changes, in the transaction of <paramref name="db"/>.</summary>
    internal static async Task<T> ApplyAsync<T>(SquirrelDbContext db, Func<LoginRules, T> operation, CancellationToken ct)
    {
        await LockUsersAsync(db, ct);
        var rows = (await db.UserLogins.AsNoTracking().ToListAsync(ct)).ToDictionary(r => r.Key);
        var users = (await db.Users.AsNoTracking().ToListAsync(ct)).ToDictionary(u => new ItemOwner(u.Provider, u.UserId));
        var rules = new LoginRules(users, rows);
        var result = operation(rules);
        // All deletes before the inserts: a row can take the place that another one leaves in the unique index.
        foreach (var (provider, loginId) in rules.Changed)
        {
            await db.UserLogins.Where(l => l.Provider == provider && l.LoginId == loginId).ExecuteDeleteAsync(ct);
        }

        // The removed rows first, for the same reason.
        foreach (var row in rules.Changed.Where(rows.ContainsKey).Select(k => rows[k]).OrderBy(r => r.RemovedAt is null))
        {
            db.UserLogins.Add(row);
            await db.SaveChangesAsync(ct);
        }

        return result;
    }
}
