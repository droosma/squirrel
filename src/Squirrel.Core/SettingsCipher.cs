using System.Security.Cryptography;
using System.Text;

namespace Squirrel.Core;

/// <summary>
/// Encrypts stored setting values with AES-256-GCM, with the setting name as authenticated data (D119).
/// The data is: format version (1 byte), nonce (12 bytes), ciphertext, tag (16 bytes).
/// </summary>
public sealed class SettingsCipher(byte[] key)
{
    private const byte Format = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Overhead = 1 + NonceSize + TagSize;

    private readonly byte[] key = key.Length == 32 ? [.. key] : throw new ArgumentException("The key must be 32 bytes.", nameof(key));

    public byte[] Protect(string name, string value)
    {
        var plain = Encoding.UTF8.GetBytes(value);
        var data = new byte[Overhead + plain.Length];
        data[0] = Format;
        var nonce = data.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, data.AsSpan(1 + NonceSize, plain.Length), data.AsSpan(data.Length - TagSize), Encoding.UTF8.GetBytes(name));
        return data;
    }

    /// <summary>Null: wrong key, wrong name or damaged.</summary>
    public string? TryUnprotect(string name, byte[] data)
    {
        if (data.Length < Overhead || data[0] != Format)
        {
            return null;
        }

        var plain = new byte[data.Length - Overhead];
        using var aes = new AesGcm(key, TagSize);
        try
        {
            aes.Decrypt(
                data.AsSpan(1, NonceSize), data.AsSpan(1 + NonceSize, plain.Length), data.AsSpan(data.Length - TagSize), plain, Encoding.UTF8.GetBytes(name));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        return Encoding.UTF8.GetString(plain);
    }
}
