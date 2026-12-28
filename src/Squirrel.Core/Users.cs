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
