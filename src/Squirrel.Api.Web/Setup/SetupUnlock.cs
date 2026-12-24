using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// The setup key and the session that it gives (capture contract v16, DESIGN.md D124). The session is a protected cookie,
/// so it survives a restart. The lock per address is in memory.
/// </summary>
public sealed class SetupUnlock(ISetupStore store, IDataProtectionProvider protection, TimeProvider time)
{
    public const string CookieName = "squirrel.setup";
    public const int MaxWrongKeys = 5;
    public static readonly TimeSpan LockTime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SessionTime = TimeSpan.FromHours(1);

    private readonly IDataProtector protector = protection.CreateProtector("Squirrel.Setup.Session");

    // One try at a time, so requests at the same time cannot try more keys than the lock allows.
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, (int Wrong, DateTimeOffset LockedUntil)> attempts = [];

    /// <summary>True when the request has a session of the current key that is not expired.</summary>
    public bool HasSession(HttpRequest request, string epoch)
    {
        if (request.Cookies[CookieName] is not { } cookie)
        {
            return false;
        }

        try
        {
            return protector.Unprotect(cookie).Split('|') is [var of, var expires]
                && of == epoch
                && time.GetUtcNow().ToUnixTimeSeconds() < long.Parse(expires, CultureInfo.InvariantCulture);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>POST /setup/unlock: the right key is used up and gives the session cookie.</summary>
    public async Task<IResult> UnlockAsync(HttpContext context)
    {
        if (RequestGuards.CheckWrite(context) is { } refused)
        {
            return refused;
        }

        var ct = context.RequestAborted;
        if (await RequestGuards.ReadBodyAsync(context.Request, ct) is not { } body)
        {
            return RequestGuards.TooLarge();
        }

        if (TextProperty(body, "key") is not { } key)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid-body", "The body must be a JSON object with a text \"key\".");
        }

        var address = context.Connection.RemoteIpAddress!.ToString();
        await gate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            var (wrong, lockedUntil) = attempts.GetValueOrDefault(address);
            if (now < lockedUntil)
            {
                context.Response.Headers.RetryAfter = ((long)Math.Ceiling((lockedUntil - now).TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                return Error(StatusCodes.Status429TooManyRequests, "locked", "Too many wrong keys. Try again later.");
            }

            var (result, epoch) = await store.UnlockAsync(key, ct);
            switch (result)
            {
                case KeyResult.Wrong:
                    attempts[address] = wrong + 1 < MaxWrongKeys ? (wrong + 1, default) : (0, now + LockTime);
                    return Error(StatusCodes.Status400BadRequest, "wrong-key", "The key is wrong or was already used.");
                case KeyResult.Expired:
                    return Error(StatusCodes.Status410Gone, "expired-key", "The key is too old. Run squirrel-setup on the server for a new one.");
                default:
                    attempts.Remove(address);
                    // Not Secure: the local network has no HTTPS (D128).
                    context.Response.Cookies.Append(
                        CookieName,
                        protector.Protect($"{epoch}|{(now + SessionTime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}"),
                        new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/setup", MaxAge = SessionTime });
                    return Results.Ok();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>GET /setup (the page) and POST /setup/unlock. <see cref="SetupGate"/> decides who reaches them.</summary>
    public static void Map(WebApplication app, IFileProvider webRoot)
    {
        app.MapGet("/setup", () => webRoot.GetFileInfo("setup.html") is { Exists: true } page
            ? Results.Stream(page.CreateReadStream(), "text/html; charset=utf-8")
            : Results.NotFound());
        app.MapPost("/setup/unlock", (HttpContext context, SetupUnlock unlock) => unlock.UnlockAsync(context));
    }

    /// <summary>The text property <paramref name="name"/> of a JSON object body of a setup route, else null.</summary>
    internal static string? TextProperty(string body, string name)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a lone surrogate in the text.
            return null;
        }
    }

    internal static IResult Error(int status, string code, string message) =>
        Results.Json(new ErrorResponse(code, message), SquirrelJson.Options, statusCode: status);
}
