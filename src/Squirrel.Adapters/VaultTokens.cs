using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>The encryption of the refresh tokens: the settings key (D119), with a purpose that names the user.</summary>
internal sealed class VaultTokens(Func<CancellationToken, Task<SettingsCipher?>> cipher)
{
    private static string Purpose(ItemOwner owner) => $"onedrive.token:{owner.Provider}:{owner.UserId}";

    public async Task<byte[]?> ProtectAsync(ItemOwner owner, string token, CancellationToken ct) =>
        (await cipher(ct))?.Protect(Purpose(owner), token);

    public async Task<OneDriveConnection> ReadAsync(OneDriveConnection stored, CancellationToken ct) =>
        (await cipher(ct))?.TryUnprotect(Purpose(stored.Owner), stored.StoredToken) is { } token
            ? stored with { Token = token }
            : stored with { Token = null, Trouble = VaultTrouble.SignedOut };
}
