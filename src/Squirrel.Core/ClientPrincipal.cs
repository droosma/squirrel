using System.Text;
using System.Text.Json;

namespace Squirrel.Core;

public enum Access
{
    /// <summary>No valid principal: respond 401.</summary>
    Unauthenticated,

    /// <summary>Logged in without the owner role: respond 403.</summary>
    Forbidden,

    /// <summary>Logged in with the owner role.</summary>
    Allowed,
}

/// <summary>Reads the x-ms-client-principal header that Static Web Apps sends to the API.</summary>
public static class ClientPrincipal
{
    public const string HeaderName = "x-ms-client-principal";
    public const string OwnerRole = "owner";
    private const string AuthenticatedRole = "authenticated";

    /// <summary>Decodes the base64 JSON header and checks its userRoles array for the owner role.</summary>
    public static Access Check(string? header)
    {
        var roles = ReadRoles(header);
        if (roles is null)
        {
            return Access.Unauthenticated;
        }

        if (roles.Contains(OwnerRole, StringComparer.OrdinalIgnoreCase))
        {
            return Access.Allowed;
        }

        return roles.Contains(AuthenticatedRole, StringComparer.OrdinalIgnoreCase)
            ? Access.Forbidden
            : Access.Unauthenticated;
    }

    private static List<string>? ReadRoles(string? header)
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
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("userRoles", out var userRoles)
                || userRoles.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return userRoles.EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.String)
                .Select(r => r.GetString()!)
                .ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
