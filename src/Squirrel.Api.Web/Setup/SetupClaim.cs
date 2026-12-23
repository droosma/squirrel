using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// The first admin (capture contract v16, DESIGN.md D127). <c>POST /setup/claim</c> gives a sign-in address with a ticket; the
/// sign-in with a valid ticket makes its user an admin and completes setup. The ticket is protected, holds the epoch of the key and
/// its own end, and travels in the protected login state. A claim starts a new epoch, so it uses up every ticket of the old one.
/// </summary>
public sealed class SetupClaim(ISetupStore setup, IDataProtectionProvider protection, OwnerPolicy owners, UserAccess access,
    RestartHold restart, IConfiguration config, TimeProvider time, ILogger<SetupClaim> logger)
{
    /// <summary>The query parameter of the login route and the name of the ticket in the login state.</summary>
    public const string Parameter = "setup";

    public static readonly TimeSpan TicketTime = TimeSpan.FromMinutes(10);

    private readonly IDataProtector protector = protection.CreateProtector("Squirrel.Setup.Ticket");

    public static void Map(WebApplication app) =>
        app.MapPost("/setup/claim", async (HttpContext context, SetupClaim claim, SettingsEndpoints settings, IAuthenticationSchemeProvider schemes) =>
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

            if (Provider(body) is not { } provider)
            {
                return Error(StatusCodes.Status400BadRequest, "invalid-body", "The body must be a JSON object with the provider \"aad\" or \"github\".");
            }

            var address = await settings.PublicAddressAsync(ct);
            if (await schemes.GetSchemeAsync(provider) is null
                || !Uri.TryCreate(address, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            {
                return Error(StatusCodes.Status409Conflict, "no-login", "This login or the public address is not active yet.");
            }

            // The setup gate set the feature: setup is open.
            var ticket = claim.NewTicket(context.Features.Get<OpenSetup>()!.Epoch);
            return Results.Json(new { url = $"{address!.TrimEnd('/')}/.auth/login/{provider}?{Parameter}={ticket}" }, SquirrelJson.Options);
        });

    public string NewTicket(string epoch) =>
        protector.Protect($"{epoch}|{(time.GetUtcNow() + TicketTime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}");

    /// <summary>
    /// After a sign-in of <paramref name="caller"/> with <paramref name="ticket"/>. A ticket that is not valid changes nothing:
    /// the sign-in stays a normal one.
    /// </summary>
    public async Task RedeemAsync(string ticket, CallerIdentity caller, CancellationToken ct)
    {
        if (Epoch(ticket) is not { } epoch)
        {
            return;
        }

        var cipher = await StoredSettings.ReadCipherAsync(config, ct);
        var owner = $"{caller.Provider}:{caller.UserId}";
        var admin = new AppUser(caller.Provider, caller.UserId, null, null, UserRole.Admin, UserStatus.Active, time.GetUtcNow());
        if (!await setup.ClaimAsync(epoch, admin, stored => InstanceOwner(stored, owner, cipher), ct))
        {
            return;
        }

        logger.LogInformation("{Provider}:{UserId} became an admin through setup.", caller.Provider, caller.UserId);
        // Setup is over, so nobody can apply a held restart any more.
        restart.Release();
        RootRequest.Leave(config, "close-setup", logger);
        // Committed: the access of the new admin must count at once, also when the browser is gone.
        await access.ReloadAsync(CancellationToken.None);
    }

    /// <summary>The setting to store: null when an instance owner is set, on the server or stored.</summary>
    private StoredSetting? InstanceOwner(StoredSetting? stored, string owner, SettingsCipher? cipher)
    {
        if (owners.InstanceOwner is not null)
        {
            return null;
        }

        if (cipher is null)
        {
            logger.LogWarning("The instance owner is not stored: the key file for stored settings is missing or not usable.");
            return null;
        }

        // A stored value that cannot be decrypted counts as not stored (D119).
        return stored is not null && cipher.TryUnprotect(stored.Name, stored.Data) is not null
            ? null
            : new StoredSetting(SettingsCatalogue.InstanceOwner, cipher.Protect(SettingsCatalogue.InstanceOwner, owner), null, time.GetUtcNow());
    }

    /// <summary>The epoch of a ticket that is not expired, else null.</summary>
    private string? Epoch(string ticket)
    {
        try
        {
            return protector.Unprotect(ticket).Split('|') is [var epoch, var expires]
                && time.GetUtcNow().ToUnixTimeSeconds() < long.Parse(expires, CultureInfo.InvariantCulture)
                    ? epoch
                    : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string? Provider(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("provider", out var provider) && provider.ValueKind == JsonValueKind.String
                && provider.GetString() is SquirrelAuth.MicrosoftProvider or SquirrelAuth.GitHubProvider
                    ? provider.GetString()
                    : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a lone surrogate in the text.
            return null;
        }
    }

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new ErrorResponse(code, message), SquirrelJson.Options, statusCode: status);
}
