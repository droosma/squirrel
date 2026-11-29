using System.Text;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// Request checks of the web host: security headers (SEC-5), and for /api: caller first, then origin, content type and size (SEC-3, SEC-4).
/// </summary>
public static class RequestGuards
{
    /// <summary>The largest /api request body. A capture is at most a few hundred kB (text is cut to 20000 characters).</summary>
    public const long MaxApiBodyBytes = 1024 * 1024;

    /// <summary>The PWA uses no inline script or style, no other origin and no frames.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; font-src 'self'; manifest-src 'self'; "
        + "worker-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>Security headers on every response. HSTS is set by nginx, which terminates TLS.</summary>
    public static void UseSquirrelSecurityHeaders(this WebApplication app) =>
        app.Use((context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            // same-origin, not no-referrer: with no-referrer the browser sends "Origin: null" on a form POST, and the CSRF check needs the origin.
            headers["Referrer-Policy"] = "same-origin";
            return next(context);
        });

    /// <summary>
    /// The /api checks, before the endpoint reads the body: 401/403 for the caller (contract), then for a request that changes data
    /// 403 forbidden-origin, 415 unsupported-media-type (a body that is not JSON) and 413 body-too-large.
    /// </summary>
    public static RouteGroupBuilder WithApiGuards(this RouteGroupBuilder api) =>
        api.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var request = context.Request;
            switch (context.RequestServices.GetRequiredService<AllowList>().Check(SquirrelAuth.Caller(context.User)))
            {
                case Access.Unauthenticated:
                    return Results.StatusCode(StatusCodes.Status401Unauthorized);
                case Access.Forbidden:
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            {
                return await next(invocation);
            }

            if (!IsAllowedOrigin(request, context.RequestServices.GetRequiredService<ExtensionOrigins>()))
            {
                return Error(StatusCodes.Status403Forbidden, "forbidden-origin", "The request must come from this site or an allowed browser extension.");
            }

            if (HasBody(request) && !request.HasJsonContentType())
            {
                return Error(StatusCodes.Status415UnsupportedMediaType, "unsupported-media-type", "The body must have Content-Type: application/json.");
            }

            if (request.ContentLength > MaxApiBodyBytes)
            {
                return TooLarge();
            }

            return await next(invocation);
        });

    /// <summary>
    /// CSRF check (SEC-3) for a request that changes data. An Origin header must be this site or a configured extension origin.
    /// "Origin: null" (a privacy-sensitive context) passes only with Sec-Fetch-Site same-origin. Without Origin, Sec-Fetch-Site must be
    /// same-origin or none. A request with neither header is not from a browser, so it passes.
    /// </summary>
    public static bool IsAllowedOrigin(HttpRequest request, ExtensionOrigins extensionOrigins)
    {
        var origins = request.Headers.Origin;
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        return origins.Count switch
        {
            0 => site is "" or "same-origin" or "none",
            1 when origins[0] == "null" => site == "same-origin",
            1 => string.Equals(origins[0], $"{request.Scheme}://{request.Host.Value}", StringComparison.OrdinalIgnoreCase) || extensionOrigins.Contains(origins[0]!),
            _ => false,
        };
    }

    /// <summary>The body of an /api request, or null when it is larger than <see cref="MaxApiBodyBytes"/>.</summary>
    public static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            body.Write(chunk, 0, read);
            if (body.Length > MaxApiBodyBytes)
            {
                return null;
            }
        }

        return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
    }

    public static IResult TooLarge() =>
        Error(StatusCodes.Status413PayloadTooLarge, "body-too-large", $"The body must be at most {MaxApiBodyBytes} bytes.");

    private static bool HasBody(HttpRequest request) => request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0;

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new ErrorResponse(code, message), SquirrelJson.Options, statusCode: status);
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
