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

    /// <summary>Logged in, but without access under the host's <see cref="IAccessPolicy"/>: respond 403.</summary>
    Forbidden,

    /// <summary>Logged in and with access.</summary>
    Allowed,
}

/// <summary>Who may use the API. The endpoints ask this; the host chooses the implementation.</summary>
public interface IAccessPolicy
{
    Access Check(CallerIdentity? caller);

    bool IsAdmin(CallerIdentity? caller);
}

public static class AccessPolicyExtensions
{
    /// <summary>Returns 401 or 403 without a body, or null when the caller is allowed.</summary>
    public static EndpointResult? Deny(this IAccessPolicy policy, CallerIdentity? caller, ILogger logger)
    {
        if (policy is AllowList { IsEmpty: true })
        {
            logger.LogWarning("Auth:AllowedUsers is empty, so every request is denied.");
        }

        return policy.Check(caller) switch
        {
            Access.Allowed => null,
            Access.Forbidden => new EndpointResult(403, null),
            _ => new EndpointResult(401, null),
        };
    }
}

/// <summary>
/// The users who may use the API, from the setting Auth:AllowedUsers: comma-separated <c>provider:userId</c> entries,
/// for example <c>github:12345678</c>. The user id is the text after the first colon. Entries without a provider or a user id are ignored.
/// </summary>
public sealed class AllowList : IAccessPolicy
{
    private readonly HashSet<(string Provider, string UserId)> entries;

    private AllowList(IReadOnlyList<ItemOwner> ordered)
    {
        Entries = ordered;
        entries = [.. ordered.Select(e => (e.Provider, e.UserId))];
    }

    public bool IsEmpty => entries.Count == 0;

    /// <summary>The entries in the order of the setting, each once.</summary>
    public IReadOnlyList<ItemOwner> Entries { get; }

    public static AllowList Parse(string? setting)
    {
        var entries = new List<ItemOwner>();
        foreach (var entry in setting?.Split(',') ?? [])
        {
            if (entry.Split(':', 2, StringSplitOptions.TrimEntries) is [{ Length: > 0 } provider, { Length: > 0 } userId])
            {
                entries.Add(new ItemOwner(provider, userId));
            }
        }

        return new AllowList([.. entries.Distinct()]);
    }

    /// <summary>The provider and the user id must match exactly (ordinal, case-sensitive). Ids are opaque.</summary>
    public Access Check(CallerIdentity? caller) =>
        caller is null ? Access.Unauthenticated
        : entries.Contains((caller.Provider, caller.UserId)) ? Access.Allowed
        : Access.Forbidden;

    /// <summary>The setting names no administrators.</summary>
    public bool IsAdmin(CallerIdentity? caller) => false;
}
