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

/// <summary>Configuration-selected adapters (D28), Data Protection keys (D26), forwarded headers (D38) and /health (D37).</summary>
public static class HostSetup
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Store:Provider = InMemory | Cosmos | Postgres; Queue:Provider = InMemory | StorageQueue | Postgres. Each adapter adds a reachability check.
    /// Postgres uses Postgres:ConnectionString, reports the queue depth and adds a check that no migration is pending.
    /// The host does not migrate the schema: the migration bundle does (D30).
    /// </summary>
    public static void AddSquirrelAdapters(this IServiceCollection services, IConfiguration config)
    {
        var health = services.AddHealthChecks();
        var postgres = config["Store:Provider"] == "Postgres" || config["Queue:Provider"] == "Postgres";
        if (postgres)
        {
            var connectionString = AdapterConfiguration.Required(config, "Postgres:ConnectionString");
            services.AddDbContextFactory<SquirrelDbContext>(options => SquirrelDbContext.Configure(options, connectionString));
        }

        switch (config["Store:Provider"])
        {
            case "InMemory":
                services.AddSingleton<ICaptureStore, InMemoryCaptureStore>();
                health.AddCheck("store", () => HealthCheckResult.Healthy());
                break;
            case "Cosmos":
                services.AddSingleton(_ => AdapterConfiguration.CosmosContainer(config));
                services.AddSingleton<ICaptureStore>(sp => new CosmosCaptureStore(sp.GetRequiredService<Container>()));
                health.Add(Probe("store", sp => ct => sp.GetRequiredService<Container>().ReadContainerAsync(cancellationToken: ct)));
                break;
            case "Postgres":
                services.AddSingleton<ICaptureStore, PostgresCaptureStore>();
                health.Add(Probe("store", PostgresProbe));
                break;
            default:
                throw new InvalidOperationException($"Store:Provider '{config["Store:Provider"]}' is not supported. Use InMemory, Cosmos or Postgres.");
        }

        switch (config["Queue:Provider"])
        {
            case "InMemory":
                services.AddSingleton<IProcessingQueue, InMemoryProcessingQueue>();
                health.AddCheck("queue", () => HealthCheckResult.Healthy());
                break;
            case "StorageQueue":
                services.AddSingleton(_ => AdapterConfiguration.StorageQueue(config));
                services.AddSingleton<IProcessingQueue>(sp => new StorageProcessingQueue(sp.GetRequiredService<QueueClient>(), AdapterConfiguration.StoragePoisonQueue(config)));
                health.Add(Probe("queue", sp => ct => sp.GetRequiredService<QueueClient>().GetPropertiesAsync(ct)));
                break;
            case "Postgres":
                services.AddSingleton<IProcessingQueue, PostgresProcessingQueue>();
                health.Add(Check("queue", PostgresQueueDepth));
                break;
            default:
                throw new InvalidOperationException($"Queue:Provider '{config["Queue:Provider"]}' is not supported. Use InMemory, StorageQueue or Postgres.");
        }

        if (postgres)
        {
            health.Add(Check("migrations", PostgresPendingMigrations));
        }
    }

    /// <summary>
    /// Unhealthy when the root file system has less free space than Health:MinimumFreeDiskMegabytes (default 512).
    /// In the LXC, Postgres, the releases and the backups share that file system.
    /// </summary>
    public static void AddSquirrelDiskCheck(this IServiceCollection services, IConfiguration config)
    {
        var minimum = config.GetValue("Health:MinimumFreeDiskMegabytes", 512L);
        services.AddHealthChecks().AddCheck("disk", () =>
        {
            var free = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory)!).AvailableFreeSpace / (1024 * 1024);
            var data = new Dictionary<string, object> { ["freeMegabytes"] = free, ["minimumMegabytes"] = minimum };
            return free >= minimum ? HealthCheckResult.Healthy(data: data) : HealthCheckResult.Unhealthy(data: data);
        });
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
    /// GET /health: 200 when every check passes, else 503. Body: {"status":"healthy","checks":{"store":"healthy",...},
    /// "data":{"queue":{"depth":0,"poisoned":0},"disk":{...}},"worker":"not configured"}. The worker heartbeat comes with the worker.
    /// </summary>
    public static void MapSquirrelHealth(this WebApplication app) =>
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = (context, report) => context.Response.WriteAsJsonAsync(new
            {
                status = Name(report.Status),
                checks = report.Entries.ToDictionary(entry => entry.Key, entry => Name(entry.Value.Status)),
                data = report.Entries.Where(entry => entry.Value.Data.Count > 0).ToDictionary(entry => entry.Key, entry => entry.Value.Data),
                worker = "not configured",
            }),
        });

    private static string Name(HealthStatus status) => status.ToString().ToLowerInvariant();

    private static Func<CancellationToken, Task> PostgresProbe(IServiceProvider sp) => async ct =>
    {
        await using var db = await sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>().CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT 1", ct);
    };

    /// <summary>Queue depth: jobs not poisoned (visible or leased) and poisoned jobs. Reported, not judged.</summary>
    private static Func<CancellationToken, Task<HealthCheckResult>> PostgresQueueDepth(IServiceProvider sp) => async ct =>
    {
        await using var db = await sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>().CreateDbContextAsync(ct);
        var depth = await db.QueueJobs.CountAsync(job => job.PoisonedAt == null, ct);
        var poisoned = await db.QueueJobs.CountAsync(job => job.PoisonedAt != null, ct);
        return HealthCheckResult.Healthy(data: new Dictionary<string, object> { ["depth"] = depth, ["poisoned"] = poisoned });
    };

    /// <summary>Unhealthy while a migration of this release is not applied. A rolled-back release sees no pending migration (D31).</summary>
    private static Func<CancellationToken, Task<HealthCheckResult>> PostgresPendingMigrations(IServiceProvider sp) => async ct =>
    {
        await using var db = await sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>().CreateDbContextAsync(ct);
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).Count();
        var data = new Dictionary<string, object> { ["pending"] = pending };
        return pending == 0 ? HealthCheckResult.Healthy(data: data) : HealthCheckResult.Unhealthy(data: data);
    };

    private static HealthCheckRegistration Probe(string name, Func<IServiceProvider, Func<CancellationToken, Task>> probe) =>
        Check(name, sp =>
        {
            var run = probe(sp);
            return async ct =>
            {
                await run(ct);
                return HealthCheckResult.Healthy();
            };
        });

    private static HealthCheckRegistration Check(string name, Func<IServiceProvider, Func<CancellationToken, Task<HealthCheckResult>>> check) =>
        new(name, sp => new DelegateCheck(check(sp)), failureStatus: null, tags: null, timeout: ProbeTimeout);

    private sealed class DelegateCheck(Func<CancellationToken, Task<HealthCheckResult>> check) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken) => check(cancellationToken);
    }
}
