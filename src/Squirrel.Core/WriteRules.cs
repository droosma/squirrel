using System.Net.Http.Headers;

namespace Squirrel.Core;

/// <summary>
/// The checks that every host applies to a request that changes data (SEC-3, SEC-4; docs/capture-contract.md "Request checks").
/// The host passes header values. No host type enters here.
/// </summary>
public static class WriteRules
{
    /// <summary>
    /// Null when the request passes. 403 forbidden-origin: the Origin header is the app origin or an extension origin.
    /// "Origin: null" passes only with Sec-Fetch-Site same-origin. Without Origin, Sec-Fetch-Site must be same-origin or none.
    /// A request with neither header is not from a browser, so it passes. 415 unsupported-media-type: a body needs the Content-Type of the route, application/json by default.
    /// </summary>
    public static EndpointResult? Check(IReadOnlyList<string?> origins, string secFetchSite, string appOrigin, ExtensionOrigins extensionOrigins, bool hasBody, string? contentType, string mediaType = "application/json")
    {
        if (!IsAllowedOrigin(origins, secFetchSite, appOrigin, extensionOrigins))
        {
            return new EndpointResult(403, new ErrorResponse("forbidden-origin", "The request must come from this site or an allowed browser extension."));
        }

        return hasBody && !IsMediaType(contentType, mediaType)
            ? new EndpointResult(415, new ErrorResponse("unsupported-media-type", $"The body must have Content-Type: {mediaType}."))
            : null;
    }

    public static bool IsAllowedOrigin(IReadOnlyList<string?> origins, string secFetchSite, string appOrigin, ExtensionOrigins extensionOrigins) =>
        origins.Count switch
        {
            0 => secFetchSite is "" or "same-origin" or "none",
            1 when origins[0] == "null" => secFetchSite == "same-origin",
            1 => string.Equals(origins[0], appOrigin, StringComparison.OrdinalIgnoreCase) || extensionOrigins.Contains(origins[0]!),
            _ => false,
        };

    private static bool IsMediaType(string? contentType, string mediaType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var parsed) && string.Equals(parsed.MediaType, mediaType, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Origins of the browser extension that may change data with the login cookie (SEC-3), from Auth:ExtensionOrigins:
/// comma-separated exact origins, for example <c>chrome-extension://&lt;id&gt;</c> or <c>moz-extension://&lt;uuid&gt;</c>. Empty: none.
/// </summary>
public sealed class ExtensionOrigins(IEnumerable<string> origins)
{
    private readonly HashSet<string> origins = new(origins, StringComparer.OrdinalIgnoreCase);

    public static ExtensionOrigins Parse(string? setting) =>
        new((setting ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(origin => origin.TrimEnd('/')));

    public bool Contains(string origin) => origins.Contains(origin);
}
