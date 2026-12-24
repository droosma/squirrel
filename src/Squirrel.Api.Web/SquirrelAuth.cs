using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Validators;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// Login for the self-hosted target (D26, D36): the app does OAuth itself and keeps a cookie session.
/// Routes match Static Web Apps (/.auth/login/{provider}, /.auth/logout, /.auth/me), so the PWA does not change.
/// </summary>
public static class SquirrelAuth
{
    public const string MicrosoftProvider = "aad";
    public const string GitHubProvider = "github";
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(90);

    private const string ProviderClaim = "squirrel/provider";
    private const string UserIdClaim = "squirrel/uid";
    private const string NameClaim = "squirrel/name";
    private const string MicrosoftAuthority = "https://login.microsoftonline.com/common/v2.0";
    private static readonly string[] Providers = [MicrosoftProvider, GitHubProvider];

    public static void AddSquirrelAuth(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        if (FakeLoginEnabled(config) && !FakeLoginBuilt)
        {
            throw new InvalidOperationException("Auth:FakeLogin:Enabled needs a Debug build. A Release build has no fake login (SEC-7).");
        }

        if (FakeLoginEnabled(config) && !builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException("Auth:FakeLogin:Enabled is allowed only in the Development environment.");
        }

        var auth = builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "squirrel.auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.ExpireTimeSpan = CookieLifetime;
                options.SlidingExpiration = true;

                // There is no login page: a challenge is 401 and a forbid is 403 on every path, never a redirect (D11).
                options.Events.OnRedirectToLogin = context => SetStatus(context.Response, StatusCodes.Status401Unauthorized);
                options.Events.OnRedirectToAccessDenied = context => SetStatus(context.Response, StatusCodes.Status403Forbidden);
            });

        // A provider is enabled only when its client id and secret are set.
        if (Credentials(config, "Microsoft") is (var microsoftId, var microsoftSecret))
        {
            auth.AddOpenIdConnect(MicrosoftProvider, "Microsoft", options =>
            {
                // /common: personal Microsoft accounts and work or school accounts. The access policy decides who gets in.
                options.Authority = MicrosoftAuthority;
                options.ClientId = microsoftId;
                options.ClientSecret = microsoftSecret;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.MapInboundClaims = false;
                options.TokenValidationParameters.IssuerValidator = AadIssuerValidator.GetAadIssuerValidator(MicrosoftAuthority).Validate;
                options.TokenValidationParameters.EnableAadSigningKeyIssuerValidation();
                options.Events.OnTicketReceived = context => SignInAs(context, MicrosoftProvider, MicrosoftUserId(context.Principal),
                    context.Principal?.FindFirst("preferred_username")?.Value ?? context.Principal?.FindFirst("name")?.Value);
                options.Events.OnRemoteFailure = LoginFailed;
            });
        }

        if (Credentials(config, "GitHub") is (var gitHubId, var gitHubSecret))
        {
            auth.AddGitHub(GitHubProvider, options =>
            {
                options.ClientId = gitHubId;
                options.ClientSecret = gitHubSecret;
                options.Events.OnTicketReceived = context => SignInAs(context, GitHubProvider,
                    context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                    context.Principal?.FindFirst(ClaimTypes.Name)?.Value);
                options.Events.OnRemoteFailure = LoginFailed;
            });
        }
    }

    public static void MapSquirrelAuth(this WebApplication app)
    {
        var fakeLogin = FakeLoginEnabled(app.Configuration);

        app.MapGet("/.auth/login/{provider}", async (string provider, HttpContext context, IAuthenticationSchemeProvider schemes) =>
        {
            if (!Providers.Contains(provider) || (!fakeLogin && await schemes.GetSchemeAsync(provider) is null))
            {
                return Results.NotFound();
            }

            if (!TryLocalRedirect(context.Request, context.Request.Query["post_login_redirect_uri"], out var target))
            {
                return Results.BadRequest();
            }

#if DEBUG
            if (fakeLogin)
            {
                // Development only (checked at startup), and not in a Release build: sign in as any user, like the SWA CLI emulator.
                var query = context.Request.Query;
                var principal = Principal(provider, query["userId"].FirstOrDefault() ?? "dev-user", query["userDetails"].FirstOrDefault() ?? "dev@localhost");
                await context.SignInAsync(principal, new AuthenticationProperties { IsPersistent = true });
                return Results.Redirect(target);
            }
#endif

            var properties = new AuthenticationProperties { RedirectUri = target };
            // The ticket of the setup wizard goes through the protected login state, not through a cookie (D127).
            if (context.Request.Query[SetupClaim.Parameter].ToString() is { Length: > 0 } ticket)
            {
                properties.Items[SetupClaim.Parameter] = ticket;
            }

            return Results.Challenge(properties, [provider]);
        });

        // Logout changes state, so it is a POST from this site (SEC-3). GET shows a page with the logout button, so old links still work.
        app.MapGet("/.auth/logout", (HttpContext context) =>
        {
            if (!TryLocalRedirect(context.Request, context.Request.Query["post_logout_redirect_uri"], out _))
            {
                return Results.BadRequest();
            }

            context.Response.Headers.CacheControl = "no-store";
            var action = HtmlEncoder.Default.Encode("/.auth/logout" + context.Request.QueryString.Value);
            return Results.Content(
                $"""
                <!doctype html>
                <html lang="en">
                <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Squirrel: log out</title><link rel="stylesheet" href="/app.css"></head>
                <body><main><form method="post" action="{action}"><p>Log out of Squirrel on this device?</p><button type="submit">Log out</button></form></main></body>
                </html>
                """,
                "text/html; charset=utf-8");
        });

        app.MapPost("/.auth/logout", async (HttpContext context, ExtensionOrigins extensionOrigins) =>
        {
            if (!RequestGuards.IsAllowedOrigin(context.Request, extensionOrigins))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!TryLocalRedirect(context.Request, context.Request.Query["post_logout_redirect_uri"], out var target))
            {
                return Results.BadRequest();
            }

            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect(target);
        });

        app.MapGet("/.auth/providers", async (HttpContext context, IAuthenticationSchemeProvider schemes) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var enabled = new List<string>();
            foreach (var provider in Providers)
            {
                if (fakeLogin || await schemes.GetSchemeAsync(provider) is not null)
                {
                    enabled.Add(provider);
                }
            }

            return Results.Json(new { providers = enabled });
        });

        app.MapGet("/.auth/me", (HttpContext context, IAccessPolicy policy) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var caller = Caller(context.User);
            return Results.Json(new
            {
                clientPrincipal = caller is null ? null : new
                {
                    identityProvider = caller.Provider,
                    userId = caller.UserId,
                    userDetails = caller.DisplayName,
                    userRoles = policy.IsAdmin(caller) ? new[] { "anonymous", "authenticated", "admin" } : ["anonymous", "authenticated"],
                },
            });
        });
    }

    /// <summary>The identity from the login cookie, or null. Request headers such as x-ms-client-principal are never read (D25).</summary>
    public static CallerIdentity? Caller(ClaimsPrincipal user) =>
        user.FindFirst(ProviderClaim)?.Value is { Length: > 0 } provider && user.FindFirst(UserIdClaim)?.Value is { Length: > 0 } userId
            ? new CallerIdentity(provider, userId, user.FindFirst(NameClaim)?.Value)
            : null;

    /// <summary>
    /// Accepts a same-origin target only: a path that starts with one "/", or an absolute URL with the request's scheme, host and port
    /// whose path also starts with one "/" (SEC-2: "https://host//evil.example/x" would give "//evil.example/x"). No value means "/".
    /// </summary>
    public static bool TryLocalRedirect(HttpRequest request, string? value, out string target)
    {
        target = "/";
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        // Browsers ignore tabs and newlines in URLs and read "\" as "/", so "/\t/evil" or "/\evil" could become "//evil".
        if (value.Any(c => char.IsControl(c) || c == '\\'))
        {
            return false;
        }

        if (value[0] == '/')
        {
            target = value;
            return IsOneSlashPath(target);
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var origin)
            && Uri.Compare(uri, origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
        {
            target = uri.PathAndQuery + uri.Fragment;
            return IsOneSlashPath(target);
        }

        return false;
    }

    private static bool IsOneSlashPath(string path) => path.StartsWith('/') && (path.Length == 1 || path[1] is not ('/' or '\\'));

    /// <summary>The Microsoft user id: tenant id and object id (tid:oid) from the ID token. Both are immutable. The oid alone differs per tenant.</summary>
    public static string? MicrosoftUserId(ClaimsPrincipal? principal) =>
        principal?.FindFirst("tid")?.Value is { Length: > 0 } tid && principal.FindFirst("oid")?.Value is { Length: > 0 } oid ? $"{tid}:{oid}" : null;

    private static bool FakeLoginEnabled(IConfiguration config) => config.GetValue<bool>("Auth:FakeLogin:Enabled");

    /// <summary>The fake login exists only in a Debug build (SEC-7). A Release build refuses to start with it on.</summary>
    public const bool FakeLoginBuilt =
#if DEBUG
        true;
#else
        false;
#endif

    private static (string Id, string Secret)? Credentials(IConfiguration config, string provider) =>
        config[$"Auth:{provider}:ClientId"] is { Length: > 0 } id && config[$"Auth:{provider}:ClientSecret"] is { Length: > 0 } secret
            ? (id, secret)
            : null;

    /// <summary>The cookie principal: provider, immutable user id, display name.</summary>
    public static ClaimsPrincipal Principal(string provider, string userId, string? name) =>
        new(new ClaimsIdentity(
            name is null
                ? [new Claim(ProviderClaim, provider), new Claim(UserIdClaim, userId)]
                : [new Claim(ProviderClaim, provider), new Claim(UserIdClaim, userId), new Claim(NameClaim, name)],
            CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>Replaces the provider's claims with the immutable id and a display name, and makes the cookie persistent.</summary>
    private static async Task SignInAs(TicketReceivedContext context, string provider, string? userId, string? name)
    {
        if (string.IsNullOrEmpty(userId))
        {
            context.Fail($"The {provider} login returned no user id.");
            return;
        }

        context.Principal = Principal(provider, userId, name);
        context.Properties!.IsPersistent = true;

        // A host that cannot run setup has no SetupClaim.
        if (context.Properties.Items.TryGetValue(SetupClaim.Parameter, out var ticket) && ticket is not null
            && context.HttpContext.RequestServices.GetService<SetupClaim>() is { } claim)
        {
            // Not part of the login cookie.
            context.Properties.Items.Remove(SetupClaim.Parameter);
            await claim.RedeemAsync(ticket, new CallerIdentity(provider, userId, name), context.HttpContext.RequestAborted);
        }

        // After the claim, which can store the user.
        await FillLoginAsync(context.HttpContext, provider, userId, name);
    }

    /// <summary>A user from the first fill has no login (D115). The list of users needs one to tell the users apart.</summary>
    private static async Task FillLoginAsync(HttpContext context, string provider, string userId, string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        try
        {
            await context.RequestServices.GetRequiredService<IUserStore>().FillLoginAsync(provider, userId, name, context.RequestAborted);
        }
        catch (Exception e) when (!context.RequestAborted.IsCancellationRequested)
        {
            // The name is for display only, so a failed write does not stop the login.
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SquirrelAuth))
                .LogWarning(e, "Storing the login of {Provider}:{UserId} failed.", provider, userId);
        }
    }

    private static Task LoginFailed(RemoteFailureContext context)
    {
        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SquirrelAuth))
            .LogWarning(context.Failure, "Login with {Scheme} failed.", context.Scheme.Name);
        context.Response.Redirect("/");
        context.HandleResponse();
        return Task.CompletedTask;
    }

    private static Task SetStatus(HttpResponse response, int status)
    {
        response.StatusCode = status;
        return Task.CompletedTask;
    }
}
