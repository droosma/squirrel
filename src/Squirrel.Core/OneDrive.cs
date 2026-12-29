namespace Squirrel.Core;

public enum OneDriveFailure { SignedOut, Refused, Full, Busy, OutOfReach, Changed, Missing }

/// <summary>A call to OneDrive that did not do its work. It holds no text of Microsoft, so no token, code or address.</summary>
public sealed class OneDriveException(OneDriveFailure failure, TimeSpan? retryAfter = null) : Exception($"OneDrive: {failure}.")
{
    public OneDriveFailure Failure { get; } = failure;

    /// <summary>With <see cref="OneDriveFailure.Busy"/>: how long no request of this user goes to Microsoft.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed record DeviceCode(string Code, string UserCode, Uri Address, DateTimeOffset ExpiresAt, TimeSpan Pause)
{
    public override string ToString() => $"{nameof(DeviceCode)} {{ {nameof(ExpiresAt)} = {ExpiresAt:O} }}";
}

public enum SignInState { Waiting, SlowDown, Refused, TooLate, Done }

/// <summary>
/// The account and the token are set only for <see cref="SignInState.Done"/>. <paramref name="AccountId"/> is
/// <c>&lt;tid&gt;:&lt;oid&gt;</c> (docs/vault-contract.md "Accounts"). <paramref name="AccountName"/> is empty when Microsoft gives none.
/// </summary>
public sealed record SignInResult(SignInState State, string? AccountId = null, string? AccountName = null, string? RefreshToken = null)
{
    public override string ToString() => State.ToString();
}

/// <summary>A file or a folder. <paramref name="ParentId"/> is the OneDrive id of the folder that it is in.</summary>
public sealed record OneDriveItem(string Id, string Name, string ETag, string? ParentId, bool IsFolder, DateTimeOffset? Modified = null);

/// <summary>The folder of Squirrel. <paramref name="Path"/> is its place from the top of the OneDrive, null when Microsoft does not tell it. <paramref name="Url"/> is its web address.</summary>
public sealed record OneDriveAppFolder(string Id, string? Path, string? Url = null);

/// <summary>
/// Outbound port: sign-in at Microsoft and the files in the folder of Squirrel (docs/pipeline-contract.md "Vault sync").
/// Each call throws <see cref="OneDriveException"/>. A file call renews the stored token in <see cref="IVaultStore"/>
/// when Microsoft gives a new one. It stores no trouble: that is the work of the caller.
/// </summary>
public interface IOneDrive
{
    Task<DeviceCode> StartSignInAsync(ItemOwner owner, CancellationToken ct);

    Task<SignInResult> PollSignInAsync(ItemOwner owner, string deviceCode, CancellationToken ct);

    Task<OneDriveAppFolder> GetAppFolderAsync(OneDriveConnection connection, CancellationToken ct);

    /// <summary>The folder with this name in <paramref name="parentId"/>, made when it is not there.</summary>
    Task<OneDriveItem> EnsureFolderAsync(OneDriveConnection connection, string parentId, string name, CancellationToken ct);

    Task<IReadOnlyList<OneDriveItem>> ListAsync(OneDriveConnection connection, string folderId, CancellationToken ct);

    /// <summary><see cref="OneDriveFailure.Missing"/> when Microsoft answers 403 or 404.</summary>
    Task<OneDriveItem> GetAsync(OneDriveConnection connection, string id, CancellationToken ct);

    /// <summary>The file or folder with this name, or null.</summary>
    Task<OneDriveItem?> FindAsync(OneDriveConnection connection, string folderId, string name, CancellationToken ct);

    Task<byte[]> ReadAsync(OneDriveConnection connection, string id, CancellationToken ct);

    /// <summary>A new file. It replaces nothing: <see cref="OneDriveFailure.Changed"/> when the name is taken.</summary>
    Task<OneDriveItem> CreateAsync(OneDriveConnection connection, string folderId, string name, byte[] content, CancellationToken ct);

    /// <summary><see cref="OneDriveFailure.Changed"/> when the file no longer has <paramref name="eTag"/>.</summary>
    Task<OneDriveItem> ReplaceAsync(OneDriveConnection connection, string id, string eTag, byte[] content, CancellationToken ct);

    /// <summary>
    /// <see cref="OneDriveFailure.Changed"/> when the file no longer has <paramref name="eTag"/> or the name is taken in its folder.
    /// </summary>
    Task<OneDriveItem> RenameAsync(OneDriveConnection connection, string id, string eTag, string name, CancellationToken ct);

    /// <summary><see cref="OneDriveFailure.Changed"/> when the file no longer has <paramref name="eTag"/>.</summary>
    Task DeleteAsync(OneDriveConnection connection, string id, string eTag, CancellationToken ct);
}
