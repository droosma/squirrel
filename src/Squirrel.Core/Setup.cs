using System.Security.Cryptography;
using System.Text;

namespace Squirrel.Core;

public enum KeyResult { Ok, Wrong, Expired }

/// <summary>
/// The setup state (D124). <paramref name="Reopened"/>: a key was made and setup was not completed since. <paramref name="Epoch"/>
/// changes with each new key and each claim, and is null before the first key.
/// </summary>
public sealed record SetupState(bool Reopened, string? Epoch, DateTimeOffset? CompletedAt);

/// <summary>Outbound port: the setup state of the self-hosted host (D124). The Azure target has none (D47). Changes are atomic.</summary>
public interface ISetupStore
{
    /// <summary>Makes a new key, which replaces an older one, starts a new epoch and opens setup. Returns the key once; only its hash is stored.</summary>
    Task<string> NewKeyAsync(TimeSpan lifetime, CancellationToken ct);

    /// <summary>The right key in time gives <see cref="KeyResult.Ok"/> and the epoch, once: the hash is removed. Else the epoch is null.</summary>
    Task<(KeyResult Result, string? Epoch)> UnlockAsync(string key, CancellationToken ct);

    Task<SetupState> GetAsync(CancellationToken ct);

    /// <summary>Completes setup: an unused key stops working and <see cref="SetupState.Reopened"/> is false. The epoch stays.</summary>
    Task CompleteAsync(CancellationToken ct);

    /// <summary>
    /// The end of setup by the first admin (D127), in one atomic step over the setup state, the users and the settings. Only while setup
    /// is open with <paramref name="epoch"/> (a new key opened it and it was not completed, or there is no active admin):
    /// <paramref name="account"/> is the account that signed in. Its user is the one that <see cref="IUserLogins.FindAsync"/> gives with
    /// <paramref name="on"/>, else the user with its key. That user is added, or becomes an active admin and keeps its names and time;
    /// a removed login of the account is restored, and another login of that provider of the user is removed;
    /// <paramref name="instanceOwner"/> gets that user and the stored setting <see cref="SettingsCatalogue.InstanceOwner"/> (null when there is none)
    /// and the setting that it returns is written, which raises the settings version (null: nothing is written); and setup is completed
    /// as by <see cref="CompleteAsync"/>, and a new epoch starts, so <paramref name="epoch"/> claims once. No settings write runs
    /// between the read of the stored setting and the end of the claim. Returns the user that became admin. Null: nothing changed.
    /// </summary>
    Task<ItemOwner?> ClaimAsync(string epoch, AppUser account, IReadOnlySet<string> on,
        Func<ItemOwner, StoredSetting?, StoredSetting?> instanceOwner, CancellationToken ct);
}

/// <summary>The rules of the setup key (D124), the same for every store.</summary>
public static class SetupKey
{
    /// <summary>128 random bits as lower-case hex.</summary>
    public static string New() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>SHA-256 of the key. Spaces around it and the case of its letters do not matter.</summary>
    public static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim().ToLowerInvariant()));

    /// <summary>Judges a key against the stored hash, in constant time. A wrong key is never <see cref="KeyResult.Expired"/>.</summary>
    public static KeyResult Judge(string key, byte[]? hash, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        if (hash is null || !CryptographicOperations.FixedTimeEquals(Hash(key), hash))
        {
            return KeyResult.Wrong;
        }

        return now < expiresAt ? KeyResult.Ok : KeyResult.Expired;
    }
}
