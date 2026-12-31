using System.Net;
using System.Net.NetworkInformation;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// The IP addresses of this server, read on each call. It throws <see cref="NetworkInformationException"/> when they cannot be read.
/// </summary>
public delegate IReadOnlyCollection<IPAddress> OwnAddresses();

/// <summary>The addresses of the network interfaces, as the system gives them.</summary>
public delegate IEnumerable<IPAddress> InterfaceAddresses();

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
        ["/setup/state", "/setup/settings", "/setup/check", "/setup/public-check", "/setup/apply", "/setup/claim", "/setup/import", "/setup/import/file"];

    /// <summary>
    /// A direct request from the local network: a private or link-local peer that is not a proxy, no Forwarded, X-Forwarded-* or
    /// X-Real-IP header, and one of the server's own IP addresses as host. A host name never passes, which stops DNS rebinding.
    /// </summary>
    public static bool IsDirect(HttpRequest request, IPAddress? peer, IReadOnlyCollection<IPAddress> own, IReadOnlyCollection<IPAddress> proxies) =>
        IsDirect(request, peer, () => own, proxies);

    /// <summary>
    /// The same rule. The own addresses are read only for a request that passes every other check. When they cannot be read,
    /// the request is not direct.
    /// </summary>
    public static bool IsDirect(HttpRequest request, IPAddress? peer, Func<IReadOnlyCollection<IPAddress>> own, IReadOnlyCollection<IPAddress> proxies)
    {
        if (peer is null)
        {
            return false;
        }

        var address = Unmapped(peer);
        if (!LocalNetworks.Any(network => network.Contains(address))
            || Contains(proxies, address)
            || request.Headers.Keys.Any(IsForwardingHeader)
            || !IPAddress.TryParse(request.Host.Host, out var host))
        {
            return false;
        }

        try
        {
            return Contains(own(), Unmapped(host));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    /// <summary>/setup, everything under it and the static file of the page.</summary>
    private static bool IsSetupPath(HttpRequest request, out PathString path)
    {
        // The static files ignore extra slashes at the start, so "//setup.html" is the setup page too.
        path = new PathString("/" + request.Path.Value?.TrimStart('/'));
        return path.StartsWithSegments("/setup") || path.Equals("/setup.html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>For a host that cannot run setup: the page is in the web root, so every setup path gets 404.</summary>
    public static void UseSquirrelNoSetup(this WebApplication app) =>
        app.Use((context, next) => IsSetupPath(context.Request, out _) ? Answer(context, StatusCodes.Status404NotFound) : next(context));

    /// <summary>
    /// While setup is open: the local network reaches /setup, "/" goes there and /api/* answers 503, both only without an active admin.
    /// Every other request for setup gets 404, also with a host name that AllowedHosts does not list. Also takes over the AllowedHosts check, because the server's own IP addresses
    /// are accepted as host names while setup is open.
    /// </summary>
    public static void UseSquirrelSetupGate(this WebApplication app)
    {
        var mode = app.Services.GetRequiredService<SetupMode>();
        var unlock = app.Services.GetRequiredService<SetupUnlock>();
        var tickets = app.Services.GetRequiredService<SetupTickets>();
        var imports = app.Services.GetRequiredService<ImportEndpoints>();
        var own = app.Services.GetRequiredService<OwnAddresses>();
        var proxies = HostSetup.KnownProxies(app.Configuration);
        var allowedHosts = app.Configuration["AllowedHosts"]?.Split(';', StringSplitOptions.RemoveEmptyEntries);
        var hostOptions = new FixedOptions(new HostFilteringOptions { AllowedHosts = allowedHosts is { Length: > 0 } ? allowedHosts : ["*"] });
        var hostLogger = app.Services.GetRequiredService<ILogger<HostFilteringMiddleware>>();

        app.Use(next =>
        {
            var hostFiltering = new HostFilteringMiddleware(Gate, hostLogger, hostOptions);
            return async context =>
            {
                // The one setup route that also passes through nginx: anyone with an unused nonce, with any host name.
                if (PublicCheckNonce(context.Request) is { } nonce && tickets.IsUnused(nonce)
                    && (tickets.IsOfAdmin(nonce) || await mode.OpenAsync(context.RequestAborted) is not null)
                    && tickets.TryRecordPublicCheck(nonce, context.Connection.RemoteIpAddress, context.Request, proxies))
                {
                    if (tickets.LastPublicCheck() is { Result: "ok" })
                    {
                        ProxyTrial.Confirm(app.Configuration, proxies, app.Logger);
                    }

                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await context.Response.WriteAsync(SetupEndpoints.PublicCheckPage, context.RequestAborted);
                    return;
                }

                var direct = IsDirect(context.Request, context.Connection.RemoteIpAddress, () => own(), proxies);
                // A good import ends setup and replaces its session, so the state has the cookie of the import.
                if (direct && IsImportState(context.Request) && imports.HasSession(context.Request))
                {
                    context.Response.Headers.CacheControl = "no-store";
                    await next(context);
                    return;
                }

                var open = direct ? await mode.OpenAsync(context.RequestAborted) : null;
                // Before the host check, which would answer 400 for a host name that AllowedHosts does not list.
                if (open is null && IsSetupPath(context.Request, out _))
                {
                    await Answer(context, StatusCodes.Status404NotFound);
                    return;
                }

                context.Features.Set(open);
                await (open is null ? hostFiltering.Invoke(context) : Gate(context));
            };

            Task Gate(HttpContext context)
            {
                var open = context.Features.Get<OpenSetup>();
                if (IsSetupPath(context.Request, out var path))
                {
                    // Import never replaces the data of a server with an admin (D882).
                    if (open is { HasAdmin: true } && path.StartsWithSegments("/setup/import"))
                    {
                        return Answer(context, StatusCodes.Status404NotFound);
                    }

                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers.CacheControl = "no-store";
                        return Task.CompletedTask;
                    });
                    return SessionPaths.Contains(path.Value!.TrimEnd('/'), StringComparer.OrdinalIgnoreCase) && !unlock.HasSession(context.Request, open!.Epoch)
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
        services.AddSingleton<SetupTickets>();
        services.AddSingleton<SetupClaim>();
        services.AddSingleton<TransferDisk>();
        services.AddSingleton<ImportEndpoints>();
        services.PostConfigure<HostFilteringOptions>(options => options.AllowedHosts = ["*"]);
        services.AddSquirrelOwnAddresses();
    }

    /// <summary>The one reader of the own addresses, for the gate and the settings.</summary>
    public static void AddSquirrelOwnAddresses(this IServiceCollection services)
    {
        services.TryAddSingleton<InterfaceAddresses>(ReadInterfaces);
        services.TryAddSingleton<OwnAddresses>(provider =>
        {
            var read = provider.GetRequiredService<InterfaceAddresses>();
            var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SetupGate));
            return () => ReadOwn(read, logger);
        });
    }

    private static bool IsImportState(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && IsSetupPath(request, out var path) && path.Equals("/setup/import", StringComparison.OrdinalIgnoreCase);

    /// <summary>The nonce of <c>GET /setup/public-check/{nonce}</c>, else null.</summary>
    private static string? PublicCheckNonce(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && IsSetupPath(request, out var path)
        && path.StartsWithSegments("/setup/public-check", out var rest) && rest.Value?.Trim('/') is { Length: > 0 } nonce
            ? nonce
            : null;

    private static Task Answer(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    private static IEnumerable<IPAddress> ReadInterfaces() =>
        NetworkInterface.GetAllNetworkInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address);

    /// <summary>
    /// Read on each request: the address of the server can change (DHCP). A list that changes during the read, for example when a
    /// container stops, gives an error; .NET on Linux then also throws <see cref="ArgumentException"/>.
    /// </summary>
    private static IPAddress[] ReadOwn(InterfaceAddresses read, ILogger logger)
    {
        Exception? first = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return [.. read().Select(Unmapped)];
            }
            catch (Exception error) when (error is NetworkInformationException or ArgumentException)
            {
                first ??= error;
            }
        }

        logger.LogWarning(first, "Cannot read the addresses of this server.");
        throw new NetworkInformationException();
    }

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
