using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>
/// The logged-in user as the host gives it to the endpoint code (docs/capture-contract.md, "Identity").
/// <paramref name="UserId"/> is the immutable id. <paramref name="DisplayName"/> is for display only.
/// </summary>
public sealed record CallerIdentity(string Provider, string UserId, string? DisplayName);

public enum Access
{
    /// <summary>No identity: respond 401.</summary>
    Unauthenticated,

    /// <summary>Logged in, but not on the allow-list (or the list is empty): respond 403.</summary>
    Forbidden,

    /// <summary>Logged in and on the allow-list.</summary>
    Allowed,
}

/// <summary>
/// The users who may use the API, from the setting Auth:AllowedUsers: comma-separated <c>provider:userId</c> entries,
/// for example <c>github:12345678</c>. The user id is the text after the first colon. Entries without a provider or a user id are ignored.
/// </summary>
public sealed class AllowList
{
    private readonly HashSet<(string Provider, string UserId)> entries;

    private AllowList(HashSet<(string, string)> entries) => this.entries = entries;

    public bool IsEmpty => entries.Count == 0;

    public static AllowList Parse(string? setting)
    {
        var entries = new HashSet<(string, string)>();
        foreach (var entry in setting?.Split(',') ?? [])
        {
            if (entry.Split(':', 2, StringSplitOptions.TrimEntries) is [{ Length: > 0 } provider, { Length: > 0 } userId])
            {
                entries.Add((provider, userId));
            }
        }

        return new AllowList(entries);
    }

    /// <summary>The provider and the user id must match exactly (ordinal, case-sensitive). Ids are opaque.</summary>
    public Access Check(CallerIdentity? caller) =>
        caller is null ? Access.Unauthenticated
        : entries.Contains((caller.Provider, caller.UserId)) ? Access.Allowed
        : Access.Forbidden;

    /// <summary>Returns 401 or 403 without a body, or null when the caller is on the allow-list.</summary>
    public EndpointResult? Deny(CallerIdentity? caller, ILogger logger)
    {
        if (IsEmpty)
        {
            logger.LogWarning("Auth:AllowedUsers is empty, so every request is denied.");
        }

        return Check(caller) switch
        {
            Access.Allowed => null,
            Access.Forbidden => new EndpointResult(403, null),
            _ => new EndpointResult(401, null),
        };
    }
}
