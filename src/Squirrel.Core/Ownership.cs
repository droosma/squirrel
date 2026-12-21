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
public sealed record OwnerScope(ItemOwner Owner, bool IncludeUnowned)
{
    /// <summary>
    /// The scope of a worker path that reads across items (the sweep, the pipeline tag statistics, the knowledge counts): it matches no owner, and items
    /// with no owner are in it. Until items carry an owner (owner.enforce) that is every item; a worker path that acts on one item by id uses the unscoped
    /// reads of the store instead. No item has an owner this matches: the ids of an <see cref="ItemOwner"/> are never empty (D35, D99).
    /// </summary>
    public static OwnerScope EveryItem { get; } = new(new ItemOwner(string.Empty, string.Empty), IncludeUnowned: true);
}

/// <summary>
/// Who the instance owner is (D99): the setting Auth:Owner ("provider:userId"), falling back to
/// Knowledge:Owner. One rule for the web host, the Functions host and the worker; the store does not decide.
/// </summary>
public sealed class OwnerPolicy(ItemOwner? instanceOwner)
{
    /// <summary>The instance owner, or null when neither setting is set: then items with no owner are visible to nobody (D98).</summary>
    public ItemOwner? InstanceOwner { get; } = instanceOwner;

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
