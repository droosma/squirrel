using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>
/// A personal access token (D68). The secret is never stored: <see cref="Hash"/> is the lowercase hex SHA-256 of it.
/// Times are UTC instants.
/// </summary>
public sealed record AccessToken(
    string Id,
    string Provider,
    string UserId,
    string Name,
    string Hash,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastUsedAt = null,
    DateTimeOffset? RevokedAt = null);

/// <summary>Outbound port: personal access tokens (D68). The Azure target has none (D47).</summary>
public interface IAccessTokenStore
{
    /// <summary>Stores the token. Throws when the id or the hash exists.</summary>
    Task CreateAsync(AccessToken token, CancellationToken cancellationToken);

    /// <summary>The token with this hash (revoked and expired tokens too), or null.</summary>
    Task<AccessToken?> FindByHashAsync(string hash, CancellationToken cancellationToken);

    /// <summary>The tokens of one user, newest first (revoked and expired tokens too).</summary>
    Task<IReadOnlyList<AccessToken>> ListAsync(string provider, string userId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets <c>RevokedAt</c> of the token with this id when it belongs to this user. False when there is no such token for the user.
    /// A token that is already revoked keeps its first <c>RevokedAt</c> and gives true.
    /// </summary>
    Task<bool> RevokeAsync(string provider, string userId, string id, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Sets <c>LastUsedAt</c>. Does nothing when no token has this id.</summary>
    Task TouchAsync(string id, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>Creates and checks tokens. Format <c>sqp_</c> + 32 random bytes (base64url), expiry 90 days (D68).</summary>
public sealed class AccessTokenService(IAccessTokenStore store, TimeProvider time)
{
    public const string Prefix = "sqp_";

    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(90);

    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>Creates a token for the user. The secret is in the result only.</summary>
    public async Task<(AccessToken Token, string Secret)> CreateAsync(string provider, string userId, string name, CancellationToken cancellationToken)
    {
        var secret = Prefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        var token = new AccessToken(Guid.NewGuid().ToString("N"), provider, userId, name, Hash(secret), now, now + Lifetime);
        await store.CreateAsync(token, cancellationToken);
        return (token, secret);
    }

    /// <summary>The token for this secret and marks it used, or null when it is unknown, revoked or expired.</summary>
    public async Task<AccessToken?> AuthenticateAsync(string secret, CancellationToken cancellationToken)
    {
        if (!secret.StartsWith(Prefix, StringComparison.Ordinal) || await store.FindByHashAsync(Hash(secret), cancellationToken) is not { } token)
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (token.RevokedAt is not null || token.ExpiresAt <= now)
        {
            return null;
        }

        await store.TouchAsync(token.Id, now, cancellationToken);
        return token with { LastUsedAt = now };
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Body of POST /api/tokens.</summary>
public sealed record CreateTokenRequest(string? Name);

/// <summary>A token as GET /api/tokens lists it. It has no secret and no hash.</summary>
public sealed record TokenView(string Id, string Name, string CreatedAt, string ExpiresAt, string? LastUsedAt, string? RevokedAt)
{
    public static TokenView From(AccessToken token) => new(
        token.Id, token.Name, CaptureValidator.FormatTimestamp(token.CreatedAt), CaptureValidator.FormatTimestamp(token.ExpiresAt),
        token.LastUsedAt is { } used ? CaptureValidator.FormatTimestamp(used) : null,
        token.RevokedAt is { } revoked ? CaptureValidator.FormatTimestamp(revoked) : null);
}

/// <summary>The 201 body of POST /api/tokens: the one time the secret is shown.</summary>
public sealed record CreatedToken(string Id, string Name, string CreatedAt, string ExpiresAt, string Token);

/// <summary>
/// GET/POST/DELETE /api/tokens (docs/capture-contract.md, v6). Cookie session only: the host maps these routes under /api, which takes no bearer token.
/// Every read and write filters on the caller, so a user sees and changes only their own tokens.
/// </summary>
public sealed class TokenEndpoints(AccessTokenService tokens, IAccessTokenStore store, AllowList allowList, TimeProvider time, ILogger<TokenEndpoints> logger)
{
    public const int NameMax = 80;

    public async Task<EndpointResult> ListAsync(CallerIdentity? caller, CancellationToken cancellationToken)
    {
        if (Deny(caller) is { } denied)
        {
            return denied;
        }

        var list = await store.ListAsync(caller!.Provider, caller.UserId, cancellationToken);
        return new EndpointResult(200, new { tokens = list.Select(TokenView.From) });
    }

    public async Task<EndpointResult> PostAsync(CallerIdentity? caller, string body, CancellationToken cancellationToken)
    {
        if (Deny(caller) is { } denied)
        {
            return denied;
        }

        string? name;
        try
        {
            name = JsonSerializer.Deserialize<CreateTokenRequest>(body, SquirrelJson.Options)?.Name?.Trim();
        }
        catch (JsonException)
        {
            name = null;
        }

        if (string.IsNullOrEmpty(name) || name.Length > NameMax)
        {
            return new EndpointResult(400, new ErrorResponse("invalid-name", $"name must be 1 to {NameMax} characters."));
        }

        var (token, secret) = await tokens.CreateAsync(caller!.Provider, caller.UserId, name, cancellationToken);
        var view = TokenView.From(token);
        return new EndpointResult(201, new CreatedToken(view.Id, view.Name, view.CreatedAt, view.ExpiresAt, secret));
    }

    public async Task<EndpointResult> DeleteAsync(CallerIdentity? caller, string id, CancellationToken cancellationToken)
    {
        if (Deny(caller) is { } denied)
        {
            return denied;
        }

        return await store.RevokeAsync(caller!.Provider, caller.UserId, id, time.GetUtcNow(), cancellationToken)
            ? new EndpointResult(204, null)
            : new EndpointResult(404, new ErrorResponse("not-found", $"No token with id '{id}'."));
    }

    private EndpointResult? Deny(CallerIdentity? caller)
    {
        if (allowList.IsEmpty)
        {
            logger.LogWarning("Auth:AllowedUsers is empty, so every request is denied.");
        }

        return allowList.Check(caller) switch
        {
            Access.Allowed => null,
            Access.Forbidden => new EndpointResult(403, null),
            _ => new EndpointResult(401, null),
        };
    }
}
