using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Squirrel.Core;

namespace Squirrel.Api.Web;

public sealed record ImportView(string State, int? Items, int? Users, string? Message);

/// <summary>
/// /setup/import (docs/capture-contract.md, v21; D882). <see cref="SetupGate"/> decides who reaches the routes. The import
/// replaces the database and with it the setup session, so <c>POST</c> gives a cookie of its own for the state.
/// </summary>
public sealed class ImportEndpoints(Transfer transfer, TransferDisk disk, IConfiguration config, IUserStore users, ILogger<ImportEndpoints> logger)
{
    public const string CookieName = "squirrel.import";
    public const long MaxUploadBytes = 4L * 1024 * 1024 * 1024;

    private readonly SemaphoreSlim gate = new(1, 1);

    private string SessionFile => Path.Combine(transfer.Folder, "import-session");

    public async Task<IResult> UploadAsync(HttpContext context)
    {
        if (RequestGuards.CheckUpload(context) is { } refused)
        {
            return refused;
        }

        if (!transfer.Supported)
        {
            return NotSupported();
        }

        if (transfer.IsRunning(Transfer.Import))
        {
            return Running();
        }

        var maximum = config.GetValue("Transfer:MaxUploadBytes", MaxUploadBytes);
        var limit = Math.Min(maximum, disk.FreeBytes(transfer.Folder));
        if (context.Request.ContentLength > limit)
        {
            return TooLarge(limit);
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = null;
        }

        var part = Path.Combine(transfer.Folder, $"import-{Guid.NewGuid():N}.part");
        try
        {
            long length = 0;
            await using (var file = Transfer.CreatePrivate(part))
            {
                var chunk = new byte[1 << 17];
                int read;
                while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
                {
                    if ((length += read) > limit)
                    {
                        return TooLarge(limit);
                    }

                    await file.WriteAsync(chunk.AsMemory(0, read), context.RequestAborted);
                }
            }

            if (length == 0)
            {
                return Json(Transfer.Error(400, "empty-file", "The body holds no file."));
            }

            await gate.WaitAsync(context.RequestAborted);
            try
            {
                // An import can have started while the body came in: root reads the earlier upload.
                if (transfer.IsRunning(Transfer.Import))
                {
                    return Running();
                }

                File.Move(part, transfer.FileOf(Transfer.Import), overwrite: true);
                return Results.NoContent();
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            transfer.Delete(part);
        }
    }

    public async Task<IResult> PostAsync(HttpContext context)
    {
        if (RequestGuards.CheckWrite(context) is { } refused)
        {
            return refused;
        }

        if (await RequestGuards.ReadBodyAsync(context.Request, context.RequestAborted) is not { } body)
        {
            return RequestGuards.TooLarge();
        }

        if (SetupUnlock.TextProperty(body, "password") is not { } password)
        {
            return Json(Transfer.Error(400, "invalid-body", "The body must be a JSON object with a text \"password\"."));
        }

        if (!Transfer.IsPassword(password, 1))
        {
            return Json(Transfer.Error(400, "invalid-password", "Give the password of the export, on one line."));
        }

        await gate.WaitAsync(context.RequestAborted);
        try
        {
            if (!transfer.Supported)
            {
                return NotSupported();
            }

            if (transfer.IsRunning(Transfer.Import))
            {
                return Running();
            }

            if (!File.Exists(transfer.FileOf(Transfer.Import)))
            {
                return Json(Transfer.Error(409, "no-file", "Upload the export first."));
            }

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await File.WriteAllTextAsync(SessionFile, Hash(token), context.RequestAborted);
            if (!await transfer.RequestAsync(Transfer.Import, password))
            {
                return NotSupported();
            }

            logger.LogInformation("An import was asked for in setup.");
            // Not Secure: the local network has no HTTPS (D128).
            context.Response.Cookies.Append(CookieName, token,
                new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/setup/import", MaxAge = Transfer.UploadLifetime });
            return Json(new EndpointResult(202, new { state = "running" }));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>GET /setup/import. After a good import with an admin it asks to close the setup port.</summary>
    public async Task<IResult> GetAsync(CancellationToken ct)
    {
        if (transfer.State(Transfer.Import) is not { } state)
        {
            return Json(Transfer.Error(404, "no-import", "No import was started."));
        }

        if (state.State == "done" && (await users.ListAsync(ct)).Any(u => u.IsAdmin))
        {
            RootRequest.Leave(config, "close-setup", logger);
        }

        return Json(new EndpointResult(200, new ImportView(state.State, state.Items, state.Users, state.Message)));
    }

    /// <summary>True when the request has the cookie of the last import that was asked for.</summary>
    public bool HasSession(HttpRequest request)
    {
        try
        {
            return request.Cookies[CookieName] is { } token && File.Exists(SessionFile)
                && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(token)), Encoding.ASCII.GetBytes(File.ReadAllText(SessionFile)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Cannot read the session of the import.");
            return false;
        }
    }

    public static void Map(WebApplication app)
    {
        app.MapPut("/setup/import/file", (HttpContext context, ImportEndpoints endpoints) => endpoints.UploadAsync(context));
        app.MapPost("/setup/import", (HttpContext context, ImportEndpoints endpoints) => endpoints.PostAsync(context));
        app.MapGet("/setup/import", (HttpContext context, ImportEndpoints endpoints) => endpoints.GetAsync(context.RequestAborted));
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static IResult Running() => Json(Transfer.Error(409, "import-running", "An import already runs."));

    private static IResult NotSupported() => Json(Transfer.Error(503, "not-supported", "This server cannot import from the browser."));

    private static IResult TooLarge(long limit) =>
        Json(Transfer.Error(413, "body-too-large", $"The file must be at most {limit} bytes: the free disk space, and 4 GB."));

    private static IResult Json(EndpointResult result) => Results.Json(result.Body, SquirrelJson.Options, statusCode: result.StatusCode);
}
