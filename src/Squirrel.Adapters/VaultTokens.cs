using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>The encryption of the refresh tokens: the settings key (D119), with a purpose that names the user.</summary>
internal sealed class VaultTokens(Func<CancellationToken, Task<SettingsCipher?>> cipher)
{
    private static string Purpose(ItemOwner owner) => $"onedrive.token:{owner.Provider}:{owner.UserId}";

    public async Task<byte[]?> ProtectAsync(ItemOwner owner, string token, CancellationToken ct) =>
        (await cipher(ct))?.Protect(Purpose(owner), token);

    /// <summary>The stored token of <paramref name="from"/> for <paramref name="into"/>. A token that cannot be read stays as it is.</summary>
    public async Task<byte[]> MoveAsync(ItemOwner from, ItemOwner into, byte[] stored, CancellationToken ct) =>
        await cipher(ct) is { } key && key.TryUnprotect(Purpose(from), stored) is { } token ? key.Protect(Purpose(into), token) : stored;

    public async Task<OneDriveConnection> ReadAsync(OneDriveConnection stored, CancellationToken ct) =>
        (await cipher(ct))?.TryUnprotect(Purpose(stored.Owner), stored.StoredToken) is { } token
            ? stored with { Token = token }
            : stored with { Token = null, Trouble = VaultTrouble.SignedOut };
}
