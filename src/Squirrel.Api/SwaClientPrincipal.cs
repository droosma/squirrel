using System.Text;
using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Api;

/// <summary>
/// Reads the x-ms-client-principal header that Static Web Apps sends to the API. Only this host may read it (D25):
/// the self-hosted host ignores it, because a proxy does not strip it and anyone can forge it.
/// </summary>
public static class SwaClientPrincipal
{
    public const string HeaderName = "x-ms-client-principal";

    /// <summary>Decodes the base64 JSON header into identityProvider, userId and userDetails. Null when it is missing or unreadable.</summary>
    public static CallerIdentity? Read(string? header)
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
                && StringProperty(root, "userId") is { } userId
                    ? new CallerIdentity(provider, userId, StringProperty(root, "userDetails"))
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
