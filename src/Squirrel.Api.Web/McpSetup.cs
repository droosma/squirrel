using System.Collections.Concurrent;
using System.Net;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Squirrel.Core;
using Squirrel.Mcp;

namespace Squirrel.Api.Web;

/// <summary>
/// /mcp (D68): the read-only MCP tools over Streamable HTTP. A personal access token (Authorization: Bearer) is the only way in.
/// The scheme applies to /mcp only. /api stays cookie only, and /mcp ignores the cookie and x-ms-client-principal.
/// </summary>
public static class McpSetup
{
    public const string Scheme = "squirrel-pat";
    public const string Path = "/mcp";

    /// <summary>Failed bearer checks per IP per <see cref="FailureWindow"/> before the host answers 429.</summary>
    public const int FailureLimit = 10;

    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);

    public static void AddSquirrelMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<CallerResolver>(SquirrelAuth.Caller);
        services.AddSingleton<FailureLimiter>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, PatHandler>(Scheme, null);
        services.AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools<SquirrelTools>();
    }

    public static void MapSquirrelMcp(this WebApplication app) => app.MapMcp(Path);

    /// <summary>Middleware for /mcp. Put it after UseAuthentication and before the endpoints.</summary>
    public static void UseSquirrelMcpGuards(this WebApplication app) =>
        app.UseWhen(context => context.Request.Path.StartsWithSegments(Path), branch => branch.Use(async (context, next) =>
        {
            var request = context.Request;
            if (!RequestGuards.IsAllowedOrigin(request, context.RequestServices.GetRequiredService<ExtensionOrigins>()))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            // SEC-12-03: the token is checked first. A valid token is never limited, and only failures count.
            // RemoteIpAddress is the forwarded client address only where UseForwardedHeaders trusts the proxy (ReverseProxy:KnownProxies).
            var limiter = context.RequestServices.GetRequiredService<FailureLimiter>();
            var ip = limiter.Key(context.Connection.RemoteIpAddress);
            var result = await context.AuthenticateAsync(Scheme);
            if (!result.Succeeded)
            {
                if (limiter.IsLimited(ip))
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }

                limiter.Fail(ip);
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new ErrorResponse("unauthorized", "A valid access token is required."), SquirrelJson.Options);
                return;
            }

            // The cookie principal that UseAuthentication set is replaced: /mcp takes the token only.
            context.User = result.Principal!;
            if (context.RequestServices.GetRequiredService<IAccessPolicy>().Check(SquirrelAuth.Caller(context.User)) != Access.Allowed)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        }));

    /// <summary>Counts failed bearer checks per IP in a fixed window. In memory: one host, and a restart clears it.</summary>
    public sealed class FailureLimiter(TimeProvider time)
    {
        private readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)> failures = new();

        public string Key(IPAddress? ip) => ip is null ? "" : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

        public bool IsLimited(string key) =>
            failures.TryGetValue(key, out var entry) && time.GetUtcNow() - entry.Start < FailureWindow && entry.Count >= FailureLimit;

        public void Fail(string key)
        {
            var now = time.GetUtcNow();
            failures.AddOrUpdate(key, (now, 1), (_, old) => now - old.Start >= FailureWindow ? (now, 1) : (old.Start, old.Count + 1));
        }
    }

    /// <summary>Reads Authorization: Bearer, checks the token in the store and builds the same principal as the cookie. It never logs the header.</summary>
    private sealed class PatHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AccessTokenService tokens)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers.Authorization.ToString() is not { } header || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return AuthenticateResult.NoResult();
            }

            if (await tokens.AuthenticateAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted) is not { } token)
            {
                return AuthenticateResult.Fail("Invalid token.");
            }

            var principal = SquirrelAuth.Principal(token.Provider, token.UserId, null);
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }
    }
}
