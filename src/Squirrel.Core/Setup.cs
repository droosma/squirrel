using System.Security.Cryptography;
using System.Text;

namespace Squirrel.Core;

public enum KeyResult { Ok, Wrong, Expired }

/// <summary>
/// The setup state (D124). <paramref name="Reopened"/>: a key was made and setup was not completed since. <paramref name="Epoch"/>
/// changes with each new key and is null before the first one.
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
