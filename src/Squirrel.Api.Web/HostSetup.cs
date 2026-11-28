using System.Net;
using Azure.Storage.Queues;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>Configuration-selected adapters (D28), Data Protection keys (D26), forwarded headers (D38) and /health.</summary>
public static class HostSetup
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Store:Provider = InMemory | Cosmos; Queue:Provider = InMemory | StorageQueue. Each adapter adds a reachability check.</summary>
    public static void AddSquirrelAdapters(this IServiceCollection services, IConfiguration config)
    {
        var health = services.AddHealthChecks();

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
            default:
                throw new InvalidOperationException($"Store:Provider '{config["Store:Provider"]}' is not supported. Use InMemory or Cosmos.");
        }

        switch (config["Queue:Provider"])
        {
            case "InMemory":
                services.AddSingleton<IProcessingQueue, InMemoryProcessingQueue>();
                health.AddCheck("queue", () => HealthCheckResult.Healthy());
                break;
            case "StorageQueue":
                services.AddSingleton(_ => AdapterConfiguration.StorageQueue(config));
                services.AddSingleton<IProcessingQueue>(sp => new StorageProcessingQueue(sp.GetRequiredService<QueueClient>()));
                health.Add(Probe("queue", sp => ct => sp.GetRequiredService<QueueClient>().GetPropertiesAsync(ct)));
                break;
            default:
                throw new InvalidOperationException($"Queue:Provider '{config["Queue:Provider"]}' is not supported. Use InMemory or StorageQueue.");
        }
    }

    /// <summary>
    /// The cookie keys must survive restarts, or every login ends. S1: a folder (DataProtection:KeysPath).
    /// S2 adds a Postgres key store here. Without a path, ASP.NET Core uses its default key folder.
    /// </summary>
    public static void AddSquirrelDataProtection(this IServiceCollection services, IConfiguration config)
    {
        var dataProtection = services.AddDataProtection().SetApplicationName("squirrel");
        if (config["DataProtection:KeysPath"] is { Length: > 0 } path)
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

    /// <summary>GET /health: 200 when every check passes, else 503. Body: {"status":"healthy","checks":{"store":"healthy","queue":"healthy"}}.</summary>
    public static void MapSquirrelHealth(this WebApplication app) =>
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = (context, report) => context.Response.WriteAsJsonAsync(new
            {
                status = Name(report.Status),
                checks = report.Entries.ToDictionary(entry => entry.Key, entry => Name(entry.Value.Status)),
            }),
        });

    private static string Name(HealthStatus status) => status.ToString().ToLowerInvariant();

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
