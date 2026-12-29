using System.Net;
using System.Net.Sockets;

namespace Squirrel.Core;

/// <summary>
/// A setting that an admin can store in the app (D118, docs/capture-contract.md "Setting names").
/// <paramref name="ConfigurationKey"/> is the key that a stored value gives. <paramref name="Check"/> returns why a new value
/// is refused, or null when the value is valid. The reason never holds the value.
/// </summary>
public sealed record SettingDefinition(string Name, string ConfigurationKey, bool Secret, Func<string, string?> Check)
{
    /// <summary>The last 4 characters of a secret of at least 12 characters, else null.</summary>
    public string? Last4(string value) => Secret && value.Length >= 12 ? value[^4..] : null;
}

/// <summary>Every setting, with the check of a new value.</summary>
public static class SettingsCatalogue
{
    /// <summary>
    /// The internal setting that only the server writes. It also gives <c>Knowledge:Owner</c>, besides its
    /// <see cref="SettingDefinition.ConfigurationKey"/>.
    /// </summary>
    public const string InstanceOwner = "instanceOwner";

    public const string ProxyAddress = "proxyAddress";

    public static bool IsPrivateIPv4(string value) =>
        IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == value
        && address.GetAddressBytes() is var bytes
        && (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168));

    public static IReadOnlyList<SettingDefinition> All { get; } =
    [
        new(ProxyAddress, "ProxyAddress", false, CheckProxyAddress),
        new("publicAddress", "PublicAddress", false, CheckPublicAddress),
        new("microsoft.clientId", "Auth:Microsoft:ClientId", false, CheckGuid),
        new("microsoft.clientSecret", "Auth:Microsoft:ClientSecret", true, CheckSecret),
        new("microsoft.accounts", "Auth:Microsoft:Accounts", false, CheckMicrosoftAccounts),
        new("github.clientId", "Auth:GitHub:ClientId", false, CheckGitHubClientId),
        new("github.clientSecret", "Auth:GitHub:ClientSecret", true, CheckSecret),
        new("claude.token", "CLAUDE_CODE_OAUTH_TOKEN", true, CheckClaudeToken),
        new("media.enabled", "Media:Enabled", false, CheckBoolean),
        new("media.screen", "Media:Screen", false, CheckBoolean),
        new("speech.endpoint", "Media:AzureSpeech:Endpoint", false, CheckEndpoint),
        new("speech.key", "Media:AzureSpeech:Key", true, CheckSecret),
        new(InstanceOwner, "Auth:Owner", false, CheckOwner),
    ];

    private static string? CheckPublicAddress(string value)
    {
        const string scheme = "https://";
        if (!value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) || HasSpaceOrControl(value))
        {
            return "Use an absolute https URL.";
        }

        // Checked on the text: Uri accepts and drops an empty user part, query or fragment.
        var authority = value[scheme.Length..];
        if (authority.EndsWith('/'))
        {
            authority = authority[..^1];
        }

        if (authority.AsSpan().IndexOfAny("/\\?#@") >= 0)
        {
            return "Use only a host and an optional port: no user part, path, query or fragment.";
        }

        return !authority.EndsWith(':') && Uri.TryCreate(value, UriKind.Absolute, out var uri) && Uri.CheckHostName(uri.Host) != UriHostNameType.Unknown
            ? null
            : "Use a valid host and port.";
    }

    private static string? CheckProxyAddress(string value) =>
        IsPrivateIPv4(value) ? null : "Use one private IPv4 address, such as 192.168.1.20.";

    private static string? CheckEndpoint(string value) =>
        value.Length <= 500 && !HasSpaceOrControl(value) && value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? null
            : "Use an absolute https URL of at most 500 characters.";

    private static string? CheckMicrosoftAccounts(string value) => value is "all" or "personal" ? null : "Use all or personal.";

    private static string? CheckGuid(string value) =>
        value.Length == 36 && Guid.TryParseExact(value, "D", out _) ? null : "Use a GUID.";

    private static string? CheckSecret(string value) =>
        value.Length is >= 1 and <= 500 && !HasSpaceOrControl(value) ? null : "Use 1 to 500 characters without white space or control characters.";

    private static string? CheckGitHubClientId(string value) =>
        value.Length is >= 1 and <= 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            ? null
            : "Use 1 to 100 characters of A-Z, a-z, 0-9, '.', '_' and '-'.";

    private static string? CheckClaudeToken(string value) =>
        value.StartsWith("sk-ant-", StringComparison.Ordinal) && value.Length is >= 20 and <= 500 && !HasSpaceOrControl(value)
            ? null
            : "Use a token of 20 to 500 characters that starts with sk-ant-, without white space or control characters.";

    private static string? CheckBoolean(string value) => value is "true" or "false" ? null : "Use true or false.";

    private static string? CheckOwner(string value) =>
        !HasSpaceOrControl(value) && !value.Contains(',') && value.Split(':', 2) is [{ Length: > 0 }, { Length: > 0 }]
            ? null
            : "Use provider:userId.";

    private static bool HasSpaceOrControl(string value) => value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
}

/// <summary>A stored setting. <paramref name="Data"/> is the value as <see cref="SettingsCipher"/> protects it (D119).</summary>
public sealed record StoredSetting(string Name, byte[] Data, string? Last4, DateTimeOffset UpdatedAt)
{
    /// <summary>Without the data and the last 4 characters, so a log line shows no part of the value.</summary>
    public override string ToString() => $"{nameof(StoredSetting)} {{ {nameof(Name)} = {Name}, {nameof(UpdatedAt)} = {UpdatedAt:O} }}";
}

/// <summary>Outbound port: the stored settings of the self-hosted host (D118). The Azure target has none (D47).</summary>
public interface ISettingsStore
{
    /// <summary>The version and every stored setting, by name (ordinal), from the same moment. An empty store has version 0.</summary>
    Task<(long Version, IReadOnlyList<StoredSetting> Settings)> ReadAsync(CancellationToken ct);

    /// <summary>
    /// Applies all changes in one atomic step and returns the new version, one higher than before. The key is the name of the
    /// setting; a value replaces the stored one and null removes it. A name without a change stays.
    /// </summary>
    Task<long> WriteAsync(IReadOnlyDictionary<string, StoredSetting?> changes, CancellationToken ct);
}
