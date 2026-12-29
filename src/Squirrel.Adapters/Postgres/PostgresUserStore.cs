using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>UserStore adapter: the users table (D113). Changes of one database are safe across processes.</summary>
public sealed class PostgresUserStore(IDbContextFactory<SquirrelDbContext> factory) : IUserStore
{
    public async Task<IReadOnlyList<AppUser>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var users = await db.Users.AsNoTracking().ToListAsync(cancellationToken);
        // Sorted here: the order of the port is ordinal, the order of the database depends on its collation.
        return users.OrderBy(u => u.CreatedAt)
            .ThenBy(u => u.Provider, StringComparer.Ordinal)
            .ThenBy(u => u.UserId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<int> SeedAsync(IReadOnlyList<AppUser> users, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // An empty table has no row to lock. This lock lets one seed at a time see it, and holds back inserts.
        await db.Database.ExecuteSqlAsync($"LOCK TABLE users IN SHARE ROW EXCLUSIVE MODE", cancellationToken);
        if (await db.Users.AnyAsync(cancellationToken))
        {
            return 0;
        }

        db.Users.AddRange(users.DistinctBy(u => (u.Provider, u.UserId)).Select(Utc));
        var stored = await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return stored;
    }

    public async Task<bool> AddAsync(AppUser user, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var row = Utc(user);
        if (row.Status == UserStatus.Requested)
        {
            // The lock of every change of logins: the account cannot become a login between this check and the insert.
            await PostgresUserLogins.LockUsersAsync(db, cancellationToken);
            if (await db.UserLogins.AnyAsync(l => l.Provider == row.Provider && l.LoginId == row.UserId
                && (l.UserProvider != row.Provider || l.UserId != row.UserId)
                && db.Users.Any(u => u.Provider == l.UserProvider && u.UserId == l.UserId), cancellationToken))
            {
                return false;
            }
        }

        var added = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO users (provider, user_id, login, name, role, status, created_at)
            VALUES ({row.Provider}, {row.UserId}, {row.Login}, {row.Name}, {Text(row.Role)}, {Text(row.Status)}, {row.CreatedAt})
            ON CONFLICT (provider, user_id) DO NOTHING
            """, cancellationToken) == 1;
        if (!added && user.Status == UserStatus.Active)
        {
            await db.Users
                .Where(u => u.Provider == user.Provider && u.UserId == user.UserId && (u.Status == UserStatus.Requested || u.Status == UserStatus.Declined))
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.Status, UserStatus.Active), cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return added;
    }

    public async Task FillLoginAsync(string provider, string userId, string login, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Users
            .Where(u => u.Provider == provider && u.UserId == userId && (u.Login == null || u.Login == ""))
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.Login, login), cancellationToken);
    }

    public Task<UserChange> SetRoleAsync(string provider, string userId, UserRole role, CancellationToken cancellationToken) =>
        ChangeAsync(provider, userId, user => user with { Role = role }, cancellationToken);

    public Task<UserChange> SetStatusAsync(string provider, string userId, UserStatus status, CancellationToken cancellationToken) =>
        ChangeAsync(provider, userId, user => user with { Status = status }, cancellationToken);

    public Task<UserChange> DeleteAsync(string provider, string userId, CancellationToken cancellationToken) =>
        ChangeAsync(provider, userId, _ => null, cancellationToken);

    public async Task<bool> DeleteRequestedAsync(string provider, string userId, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await PostgresUserLogins.LockUsersAsync(db, cancellationToken);
        if (await db.Users.Where(u => u.Provider == provider && u.UserId == userId && u.Status == UserStatus.Requested)
            .ExecuteDeleteAsync(cancellationToken) == 0)
        {
            return false;
        }

        await db.UserLogins.Where(l => l.UserProvider == provider && l.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>The stored text of a role or status (D113).</summary>
    internal static string Text<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static AppUser Utc(AppUser user) => user with { CreatedAt = user.CreatedAt.ToUniversalTime() };

    /// <summary>Applies <paramref name="change"/> (null: delete) unless it removes the last admin (D114).</summary>
    private async Task<UserChange> ChangeAsync(string provider, string userId, Func<AppUser, AppUser?> change, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Before the row locks: a change of the logins must not add one to a user that is being deleted.
        await PostgresUserLogins.LockUsersAsync(db, cancellationToken);
        // Locks the admins and the user in one statement, in key order, so two changes cannot deadlock. Only locked
        // rows are counted: a second change waits here and then reads what the first one wrote.
        var locked = await db.Users.FromSql($"""
            SELECT * FROM users WHERE (role = 'admin' AND status = 'active') OR (provider = {provider} AND user_id = {userId})
            ORDER BY provider, user_id
            FOR UPDATE
            """).AsNoTracking().ToListAsync(cancellationToken);
        var user = locked.SingleOrDefault(u => u.Provider == provider && u.UserId == userId);
        if (user is null)
        {
            return UserChange.NotFound;
        }

        var changed = change(user);
        if (user.IsAdmin && changed is not { IsAdmin: true } && locked.Count(u => u.IsAdmin) == 1)
        {
            return UserChange.LastAdmin;
        }

        var row = db.Users.Where(u => u.Provider == provider && u.UserId == userId);
        if (changed is null)
        {
            await row.ExecuteDeleteAsync(cancellationToken);
            await db.UserLogins.Where(l => l.UserProvider == provider && l.UserId == userId).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            await row.ExecuteUpdateAsync(set => set.SetProperty(u => u.Role, changed.Role).SetProperty(u => u.Status, changed.Status), cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return UserChange.Done;
    }
}
