using System.Text;
using System.Text.Json;

namespace Squirrel.Core;

public enum Access
{
    /// <summary>No valid principal: respond 401.</summary>
    Unauthenticated,

    /// <summary>Logged in, but not on the allow-list (or the list is empty): respond 403.</summary>
    Forbidden,

    /// <summary>Logged in and on the allow-list.</summary>
    Allowed,
}

/// <summary>
/// The users who may use the API, from the setting Auth:AllowedUsers: comma-separated <c>provider:userDetails</c> entries,
/// for example <c>aad:someone@example.com</c>. Entries without a provider or a user are ignored.
/// </summary>
public sealed class AllowList
{
    private readonly HashSet<(string Provider, string User)> entries;

    private AllowList(HashSet<(string, string)> entries) => this.entries = entries;

    public bool IsEmpty => entries.Count == 0;

    public static AllowList Parse(string? setting)
    {
        var entries = new HashSet<(string, string)>();
        foreach (var entry in (setting ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf(':');
            var provider = separator < 0 ? "" : entry[..separator].Trim();
            var user = separator < 0 ? "" : entry[(separator + 1)..].Trim();
            if (provider.Length > 0 && user.Length > 0)
            {
                entries.Add((provider, user.ToUpperInvariant()));
            }
        }

        return new AllowList(entries);
    }

    /// <summary>The provider must match exactly. The user matches case-insensitively, after trimming.</summary>
    public bool Contains(string provider, string userDetails) =>
        entries.Contains((provider, userDetails.Trim().ToUpperInvariant()));
}

/// <summary>Reads the x-ms-client-principal header that Static Web Apps sends to the API.</summary>
public static class ClientPrincipal
{
    public const string HeaderName = "x-ms-client-principal";

    /// <summary>Decodes the base64 JSON header and checks its identityProvider and userDetails against the allow-list.</summary>
    public static Access Check(string? header, AllowList allowList)
    {
        if (Read(header) is not { } principal)
        {
            return Access.Unauthenticated;
        }

        return allowList.Contains(principal.Provider, principal.User) ? Access.Allowed : Access.Forbidden;
    }

    private static (string Provider, string User)? Read(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        var trimmed = header.Trim();
        var buffer = new byte[trimmed.Length];
        if (!Convert.TryFromBase64String(trimmed, buffer, out var length))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, length));
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && StringProperty(root, "identityProvider") is { } provider
                && StringProperty(root, "userDetails") is { } user
                    ? (provider, user)
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : null;
}
