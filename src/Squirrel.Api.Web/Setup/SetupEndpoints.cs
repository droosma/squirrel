using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// The setup steps (capture contract v16): state, settings, check, public check and apply. <see cref="SetupGate"/> decides who
/// reaches them and asks for the session. The settings and their checks are those of <see cref="SettingsEndpoints"/>.
/// </summary>
public static class SetupEndpoints
{
    /// <summary>The answer of <c>GET /setup/public-check/{nonce}</c>.</summary>
    public const string PublicCheckPage =
        "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Squirrel: public check</title>"
        + "<p>Go back to the setup page to see the result. You can close this tab.</p></html>";

    public static void Map(WebApplication app)
    {
        app.MapGet("/setup/state", async (HttpContext context, SettingsEndpoints settings, SetupTickets tickets) =>
            Json(200, new { settings = await settings.ViewAllAsync(context.RequestAborted), publicCheck = tickets.LastPublicCheck() }));

        app.MapPut("/setup/settings", (HttpContext context, SettingsEndpoints settings) =>
            WithBody(context, body => settings.SaveStepAsync(body, context.Connection.RemoteIpAddress, context.RequestAborted)));

        app.MapPost("/setup/check", (HttpContext context, SettingsEndpoints settings) =>
            WithBody(context, body => settings.CheckAsync(body, context.RequestAborted)));

        app.MapPost("/setup/public-check", async (HttpContext context, SettingsEndpoints settings, SetupTickets tickets) =>
            RequestGuards.CheckWrite(context) ?? await StartPublicCheckAsync(settings, tickets, admin: false, context.RequestAborted));

        app.MapPost("/setup/apply", async (HttpContext context, SettingsEndpoints settings, RestartHold restart) =>
        {
            if (RequestGuards.CheckWrite(context) is { } refused)
            {
                return refused;
            }

            if (!await settings.HasLoginAsync(context.RequestAborted))
            {
                return Json(409, new ErrorResponse("no-login", "Save the client id and secret of GitHub or Microsoft first."));
            }

            // Nothing to write: the settings watcher sees the saved version and stops the host (D120). Only after the answer: a
            // host that stops can dispose the services that write it.
            context.Response.OnCompleted(() =>
            {
                restart.Release();
                return Task.CompletedTask;
            });
            return Json(202, new { restarting = true });
        });
    }

    public static async Task<IResult> StartPublicCheckAsync(SettingsEndpoints settings, SetupTickets tickets, bool admin, CancellationToken ct)
    {
        var address = await settings.PublicAddressAsync(ct);
        if (!SettingsEndpoints.IsCheckable(address))
        {
            return Json(409, new ErrorResponse("no-public-address", "Save the public address first."));
        }

        var nonce = tickets.StartPublicCheck(new Uri(address!).IdnHost, admin);
        return Json(200, new { url = $"{address!.TrimEnd('/')}/setup/public-check/{nonce}" });
    }

    private static async Task<IResult> WithBody(HttpContext context, Func<string, Task<EndpointResult>> handle)
    {
        if (RequestGuards.CheckWrite(context) is { } refused)
        {
            return refused;
        }

        if (await RequestGuards.ReadBodyAsync(context.Request, context.RequestAborted) is not { } body)
        {
            return RequestGuards.TooLarge();
        }

        var result = await handle(body);
        return Json(result.StatusCode, result.Body);
    }

    private static IResult Json(int status, object? body) => Results.Json(body, SquirrelJson.Options, statusCode: status);
}
