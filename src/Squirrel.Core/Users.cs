namespace Squirrel.Core;

public enum UserRole
{
    User,
    Admin,
}

public enum UserStatus
{
    Active,
    Blocked,
    Requested,
    Declined,
}

/// <summary>
/// A stored user (D113). The key is (<see cref="Provider"/>, <see cref="UserId"/>), matched exactly (ordinal, case-sensitive).
/// <see cref="Login"/> and <see cref="Name"/> are for display only.
/// </summary>
public sealed record AppUser(string Provider, string UserId, string? Login, string? Name, UserRole Role, UserStatus Status, DateTimeOffset CreatedAt)
{
    /// <summary>An admin is an active user with the role admin (D114). A blocked admin does not count.</summary>
    public bool IsAdmin => Role == UserRole.Admin && Status == UserStatus.Active;
}

/// <summary>The result of a change to a stored user.</summary>
public enum UserChange
{
    Done,
    NotFound,

    /// <summary>The change would leave no admin. Nothing changed.</summary>
    LastAdmin,
}

/// <summary>
/// Outbound port: the users of the self-hosted host (D113). The Azure target has none (D47).
/// A store that has an admin keeps at least one (D114): the check and the write of a change are one atomic step,
/// also for changes at the same moment.
/// </summary>
public interface IUserStore
{
    /// <summary>Every user in every status, by <c>CreatedAt</c> ascending, ties by provider, then user id (ordinal).</summary>
    Task<IReadOnlyList<AppUser>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Stores the users only when the store holds no user (D115). Returns the number of users stored.</summary>
    Task<int> SeedAsync(IReadOnlyList<AppUser> users, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a new user and returns true. False when the key exists: the stored user does not change, except that an active
    /// <paramref name="user"/> makes a requested or declined one active. The stored role, names and time stay.
    /// </summary>
    Task<bool> AddAsync(AppUser user, CancellationToken cancellationToken);

    /// <summary>
    /// Stores <paramref name="login"/> when the login of the stored user is null or empty. Changes nothing else, and nothing
    /// for an unknown user.
    /// </summary>
    Task FillLoginAsync(string provider, string userId, string login, CancellationToken cancellationToken);

    /// <summary>Sets the role. The role that the user has gives <see cref="UserChange.Done"/>.</summary>
    Task<UserChange> SetRoleAsync(string provider, string userId, UserRole role, CancellationToken cancellationToken);

    /// <summary>Sets the status. The status that the user has gives <see cref="UserChange.Done"/>.</summary>
    Task<UserChange> SetStatusAsync(string provider, string userId, UserStatus status, CancellationToken cancellationToken);

    /// <summary>Removes the user row only, not the data that the user owns.</summary>
    Task<UserChange> DeleteAsync(string provider, string userId, CancellationToken cancellationToken);
}

/// <summary>
/// Outbound port: everything that a user owns (D116, docs/pipeline-contract.md "Delete a user"). The user row is not part of it
/// (<see cref="IUserStore"/>). The Azure target has none (D47).
/// </summary>
public interface IUserDataStore
{
    /// <summary>
    /// Deletes the captures of <paramref name="owner"/> with their contents and steps, the reading queue, asks, knowledge, access tokens,
    /// OneDrive connection, lists of written notes and the jobs of all of these, in one step: it does all of it or nothing. Items with no owner and the data of other users stay.
    /// </summary>
    Task DeleteAllAsync(ItemOwner owner, CancellationToken ct);
}

/// <summary>
/// An account at a provider with which someone signs in, and the user that it points to (D1030). The first login of a user is the
/// one that equals its key. <see cref="SessionsEndedAt"/> is the time of the last removal: a session that was signed in before it
/// has no access, also when the login is added again.
/// </summary>
public sealed record UserLogin(string Provider, string LoginId, ItemOwner User, string? Name, DateTimeOffset AddedAt, bool Removed,
    DateTimeOffset? SessionsEndedAt = null);

/// <summary>The result of a change to the logins of a user.</summary>
public enum LoginChange
{
    Done,

    /// <summary>The account is a login of another user. Nothing changed.</summary>
    OfOtherUser,

    /// <summary>The user has another login of this provider. Nothing changed.</summary>
    HasProvider,

    /// <summary>The user, or its login of this provider, is not there.</summary>
    NotFound,

    /// <summary>No other login of the user has a provider that is on. Nothing changed.</summary>
    LastLogin,
}

/// <summary>
/// Outbound port: the logins of the users (D1030, capture contract "Sign-in"). A user without a stored login has its key as its
/// login, and the operations answer as if it is stored. The check and the write of a change are one atomic step.
/// <c>on</c> is the set of providers that are on: an account that also has its own user still opens the user that its login points
/// to when that user has no other login with a provider that is on. <see cref="IUserStore.DeleteAsync"/> deletes the logins of the user.
/// </summary>
public interface IUserLogins
{
    /// <summary>The login of this account, also a removed one. Null for an account that is no login and has no user.</summary>
    Task<UserLogin?> FindAsync(string provider, string loginId, IReadOnlySet<string> on, CancellationToken ct);

    /// <summary>What <see cref="FindAsync"/> gives for every account for which it gives a login.</summary>
    Task<IReadOnlyList<UserLogin>> AllAsync(IReadOnlySet<string> on, CancellationToken ct);

    /// <summary>Stores the name that the provider gave with a stored login. Changes nothing for an account that is not stored.</summary>
    Task SetNameAsync(string provider, string loginId, string name, CancellationToken ct);

    /// <summary>The logins of the user, the removed ones too, by <c>AddedAt</c>, then provider (ordinal).</summary>
    Task<IReadOnlyList<UserLogin>> ListAsync(ItemOwner user, IReadOnlySet<string> on, CancellationToken ct);

    /// <summary>
    /// Makes the account a login of <see cref="UserLogin.User"/>. It takes a removed login of the user, and a removed login of another
    /// user that is not its first one. <see cref="UserLogin.Removed"/> and <see cref="UserLogin.SessionsEndedAt"/> do not count.
    /// </summary>
    Task<LoginChange> AddAsync(UserLogin login, CancellationToken ct);

    /// <summary>
    /// Removes the login of the user of this provider. <see cref="LoginChange.OfOtherUser"/> for the key of a user whose stored login
    /// points to another user.
    /// </summary>
    Task<LoginChange> RemoveAsync(ItemOwner user, string provider, IReadOnlySet<string> on, CancellationToken ct);
}
