namespace Squirrel.Core;

/// <summary>The trouble codes that a connection stores (capture contract v28).</summary>
public static class VaultTrouble
{
    public const string SignedOut = "signed-out";
    public const string Refused = "refused";
    public const string Full = "full";
    public const string Busy = "busy";
    public const string OutOfReach = "out-of-reach";
}

/// <summary>The states of a note (docs/vault-contract.md, "States").</summary>
public static class VaultNoteStates
{
    public const string Synced = "synced";
    public const string Yours = "yours";
    public const string Gone = "gone";

    /// <summary>A delete that waits for its answer.</summary>
    public const string Deleting = "deleting";
}

public sealed record VaultNode(string Type, string Id);

/// <summary>The part hash and the content hash of one write (docs/pipeline-contract.md "Vault sync").</summary>
public sealed record VaultHashes(string Part, string Content);

/// <summary>
/// One note in the list of a user and an account. <paramref name="ItemId"/> is the OneDrive id, null until a write is confirmed.
/// <paramref name="Sending"/> is the pending write. <paramref name="FileName"/> is the name of the file while it differs from
/// <paramref name="Name"/>, because a merge of two users gave the note another one. <paramref name="Searched"/> names the files
/// that runs read while they looked for a pending new note. <paramref name="NamedByUser"/>: a run read a name of the file that
/// Squirrel did not give, so the note never gets a new name from Squirrel.
/// </summary>
public sealed record WrittenVaultNote(
    VaultNode Node,
    string Folder,
    string Name,
    string? ItemId,
    string? ETag,
    int Format,
    string State,
    VaultHashes? Written,
    DateTimeOffset? WrittenAt,
    VaultHashes? Sending,
    bool LookedSinceGone,
    bool NotThere,
    string? FileName = null,
    string? Searched = null,
    bool NamedByUser = false);

/// <summary>
/// The connection of a user to OneDrive. <paramref name="Token"/> is null when the stored token cannot be read; the trouble is
/// then <see cref="VaultTrouble.SignedOut"/>. <paramref name="StoredToken"/> is the token as stored.
/// </summary>
public sealed record OneDriveConnection(
    ItemOwner Owner,
    string AccountId,
    string AccountName,
    string? Token,
    byte[] StoredToken,
    DateTimeOffset SavedAt,
    string? Trouble,
    DateTimeOffset? RetryAfter,
    string? Folder,
    string? FolderItemId,
    DateTimeOffset? LastSyncedAt,
    int Waiting,
    string? FolderUrl = null,
    VaultProgress? Progress = null)
{
    /// <summary>Without the token and the account name, so a log line shows neither.</summary>
    public override string ToString() => $"{nameof(OneDriveConnection)} {{ {nameof(Owner)} = {Owner}, {nameof(Trouble)} = {Trouble} }}";
}

/// <summary>What a run leaves on the connection. Each value replaces the stored one.</summary>
public sealed record VaultRunResult(
    string? Trouble,
    DateTimeOffset? RetryAfter,
    string? Folder,
    string? FolderItemId,
    DateTimeOffset? LastSyncedAt,
    int Waiting,
    string? FolderUrl = null,
    VaultProgress? Progress = null);

public sealed record VaultProgress(int Done, int Total, string? Current, DateTimeOffset? At);

/// <summary>
/// Outbound port: the OneDrive connections and the lists of written notes (docs/pipeline-contract.md "Vault sync"). Self-hosted
/// only (D47). <see cref="IUserDataStore.DeleteAllAsync"/> deletes both of a user.
/// </summary>
public interface IVaultStore
{
    Task<OneDriveConnection?> GetConnectionAsync(ItemOwner owner, CancellationToken ct);

    /// <summary>Every connection, by provider, then user id (ordinal).</summary>
    Task<IReadOnlyList<OneDriveConnection>> ListConnectionsAsync(CancellationToken ct);

    /// <summary>
    /// Stores a finished sign-in over the present connection and clears the trouble and the waiting notes. Another account also
    /// clears the folder and the last sync. False without a usable settings key; nothing changes then.
    /// </summary>
    Task<bool> SignInAsync(ItemOwner owner, string accountId, string accountName, string token, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Stores a renewed token when the connection has still the account and the stored token of <paramref name="read"/>.
    /// False otherwise, and without a usable settings key.
    /// </summary>
    Task<bool> RenewTokenAsync(OneDriveConnection read, string token, CancellationToken ct);

    /// <summary>Stores the result when the connection has still the account and the sign-in time of <paramref name="read"/>.</summary>
    Task<bool> SaveRunAsync(OneDriveConnection read, VaultRunResult result, CancellationToken ct);

    Task<bool> SaveProgressAsync(OneDriveConnection read, VaultProgress progress, CancellationToken ct);

    Task<IAsyncDisposable?> TryLockRunAsync(ItemOwner owner, CancellationToken ct);

    /// <summary>Removes the connection. The lists of notes stay.</summary>
    Task DisconnectAsync(ItemOwner owner, CancellationToken ct);

    /// <summary>The list of one account, by node type, then node id (ordinal).</summary>
    Task<IReadOnlyList<WrittenVaultNote>> ListNotesAsync(ItemOwner owner, string accountId, CancellationToken ct);

    /// <summary>
    /// Removes the notes of <paramref name="remove"/> and then stores <paramref name="save"/>, one note for each node, in one step.
    /// False, with no change, when two notes of the list would have one name (without regard to case) or the user has no
    /// connection to that account with the sign-in time <paramref name="savedAt"/>.
    /// </summary>
    Task<bool> ChangeNotesAsync(ItemOwner owner, string accountId, DateTimeOffset savedAt, IReadOnlyList<VaultNode> remove, IReadOnlyList<WrittenVaultNote> save,
        CancellationToken ct);
}
