using System.Net;
using System.Net.NetworkInformation;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.Extensions.Options;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// Who sees setup (capture contract v16, DESIGN.md D125). The gate runs before the forwarded headers are applied,
/// so it sees the peer of the connection as it is.
/// </summary>
public static class SetupGate
{
    private static readonly IPNetwork[] LocalNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("fe80::/10"),
    ];

    /// <summary>The routes of the contract that need a setup session.</summary>
    private static readonly string[] SessionPaths =
        ["/setup/state", "/setup/settings", "/setup/check", "/setup/public-check", "/setup/apply", "/setup/claim"];

    /// <summary>
    /// A direct request from the local network: a private or link-local peer that is not a proxy, no Forwarded, X-Forwarded-* or
    /// X-Real-IP header, and one of the server's own IP addresses as host. A host name never passes, which stops DNS rebinding.
    /// </summary>
    public static bool IsDirect(HttpRequest request, IPAddress? peer, IReadOnlyCollection<IPAddress> own, IReadOnlyCollection<IPAddress> proxies)
    {
        if (peer is null)
        {
            return false;
        }

        var address = Unmapped(peer);
        return LocalNetworks.Any(network => network.Contains(address))
            && !Contains(proxies, address)
            && !request.Headers.Keys.Any(IsForwardingHeader)
            && IPAddress.TryParse(request.Host.Host, out var host)
            && Contains(own, Unmapped(host));
    }

    /// <summary>
    /// While setup is open: the local network reaches /setup, "/" goes there and /api/* answers 503, both only without an active admin.
    /// Every other request for setup gets 404. Also takes over the AllowedHosts check, because the server's own IP addresses
    /// are accepted as host names while setup is open.
    /// </summary>
    public static void UseSquirrelSetupGate(this WebApplication app)
    {
        var mode = app.Services.GetRequiredService<SetupMode>();
        var unlock = app.Services.GetRequiredService<SetupUnlock>();
        var proxies = HostSetup.KnownProxies(app.Configuration);
        var allowedHosts = app.Configuration["AllowedHosts"]?.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var hostOptions = new FixedOptions(new HostFilteringOptions { AllowedHosts = allowedHosts is { Length: > 0 } ? allowedHosts : ["*"] });
        var hostLogger = app.Services.GetRequiredService<ILogger<HostFilteringMiddleware>>();

        app.Use(next =>
        {
            var hostFiltering = new HostFilteringMiddleware(Gate, hostLogger, hostOptions);
            return async context =>
            {
                var open = IsDirect(context.Request, context.Connection.RemoteIpAddress, OwnAddresses(), proxies)
                    ? await mode.OpenAsync(context.RequestAborted)
                    : null;
                context.Features.Set(open);
                await (open is null ? hostFiltering.Invoke(context) : Gate(context));
            };

            Task Gate(HttpContext context)
            {
                var open = context.Features.Get<OpenSetup>();
                // The static files ignore extra slashes at the start, so "//setup.html" is the setup page too.
                var path = new PathString("/" + context.Request.Path.Value?.TrimStart('/'));
                if (path.StartsWithSegments("/setup") || path.Equals("/setup.html", StringComparison.OrdinalIgnoreCase))
                {
                    if (open is null)
                    {
                        return Answer(context, StatusCodes.Status404NotFound);
                    }

                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers.CacheControl = "no-store";
                        return Task.CompletedTask;
                    });
                    return SessionPaths.Contains(path.Value!.TrimEnd('/'), StringComparer.OrdinalIgnoreCase) && !unlock.HasSession(context.Request, open.Epoch)
                        ? Answer(context, StatusCodes.Status401Unauthorized)
                        : next(context);
                }

                if (open is { HasAdmin: false })
                {
                    if (path == "/")
                    {
                        context.Response.Redirect("/setup");
                        return Task.CompletedTask;
                    }

                    if (path.StartsWithSegments("/api"))
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        return context.Response.WriteAsJsonAsync(
                            new ErrorResponse("setup-not-finished", "Setup of this server is not finished."), SquirrelJson.Options);
                    }
                }

                return next(context);
            }
        });
    }

    /// <summary>The gate checks AllowedHosts, so the check that ASP.NET Core adds by itself lets every host through.</summary>
    public static void AddSquirrelSetup(this IServiceCollection services)
    {
        services.AddSingleton<SetupMode>();
        services.AddSingleton<SetupUnlock>();
        services.PostConfigure<HostFilteringOptions>(options => options.AllowedHosts = ["*"]);
    }

    private static Task Answer(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    /// <summary>Read on each request: the address of the server can change (DHCP).</summary>
    private static IPAddress[] OwnAddresses() =>
        [.. NetworkInterface.GetAllNetworkInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => Unmapped(a.Address))];

    private static bool IsForwardingHeader(string name) =>
        name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
        || name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase);

    private static IPAddress Unmapped(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>By the bytes: the zone id of a link-local IPv6 address does not count.</summary>
    private static bool Contains(IEnumerable<IPAddress> addresses, IPAddress address) =>
        addresses.Any(a => Unmapped(a).GetAddressBytes().AsSpan().SequenceEqual(address.GetAddressBytes()));

    private sealed class FixedOptions(HostFilteringOptions options) : IOptionsMonitor<HostFilteringOptions>
    {
        public HostFilteringOptions CurrentValue => options;

        public HostFilteringOptions Get(string? name) => options;

        public IDisposable? OnChange(Action<HostFilteringOptions, string?> listener) => null;
    }
}
