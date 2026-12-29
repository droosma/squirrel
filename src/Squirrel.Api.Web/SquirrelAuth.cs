using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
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

    private const string PickAccount = "select_account";
    private const string ProviderClaim = "squirrel/provider";
    private const string UserIdClaim = "squirrel/uid";
    private const string NameClaim = "squirrel/name";
    private const string LoginProviderClaim = "squirrel/login-provider";
    private const string LoginIdClaim = "squirrel/login-uid";
    private const string SignedInClaim = "squirrel/signed-in";
    private const string FreshClaim = "squirrel/fresh";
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
                options.Events.OnValidatePrincipal = FollowLogin;
            });

        builder.Services.AddSingleton<ProvidersOn>(sp => () =>
            ProvidersOnAsync(sp.GetRequiredService<IAuthenticationSchemeProvider>(), FakeLoginEnabled(sp.GetRequiredService<IConfiguration>())));
        var personalOnly = MicrosoftAccounts.PersonalOnly(config);

        // A provider is enabled only when its client id and secret are set.
        if (Credentials(config, "Microsoft") is (var microsoftId, var microsoftSecret))
        {
            auth.AddOpenIdConnect(MicrosoftProvider, "Microsoft", options =>
            {
                // The access policy decides who gets in.
                var authority = MicrosoftAccounts.Authority(personalOnly);
                options.Authority = authority;
                options.ClientId = microsoftId;
                options.ClientSecret = microsoftSecret;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.MapInboundClaims = false;
                options.TokenValidationParameters.IssuerValidator = personalOnly
                    ? MicrosoftAccounts.ValidatePersonalIssuer
                    : AadIssuerValidator.GetAadIssuerValidator(authority).Validate;
                options.TokenValidationParameters.EnableAadSigningKeyIssuerValidation();
                options.Events.OnTicketReceived = context => SignInAs(context, MicrosoftProvider, MicrosoftUserId(context.Principal),
                    context.Principal?.FindFirst("preferred_username")?.Value ?? context.Principal?.FindFirst("name")?.Value);
                options.Events.OnRemoteFailure = context => MicrosoftLoginFailed(context, personalOnly);
                // The default answer of Microsoft is a POST from their site, which does not carry the login cookie. Adding a login needs it.
                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    if (context.Properties.Items.ContainsKey(LoginEndpoints.Parameter))
                    {
                        context.ProtocolMessage.ResponseMode = OpenIdConnectResponseMode.Query;
                        context.ProtocolMessage.Prompt = PickAccount;
                    }
                    else if (context.Properties.Items.ContainsKey(LoginEndpoints.Again))
                    {
                        context.ProtocolMessage.Prompt = OpenIdConnectPrompt.Login;
                        context.ProtocolMessage.MaxAge = ((int)LoginEndpoints.FreshFor.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                    }

                    return Task.CompletedTask;
                };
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
                options.Events.OnRedirectToAuthorizationEndpoint = context =>
                {
                    context.Response.Redirect(context.Properties.Items.ContainsKey(LoginEndpoints.Parameter)
                        ? QueryHelpers.AddQueryString(context.RedirectUri, "prompt", PickAccount)
                        : context.RedirectUri);
                    return Task.CompletedTask;
                };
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

            // A request with this parameter never signs in: the session stays that of the caller.
            string? add = null;
            if (context.Request.Query.TryGetValue(LoginEndpoints.Parameter, out var parameter))
            {
                if (context.RequestServices.GetService<LoginEndpoints>() is not { } endpoints)
                {
                    return Results.NotFound();
                }

                add = parameter.ToString();
                if (!endpoints.IsValid(add, provider, Caller(context.User)))
                {
                    return Results.Redirect(LoginEndpoints.Landing("expired"));
                }
            }

#if DEBUG
            if (fakeLogin)
            {
                // Development only (checked at startup), and not in a Release build: sign in as any user, like the SWA CLI emulator.
                var query = context.Request.Query;
                var userId = query["userId"].FirstOrDefault() ?? "dev-user";
                var userDetails = query["userDetails"].FirstOrDefault() ?? "dev@localhost";
                if (add is not null)
                {
                    var result = await context.RequestServices.GetRequiredService<LoginEndpoints>()
                        .CompleteAsync(add, provider, userId, userDetails, Caller(context.User));
                    return Results.Redirect(LoginEndpoints.Landing(result));
                }

                var principal = await SessionAsync(context, provider, userId, userDetails, query[LoginEndpoints.Again] == "1", null);
                await context.SignInAsync(principal, new AuthenticationProperties { IsPersistent = true });
                return Results.Redirect(target);
            }
#endif

            var properties = new AuthenticationProperties { RedirectUri = target };
            // The tickets go through the protected login state, not through a cookie (D127).
            if (add is not null)
            {
                properties.Items[LoginEndpoints.Parameter] = add;
            }
            else
            {
                if (context.Request.Query[LoginEndpoints.Again] == "1")
                {
                    properties.Items[LoginEndpoints.Again] = "1";
                }

                if (context.Request.Query[SetupClaim.Parameter].ToString() is { Length: > 0 } ticket)
                {
                    properties.Items[SetupClaim.Parameter] = ticket;
                }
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

        app.MapGet("/.auth/providers", async (HttpContext context, ProvidersOn providersOn) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { providers = await providersOn() });
        });

        app.MapGet("/.auth/me", (HttpContext context, IAccessPolicy policy) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var caller = Caller(context.User);
            if (caller is null)
            {
                return Results.Json(new { clientPrincipal = (object?)null });
            }

            var access = context.RequestServices.GetService<UserAccess>();
            var removed = access?.IsRemoved(caller) is true;
            var login = caller is SessionCaller session ? session.Login.Provider : caller.Provider;
            return Results.Json(new
            {
                clientPrincipal = new
                {
                    identityProvider = caller.Provider,
                    userId = caller.UserId,
                    userDetails = (removed ? null : access?.StoredLogin(caller)) ?? caller.DisplayName,
                    userRoles = policy.IsAdmin(caller) ? new[] { "anonymous", "authenticated", "admin" } : ["anonymous", "authenticated"],
                    login = new { provider = login, name = caller.DisplayName, removed },
                },
            });
        });
    }

    private static async Task<IReadOnlySet<string>> ProvidersOnAsync(IAuthenticationSchemeProvider schemes, bool fakeLogin)
    {
        var on = new List<string>();
        foreach (var provider in Providers)
        {
            if (fakeLogin || await schemes.GetSchemeAsync(provider) is not null)
            {
                on.Add(provider);
            }
        }

        return on.ToHashSet();
    }

    /// <summary>The identity from the login cookie, or null. Request headers such as x-ms-client-principal are never read (D25).</summary>
    public static CallerIdentity? Caller(ClaimsPrincipal user) =>
        user.FindFirst(ProviderClaim)?.Value is { Length: > 0 } provider && user.FindFirst(UserIdClaim)?.Value is { Length: > 0 } userId
            ? user.FindFirst(LoginProviderClaim)?.Value is { Length: > 0 } loginProvider && user.FindFirst(LoginIdClaim)?.Value is { Length: > 0 } loginId
                ? new SessionCaller(provider, userId, user.FindFirst(NameClaim)?.Value, new ItemOwner(loginProvider, loginId),
                    Time(user, SignedInClaim), Time(user, FreshClaim))
                : new CallerIdentity(provider, userId, user.FindFirst(NameClaim)?.Value)
            : null;

    private static DateTimeOffset? Time(ClaimsPrincipal user, string claim) =>
        long.TryParse(user.FindFirst(claim)?.Value, CultureInfo.InvariantCulture, out var ticks) ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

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

    /// <summary>The principal of a user: provider, immutable user id, display name.</summary>
    public static ClaimsPrincipal Principal(string provider, string userId, string? name) =>
        new(new ClaimsIdentity(
            name is null
                ? [new Claim(ProviderClaim, provider), new Claim(UserIdClaim, userId)]
                : [new Claim(ProviderClaim, provider), new Claim(UserIdClaim, userId), new Claim(NameClaim, name)],
            CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>The cookie principal: the user, the login that signed in, the time of the sign-in (null: from before v29) and the time from which it is fresh.</summary>
    private static ClaimsPrincipal SessionPrincipal(ItemOwner user, ItemOwner login, string? name, DateTimeOffset? signedInAt, DateTimeOffset? freshAt)
    {
        var principal = Principal(user.Provider, user.UserId, name);
        var identity = (ClaimsIdentity)principal.Identity!;
        identity.AddClaim(new Claim(LoginProviderClaim, login.Provider));
        identity.AddClaim(new Claim(LoginIdClaim, login.UserId));
        if (signedInAt is { } at)
        {
            identity.AddClaim(new Claim(SignedInClaim, at.UtcTicks.ToString(CultureInfo.InvariantCulture)));
        }

        if (freshAt is { } fresh)
        {
            identity.AddClaim(new Claim(FreshClaim, fresh.UtcTicks.ToString(CultureInfo.InvariantCulture)));
        }

        return principal;
    }

    /// <summary>The check of the cookie: the user of a session is the one that its login points to now, not at the time of the sign-in.</summary>
    private static Task FollowLogin(CookieValidatePrincipalContext context)
    {
        if (context.HttpContext.RequestServices.GetService<UserAccess>() is { } access && Caller(context.Principal!) is { } caller)
        {
            // A cookie from before v29 has its user as its login.
            var session = caller as SessionCaller
                ?? new SessionCaller(caller.Provider, caller.UserId, caller.DisplayName, new ItemOwner(caller.Provider, caller.UserId), null);
            if (access.UserOf(session) is { } user)
            {
                context.ReplacePrincipal(SessionPrincipal(user, session.Login, session.DisplayName, session.SignedInAt, session.FreshAt));
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The session of an account that signed in (capture contract "Sign-in"). A failed lookup gives the session of the account itself:
    /// <see cref="FollowLogin"/> looks the login up at each request, so it gives no access that the lookup would not give.
    /// </summary>
    private static async Task<ClaimsPrincipal> SessionAsync(HttpContext context, string provider, string userId, string? name, bool again, string? authTime)
    {
        var account = new ItemOwner(provider, userId);
        var user = account;
        // Before the lookup: a removal at the same moment ends this session.
        var signedInAt = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        if (context.RequestServices.GetService<IUserLogins>() is { } logins)
        {
            try
            {
                var on = await context.RequestServices.GetRequiredService<ProvidersOn>()();
                if (await logins.FindAsync(provider, userId, on, context.RequestAborted) is { Removed: false } login)
                {
                    user = login.User;
                }

                if (!string.IsNullOrEmpty(name))
                {
                    await logins.SetNameAsync(provider, userId, name, context.RequestAborted);
                }
            }
            catch (Exception e) when (!context.RequestAborted.IsCancellationRequested)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SquirrelAuth))
                    .LogWarning(e, "Reading the login of {Provider}:{UserId} failed.", provider, userId);
            }
        }

        return SessionPrincipal(user, account, name, signedInAt, FreshAt(provider, again, authTime, signedInAt));
    }

    /// <summary>
    /// GitHub cannot be asked for a real sign-in, so each sign-in counts. Microsoft can sign in without a question, so only "sign in again"
    /// counts, from the <c>auth_time</c> of the ID token when it has one (capture contract "A fresh sign-in").
    /// </summary>
    private static DateTimeOffset? FreshAt(string provider, bool again, string? authTime, DateTimeOffset signedInAt) =>
        provider != MicrosoftProvider ? signedInAt
        : !again ? null
        : authTime is null ? signedInAt
        : long.TryParse(authTime, CultureInfo.InvariantCulture, out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds)
        : null;

    /// <summary>Replaces the provider's claims with the user, the login and a display name, and makes the cookie persistent.</summary>
    private static async Task SignInAs(TicketReceivedContext context, string provider, string? userId, string? name)
    {
        if (context.Properties!.Items.TryGetValue(LoginEndpoints.Parameter, out var add) && add is not null)
        {
            await AddLoginAsync(context, add, provider, userId, name);
            return;
        }

        if (string.IsNullOrEmpty(userId))
        {
            context.Fail($"The {provider} login returned no user id.");
            return;
        }

        context.Properties!.IsPersistent = true;

        // A host that cannot run setup has no SetupClaim.
        if (context.Properties.Items.TryGetValue(SetupClaim.Parameter, out var ticket) && ticket is not null
            && context.HttpContext.RequestServices.GetService<SetupClaim>() is { } claim)
        {
            // Not part of the login cookie.
            context.Properties.Items.Remove(SetupClaim.Parameter);
            await claim.RedeemAsync(ticket, new CallerIdentity(provider, userId, name), context.HttpContext.RequestAborted);
        }

        // After the claim, which can store the user and restore the login.
        context.Principal = await SessionAsync(context.HttpContext, provider, userId, name,
            context.Properties.Items.ContainsKey(LoginEndpoints.Again), context.Principal?.FindFirst("auth_time")?.Value);

        // Only the first login of a user names it.
        if (Caller(context.Principal) is { } user && user.Provider == provider && user.UserId == userId)
        {
            await FillLoginAsync(context.HttpContext, provider, userId, name);
        }
    }

    /// <summary>The return of a sign-in that adds a login. It answers itself, so the cookie handler signs nobody in.</summary>
    private static async Task AddLoginAsync(TicketReceivedContext context, string ticket, string provider, string? userId, string? name)
    {
        // The remote handler runs before the cookie is read.
        var cookie = await context.HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        var result = await context.HttpContext.RequestServices.GetRequiredService<LoginEndpoints>()
            .CompleteAsync(ticket, provider, userId, name, cookie.Principal is { } principal ? Caller(principal) : null);
        context.Response.Redirect(LoginEndpoints.Landing(result));
        context.HandleResponse();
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

    private static Task MicrosoftLoginFailed(RemoteFailureContext context, bool personalOnly)
    {
        var (code, choose) = MicrosoftAccounts.Refusal(context.Failure, personalOnly);
        if (choose is null)
        {
            return LoginFailed(context);
        }

        // Only the code: the answer of Microsoft stays out of the log.
        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SquirrelAuth))
            .LogWarning("Microsoft refused the sign-in with {Code}. Set Auth:Microsoft:Accounts to {Accounts}.", code, choose);
        var refused = $"signin=microsoft-{choose}";
        context.Response.Redirect(context.Properties?.Items.ContainsKey(LoginEndpoints.Parameter) is true
            ? LoginEndpoints.Landing($"failed&{refused}")
            : $"/?{refused}");
        context.HandleResponse();
        return Task.CompletedTask;
    }

    private static Task LoginFailed(RemoteFailureContext context)
    {
        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SquirrelAuth))
            .LogWarning(context.Failure, "Login with {Scheme} failed.", context.Scheme.Name);
        context.Response.Redirect(context.Properties?.Items.ContainsKey(LoginEndpoints.Parameter) is true ? LoginEndpoints.Landing("failed") : "/");
        context.HandleResponse();
        return Task.CompletedTask;
    }

    private static Task SetStatus(HttpResponse response, int status)
    {
        response.StatusCode = status;
        return Task.CompletedTask;
    }
}
