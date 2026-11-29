using System.Net;
using Azure.Storage.Queues;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>Configuration-selected adapters (D28), Data Protection keys (D26), forwarded headers (D38) and /health.</summary>
public static class HostSetup
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The configuration-selected adapters (<see cref="AdapterServices.AddSquirrelStorage"/>), each with a reachability check for /health.
    /// The host does not migrate the schema: the migration bundle does (D30).
    /// </summary>
    public static void AddSquirrelAdapters(this IServiceCollection services, IConfiguration config)
    {
        services.AddSquirrelStorage(config);
        var health = services.AddHealthChecks();
        health.Add(config["Store:Provider"] switch
        {
            "Cosmos" => Probe("store", sp => ct => sp.GetRequiredService<Container>().ReadContainerAsync(cancellationToken: ct)),
            "Postgres" => Probe("store", PostgresProbe),
            _ => Probe("store", _ => _ => Task.CompletedTask),
        });
        health.Add(config["Queue:Provider"] switch
        {
            "StorageQueue" => Probe("queue", sp => ct => sp.GetRequiredService<QueueClient>().GetPropertiesAsync(ct)),
            "Postgres" => Probe("queue", PostgresProbe),
            _ => Probe("queue", _ => _ => Task.CompletedTask),
        });
        if (config["Store:Provider"] == "Postgres")
        {
            // The worker runs next to the web host only on the self-hosted target (D47).
            health.Add(new HealthCheckRegistration(
                "worker", sp => new WorkerCheck(sp.GetRequiredService<IHeartbeatStore>(), sp.GetService<TimeProvider>() ?? TimeProvider.System),
                failureStatus: null, tags: null, timeout: ProbeTimeout));
        }
    }

    /// <summary>
    /// The cookie keys must survive restarts, or every login ends. With Store:Provider = Postgres they go to the data_protection_keys table.
    /// Else to the folder DataProtection:KeysPath. Without either, ASP.NET Core uses its default key folder.
    /// </summary>
    public static void AddSquirrelDataProtection(this IServiceCollection services, IConfiguration config)
    {
        var dataProtection = services.AddDataProtection().SetApplicationName("squirrel");
        if (config["Store:Provider"] == "Postgres")
        {
            dataProtection.PersistKeysToDbContext<SquirrelDbContext>();
        }
        else if (config["DataProtection:KeysPath"] is { Length: > 0 } path)
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(path));
        }
    }

    /// <summary>
    /// X-Forwarded-For/Proto/Host count only from the addresses in ReverseProxy:KnownProxies (the nginx address).
    /// No address means no forwarded headers: ASP.NET Core trusts every sender when both known lists are empty.
    /// </summary>
    public static void AddSquirrelForwardedHeaders(this IServiceCollection services, IConfiguration config)
    {
        var proxies = config.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [];
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = proxies.Length == 0
                ? ForwardedHeaders.None
                : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var proxy in proxies)
            {
                options.KnownProxies.Add(IPAddress.Parse(proxy));
            }
        });
    }

    /// <summary>
    /// GET /health: 200 when every check passes or is degraded, else 503. Body: {"status":"healthy"}. A caller on loopback or on the allow-list
    /// also gets the checks (SEC-6) and, on Postgres, the worker heartbeat (D37; null when no worker ever wrote one or the store is down):
    /// {"status":"healthy","checks":{"store":"healthy","queue":"healthy","worker":"healthy"},"worker":{"lastBeatAt":"...","ageSeconds":12}}.
    /// </summary>
    public static void MapSquirrelHealth(this WebApplication app) =>
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = (context, report) => context.Response.WriteAsJsonAsync<object>(!ShowHealthDetails(context)
                ? new { status = Name(report.Status) }
                : report.Entries.TryGetValue("worker", out var worker)
                    ? new { status = Name(report.Status), checks = Checks(report), worker = worker.Data.Count > 0 ? worker.Data : null }
                    : new { status = Name(report.Status), checks = Checks(report) }),
        });

    /// <summary>Loopback (the installer and update scripts on the LXC) or a logged-in user on the allow-list.</summary>
    private static bool ShowHealthDetails(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip)
        || context.RequestServices.GetRequiredService<AllowList>().Check(SquirrelAuth.Caller(context.User)) == Access.Allowed;

    private static string Name(HealthStatus status) => status.ToString().ToLowerInvariant();

    private static Dictionary<string, string> Checks(HealthReport report) => report.Entries.ToDictionary(entry => entry.Key, entry => Name(entry.Value.Status));

    private static Func<CancellationToken, Task> PostgresProbe(IServiceProvider sp) => async ct =>
    {
        await using var db = await sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>().CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
    };

    /// <summary>Healthy when the latest worker heartbeat is at most WorkerHeartbeat.MaxAge old, else degraded (also with no beat).</summary>
    public sealed class WorkerCheck(IHeartbeatStore heartbeats, TimeProvider time) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            if (await heartbeats.LastBeatAsync(WorkerHeartbeat.Pipeline, cancellationToken) is not { } last)
            {
                return HealthCheckResult.Degraded("No worker heartbeat.");
            }

            var age = time.GetUtcNow() - last;
            var data = new Dictionary<string, object> { ["lastBeatAt"] = CaptureValidator.FormatTimestamp(last), ["ageSeconds"] = (long)age.TotalSeconds };
            return age <= WorkerHeartbeat.MaxAge ? HealthCheckResult.Healthy(data: data) : HealthCheckResult.Degraded("The worker heartbeat is stale.", data: data);
        }
    }

    private static HealthCheckRegistration Probe(string name, Func<IServiceProvider, Func<CancellationToken, Task>> probe) =>
        new(name, sp => new ProbeCheck(probe(sp)), failureStatus: null, tags: null, timeout: ProbeTimeout);

    private sealed class ProbeCheck(Func<CancellationToken, Task> probe) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            await probe(cancellationToken);
            return HealthCheckResult.Healthy();
        }
    }
}
