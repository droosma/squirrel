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
    /// With <paramref name="adminOnly"/>, a caller who is not an admin also gets 403 without a body, before the write checks.
    /// </summary>
    public static RouteGroupBuilder WithApiGuards(this RouteGroupBuilder api, bool adminOnly = false) =>
        api.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var request = context.Request;
            var policy = context.RequestServices.GetRequiredService<IAccessPolicy>();
            var caller = SquirrelAuth.Caller(context.User);
            switch (policy.Check(caller))
            {
                case Access.Unauthenticated:
                    return Results.StatusCode(StatusCodes.Status401Unauthorized);
                case Access.Forbidden:
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (adminOnly && !policy.IsAdmin(caller))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            {
                return await next(invocation);
            }

            if (CheckWrite(context) is { } refused)
            {
                return refused;
            }

            return await next(invocation);
        });

    /// <summary>The checks of a request that changes data, after the caller check: origin, content type and size. Null when it passes.</summary>
    public static IResult? CheckWrite(HttpContext context)
    {
        var request = context.Request;
        if (WriteRules.Check(
                request.Headers.Origin.ToArray(), request.Headers["Sec-Fetch-Site"].ToString(), AppOrigin(request),
                context.RequestServices.GetRequiredService<ExtensionOrigins>(), HasBody(request), request.ContentType) is { } refused)
        {
            return Results.Json(refused.Body, SquirrelJson.Options, statusCode: refused.StatusCode);
        }

        return request.ContentLength > MaxApiBodyBytes ? TooLarge() : null;
    }

    /// <summary>The origin and content type checks of an upload. The route sets its own size limit.</summary>
    public static IResult? CheckUpload(HttpContext context)
    {
        var request = context.Request;
        return WriteRules.Check(
                request.Headers.Origin.ToArray(), request.Headers["Sec-Fetch-Site"].ToString(), AppOrigin(request),
                context.RequestServices.GetRequiredService<ExtensionOrigins>(), HasBody(request), request.ContentType, "application/octet-stream") is { } refused
            ? Results.Json(refused.Body, SquirrelJson.Options, statusCode: refused.StatusCode)
            : null;
    }

    /// <summary>CSRF check (SEC-3) for a request that changes data; the rule lives in <see cref="WriteRules"/>.</summary>
    public static bool IsAllowedOrigin(HttpRequest request, ExtensionOrigins extensionOrigins) =>
        WriteRules.IsAllowedOrigin(request.Headers.Origin.ToArray(), request.Headers["Sec-Fetch-Site"].ToString(), AppOrigin(request), extensionOrigins);

    private static string AppOrigin(HttpRequest request) => $"{request.Scheme}://{request.Host.Value}";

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
