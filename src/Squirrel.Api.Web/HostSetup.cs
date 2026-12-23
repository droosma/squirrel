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
    /// The configuration-selected adapters (<see cref="AdapterServices.AddSquirrelStorage"/>), each with a reachability check for /health.
    /// Postgres also reports the queue depth and adds a check that no migration is pending.
    /// The host does not migrate the schema: the migration bundle does (D30).
    /// </summary>
    public static void AddSquirrelAdapters(this IServiceCollection services, IConfiguration config)
    {
        services.AddSquirrelStorage(config);
        var health = services.AddHealthChecks();
        CacheHealth(services);
        health.Add(config["Store:Provider"] switch
        {
            "Cosmos" => Probe("store", sp => ct => sp.GetRequiredService<Container>().ReadContainerAsync(cancellationToken: ct)),
            "Postgres" => Probe("store", PostgresProbe),
            _ => Probe("store", _ => _ => Task.CompletedTask),
        });
        health.Add(config["Queue:Provider"] switch
        {
            "StorageQueue" => Probe("queue", sp => ct => sp.GetRequiredService<QueueClient>().GetPropertiesAsync(ct)),
            "Postgres" => Check("queue", PostgresQueueDepth),
            _ => Probe("queue", _ => _ => Task.CompletedTask),
        });
        if (config["Store:Provider"] == "Postgres" || config["Queue:Provider"] == "Postgres")
        {
            health.Add(Check("migrations", PostgresPendingMigrations));
        }

        if (config["Store:Provider"] == "Postgres")
        {
            // The worker runs next to the web host only on the self-hosted target (D47).
            health.Add(new HealthCheckRegistration(
                "worker", sp => new WorkerCheck(sp.GetRequiredService<IHeartbeatStore>(), sp.GetService<TimeProvider>() ?? TimeProvider.System),
                failureStatus: null, tags: null, timeout: ProbeTimeout));
        }
    }

    /// <summary>The public /health must not be a cheap way to load the database: the report is reused for <see cref="HealthCache.Window"/>.</summary>
    private static void CacheHealth(IServiceCollection services)
    {
        var inner = services.Single(d => d.ServiceType == typeof(HealthCheckService));
        services.Remove(inner);
        services.AddSingleton<HealthCheckService>(sp => new HealthCache(
            (HealthCheckService)ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!), sp.GetService<TimeProvider>() ?? TimeProvider.System));
    }

    /// <summary>Runs the checks at most once per <see cref="Window"/>; callers inside the window, also concurrent ones, share one report.</summary>
    public sealed class HealthCache(HealthCheckService inner, TimeProvider time) : HealthCheckService
    {
        public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
        private readonly object gate = new();
        private (DateTimeOffset At, Task<HealthReport> Report)? cached;

        public override Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                var now = time.GetUtcNow();
                if (cached is not { } hit || now - hit.At >= Window || hit.Report.IsFaulted || hit.Report.IsCanceled)
                {
                    // The checks have their own timeout; a caller's cancellation must not fail the shared run.
                    hit = (now, inner.CheckHealthAsync(predicate, CancellationToken.None));
                    cached = hit;
                }

                return hit.Report.WaitAsync(cancellationToken);
            }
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
        var proxies = KnownProxies(config);
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = proxies.Count == 0
                ? ForwardedHeaders.None
                : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var proxy in proxies)
            {
                options.KnownProxies.Add(proxy);
            }
        });
    }

    /// <summary>The addresses of the reverse proxy (ReverseProxy:KnownProxies).</summary>
    public static IReadOnlyList<IPAddress> KnownProxies(IConfiguration config) =>
        [.. (config.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? []).Select(IPAddress.Parse)];

    /// <summary>
    /// GET /health: 200 when every check passes or is degraded, else 503. Body: {"status":"healthy"}. A caller on loopback or on the allow-list
    /// also gets the checks (SEC-6), the check data (disk; on Postgres the queue depth and pending migrations) and, on Postgres,
    /// the worker heartbeat (D37; null when no worker ever wrote one or the store is down):
    /// {"status":"healthy","checks":{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"healthy","disk":"healthy"},
    /// "data":{"queue":{"depth":0,"poisoned":0},"migrations":{"pending":0},"disk":{...}},"worker":{"lastBeatAt":"...","ageSeconds":12}}.
    /// </summary>
    public static void MapSquirrelHealth(this WebApplication app) =>
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = (context, report) => context.Response.WriteAsJsonAsync(
                ShowHealthDetails(context) ? Details(report) : new Dictionary<string, object?> { ["status"] = Name(report.Status) }),
        });

    private static Dictionary<string, object?> Details(HealthReport report)
    {
        var body = new Dictionary<string, object?>
        {
            ["status"] = Name(report.Status),
            ["checks"] = report.Entries.ToDictionary(entry => entry.Key, entry => Name(entry.Value.Status)),
            ["data"] = report.Entries.Where(entry => entry.Key != "worker" && entry.Value.Data.Count > 0).ToDictionary(entry => entry.Key, entry => entry.Value.Data),
        };
        if (report.Entries.TryGetValue("worker", out var worker))
        {
            body["worker"] = worker.Data.Count > 0 ? worker.Data : null;
        }

        return body;
    }

    /// <summary>Loopback (the installer and update scripts on the LXC) or a logged-in user on the allow-list.</summary>
    private static bool ShowHealthDetails(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip)
        || context.RequestServices.GetRequiredService<IAccessPolicy>().Check(SquirrelAuth.Caller(context.User)) == Access.Allowed;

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

    /// <summary>Healthy when the latest worker heartbeat is at most WorkerHeartbeat.MaxAge old, else degraded (also with no beat).</summary>
    public sealed class WorkerCheck(IHeartbeatStore heartbeats, TimeProvider time) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
        {
            if (await heartbeats.LastBeatAsync(WorkerHeartbeat.Pipeline, cancellationToken) is not { } beat)
            {
                return HealthCheckResult.Degraded("No worker heartbeat.");
            }

            var age = time.GetUtcNow() - beat.At;
            var data = new Dictionary<string, object> { ["lastBeatAt"] = CaptureValidator.FormatTimestamp(beat.At), ["ageSeconds"] = (long)age.TotalSeconds };
            if (beat.Media is { } media)
            {
                data["media"] = media.State.ToString().ToLowerInvariant();
                if (media.Reason is { } reason)
                {
                    data["mediaReason"] = reason;
                }
            }

            return age <= WorkerHeartbeat.MaxAge ? HealthCheckResult.Healthy(data: data) : HealthCheckResult.Degraded("The worker heartbeat is stale.", data: data);
        }
    }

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
