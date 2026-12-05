using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>AccessTokenStore adapter: the access_tokens table (D68). It holds the hash of the secret, never the secret.</summary>
public sealed class PostgresAccessTokenStore(IDbContextFactory<SquirrelDbContext> contexts) : IAccessTokenStore
{
    public async Task CreateAsync(AccessToken token, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        db.AccessTokens.Add(token with
        {
            CreatedAt = token.CreatedAt.ToUniversalTime(),
            ExpiresAt = token.ExpiresAt.ToUniversalTime(),
            LastUsedAt = token.LastUsedAt?.ToUniversalTime(),
            RevokedAt = token.RevokedAt?.ToUniversalTime(),
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<AccessToken?> FindByHashAsync(string hash, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.AccessTokens.AsNoTracking().SingleOrDefaultAsync(t => t.Hash == hash, cancellationToken);
    }

    public async Task<IReadOnlyList<AccessToken>> ListAsync(string provider, string userId, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.AccessTokens.AsNoTracking().Where(t => t.Provider == provider && t.UserId == userId)
            .OrderByDescending(t => t.CreatedAt).ToListAsync(cancellationToken);
    }

    public async Task<bool> RevokeAsync(string provider, string userId, string id, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var revokedAt = at.ToUniversalTime();
        // One statement: the row must belong to the caller. coalesce keeps the first revocation time.
        return await db.Database.ExecuteSqlAsync($"""
            UPDATE access_tokens SET revoked_at = COALESCE(revoked_at, {revokedAt})
            WHERE id = {id} AND provider = {provider} AND user_id = {userId}
            """, cancellationToken) == 1;
    }

    public async Task TouchAsync(string id, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"UPDATE access_tokens SET last_used_at = {at.ToUniversalTime()} WHERE id = {id}", cancellationToken);
    }
}
