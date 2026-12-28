namespace Squirrel.Core;

/// <summary>
/// The owner of an item: the (provider, userId) of the user who captured it (DESIGN.md D97).
/// The setting form is "provider:userId", the same format as the allow-list entries (D99). The ids are
/// immutable (D35): never a name or an email.
/// </summary>
public readonly record struct ItemOwner(string Provider, string UserId)
{
    /// <summary>
    /// Parses the setting form "provider:userId"; the user id is the text after the first colon, as in the
    /// allow-list. Null when the value is null, empty or malformed (no provider or no user id).
    /// </summary>
    public static ItemOwner? Parse(string? value) =>
        value?.Split(':', 2, StringSplitOptions.TrimEntries) is [{ Length: > 0 } provider, { Length: > 0 } userId]
            ? new ItemOwner(provider, userId)
            : null;
}

/// <summary>
/// Whose items a read shows (D97): the items of <see cref="Owner"/>, and, when <see cref="IncludeUnowned"/> is
/// true, also the items stored before ownership with no owner (D98). Only the instance owner's scope includes them.
/// </summary>
/// <remarks>
/// A worker path that reads across items (the sweep, the summary prompt, the knowledge counts) does not take a scope:
/// the store's unscoped list read answers every item, whatever its owner. A scope always names one owner, so it can never stand for
/// "every item": an owner with empty ids matches no item (D35, D99). The live socket is no such path: it reads its pages with the scope of
/// its caller (docs/capture-contract.md "Live updates", v8), so it never reports another user's item.
/// </remarks>
public sealed record OwnerScope(ItemOwner Owner, bool IncludeUnowned);

/// <summary>
/// Who the instance owner is (D99): the setting Auth:Owner ("provider:userId"), falling back to
/// Knowledge:Owner. One rule for the web host, the Functions host and the worker; the store does not decide.
/// The setting names a login, and the instance owner is the user that it stands for (capture contract v29,
/// "The instance owner"). A host with user logins keeps that user current with <see cref="FollowAsync"/>.
/// </summary>
public sealed class OwnerPolicy(ItemOwner? instanceOwner)
{
    /// <summary>The time between two reads of the user that the setting stands for.</summary>
    public static readonly TimeSpan FollowInterval = TimeSpan.FromSeconds(5);

    private sealed record State(ItemOwner? Setting, ItemOwner? User);

    private volatile State current = new(instanceOwner, instanceOwner);

    /// <summary>The login that the setting names.</summary>
    public ItemOwner? Setting => current.Setting;

    /// <summary>The instance owner, or null when neither setting is set: then items with no owner are visible to nobody (D98).</summary>
    public ItemOwner? InstanceOwner => current.User;

    /// <summary>The first admin of this server became the instance owner (D127): counts at once, without a restart.</summary>
    public void Claim(ItemOwner owner) => current = new(owner, owner);

    /// <summary>
    /// Reads the user that the login of the setting points to, removed or not. A login that is not stored stands for itself.
    /// A failed read throws and keeps the last known owner.
    /// </summary>
    public async Task FollowAsync(IUserLogins logins, CancellationToken cancellationToken)
    {
        var before = current;
        if (before.Setting is not { } setting)
        {
            return;
        }

        var login = await logins.StoredAsync(setting.Provider, setting.UserId, cancellationToken);
        // A claim during the read wins.
        Interlocked.CompareExchange(ref current, new State(setting, login?.User ?? setting), before);
    }

    /// <summary>Auth:Owner wins when it parses; else Knowledge:Owner. Null when neither setting parses.</summary>
    public static OwnerPolicy FromConfiguration(string? authOwner, string? knowledgeOwner) =>
        new(ItemOwner.Parse(authOwner) ?? ItemOwner.Parse(knowledgeOwner));

    /// <summary>The caller's scope. Only the instance owner also sees the items with no owner (D98).</summary>
    public OwnerScope ScopeFor(CallerIdentity caller)
    {
        var owner = new ItemOwner(caller.Provider, caller.UserId);
        return new OwnerScope(owner, InstanceOwner == owner);
    }
}
