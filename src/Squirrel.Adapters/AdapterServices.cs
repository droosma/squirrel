using Azure.Storage.Queues;
using Microsoft.Azure.Cosmos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>The configuration-selected adapters (D28). The web host and the worker use the same keys.</summary>
public static class AdapterServices
{
    private static bool IsReadOnly(IConfiguration config) => config["Postgres:ReadOnly"] == "true";

    /// <summary>
    /// Store:Provider = InMemory | Cosmos | Postgres; Queue:Provider = InMemory | StorageQueue | Postgres. Postgres uses Postgres:ConnectionString.
    /// Registers ICaptureStore, IProcessingQueue and, for InMemory and Postgres, IContentStore, IStepStore, IKnowledgeStore, IHeartbeatStore and IAccessTokenStore.
    /// InMemory and Postgres also register IRecallStore (D102, D103); Cosmos has none: Azure is a capture-only target (D47).
    /// InMemory and Postgres also register IReadingQueueStore (D104).
    /// InMemory and Postgres also register IAskStore (D108).
    /// InMemory and Postgres also register IResearchStore (D809).
    /// InMemory and Postgres also register ILearningStore (D928) and IExtractStore.
    /// Every provider registers the default ExtractKinds, unless the host registered a list before.
    /// InMemory and Postgres also register IUserStore (D113), IUserLogins (D1030) and IUserDataStore (D116).
    /// InMemory and Postgres also register ISettingsStore (D118).
    /// InMemory and Postgres also register IVaultStore.
    /// InMemory and Postgres also register ISetupStore (D124).
    /// No host changes the schema: the migration bundle does (D30).
    /// </summary>
    public static void AddSquirrelStorage(this IServiceCollection services, IConfiguration config)
    {
        if (config["Store:Provider"] == "Postgres" || config["Queue:Provider"] == "Postgres")
        {
            var connectionString = AdapterConfiguration.Required(config, "Postgres:ConnectionString");
            if (IsReadOnly(config))
            {
                connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Options = "-c default_transaction_read_only=on" }.ConnectionString;
            }
            services.AddDbContextFactory<SquirrelDbContext>(options => SquirrelDbContext.Configure(options, connectionString));
        }

        services.TryAddSingleton(ExtractKinds.Default);
        Func<CancellationToken, Task<SettingsCipher?>> cipher = ct => StoredSettings.ReadCipherAsync(config, ct);

        switch (config["Store:Provider"])
        {
            case "InMemory":
                services.AddSingleton<InMemoryCaptureStore>();
                services.AddSingleton<ICaptureStore>(sp => sp.GetRequiredService<InMemoryCaptureStore>());
                services.AddSingleton<IContentStore>(sp => sp.GetRequiredService<InMemoryCaptureStore>());
                services.AddSingleton<IStepStore>(sp => sp.GetRequiredService<InMemoryCaptureStore>());
                services.AddSingleton<InMemoryKnowledgeStore>(sp => new InMemoryKnowledgeStore(sp.GetRequiredService<InMemoryCaptureStore>()));
                services.AddSingleton<IKnowledgeStore>(sp => sp.GetRequiredService<InMemoryKnowledgeStore>());
                services.AddSingleton<InMemoryLearningStore>(sp => new InMemoryLearningStore(sp.GetRequiredService<InMemoryCaptureStore>(),
                    sp.GetRequiredService<InMemoryKnowledgeStore>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<ILearningStore>(sp => sp.GetRequiredService<InMemoryLearningStore>());
                services.AddSingleton<IOverviewStore>(sp => new InMemoryOverviewStore(sp.GetRequiredService<InMemoryCaptureStore>(), sp.GetRequiredService<InMemoryKnowledgeStore>()));
                services.AddSingleton<IExtractStore>(sp => new InMemoryExtractStore(sp.GetRequiredService<InMemoryCaptureStore>()));
                services.AddSingleton<IRecallStore>(sp => new InMemoryRecallStore(sp.GetRequiredService<InMemoryCaptureStore>(), sp.GetRequiredService<InMemoryKnowledgeStore>()));
                services.AddSingleton<IReadingQueueStore>(sp => new InMemoryReadingQueueStore(sp.GetRequiredService<InMemoryCaptureStore>(),
                    sp.GetRequiredService<InMemoryKnowledgeStore>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IAskStore>(sp => new InMemoryAskStore(sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IResearchStore>(sp => new InMemoryResearchStore(sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IHeartbeatStore, InMemoryHeartbeatStore>();
                services.AddSingleton<IAccessTokenStore, InMemoryAccessTokenStore>();
                services.AddSingleton<IUserStore>(sp => new InMemoryUserStore(sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IUserLogins>(sp => (InMemoryUserStore)sp.GetRequiredService<IUserStore>());
                services.AddSingleton<ISettingsStore, InMemorySettingsStore>();
                services.AddSingleton<ISetupStore>(sp => new InMemorySetupStore(sp.GetService<TimeProvider>() ?? TimeProvider.System,
                    (InMemoryUserStore)sp.GetRequiredService<IUserStore>(), (InMemorySettingsStore)sp.GetRequiredService<ISettingsStore>()));
                services.AddSingleton<IVaultStore>(_ => new InMemoryVaultStore(cipher));
                services.AddSingleton<IUserDataStore>(sp => new InMemoryUserDataStore(sp.GetRequiredService<InMemoryCaptureStore>(),
                    sp.GetRequiredService<InMemoryKnowledgeStore>(), (InMemoryReadingQueueStore)sp.GetRequiredService<IReadingQueueStore>(),
                    (InMemoryAskStore)sp.GetRequiredService<IAskStore>(),
                    (InMemoryResearchStore)sp.GetRequiredService<IResearchStore>(), (InMemoryAccessTokenStore)sp.GetRequiredService<IAccessTokenStore>(),
                    (InMemoryLearningStore)sp.GetRequiredService<ILearningStore>(), (InMemoryVaultStore)sp.GetRequiredService<IVaultStore>(),
                    sp.GetService<IProcessingQueue>() as InMemoryProcessingQueue,
                    sp.GetService<IUserStore>() as InMemoryUserStore, sp.GetService<TimeProvider>() ?? TimeProvider.System));
                break;
            case "Cosmos":
                services.AddSingleton(_ => AdapterConfiguration.CosmosContainer(config));
                services.AddSingleton<ICaptureStore>(sp => new CosmosCaptureStore(sp.GetRequiredService<Container>()));
                break;
            case "Postgres":
                services.AddSingleton<ICaptureStore, PostgresCaptureStore>();
                services.AddSingleton<IContentStore, PostgresContentStore>();
                services.AddSingleton<IStepStore, PostgresStepStore>();
                services.AddSingleton<IKnowledgeStore, PostgresKnowledgeStore>();
                services.AddSingleton<IRecallStore, PostgresRecallStore>();
                services.AddSingleton<IOverviewStore, PostgresOverviewStore>();
                services.AddSingleton<IExtractStore, PostgresExtractStore>();
                services.AddSingleton<ILearningStore>(sp => new PostgresLearningStore(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System, IsReadOnly(config)));
                services.AddSingleton<IReadingQueueStore>(sp => new PostgresReadingQueueStore(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IAskStore>(sp => new PostgresAskStore(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IResearchStore>(sp => new PostgresResearchStore(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IHeartbeatStore, PostgresHeartbeatStore>();
                services.AddSingleton<IAccessTokenStore, PostgresAccessTokenStore>();
                services.AddSingleton<IUserStore, PostgresUserStore>();
                services.AddSingleton<IUserLogins>(sp => new PostgresUserLogins(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<ISettingsStore, PostgresSettingsStore>();
                services.AddSingleton<ISetupStore>(sp => new PostgresSetupStore(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System));
                services.AddSingleton<IVaultStore>(sp => new PostgresVaultStore(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(), cipher));
                services.AddSingleton<IUserDataStore>(sp => new PostgresUserDataStore(sp.GetRequiredService<IDbContextFactory<SquirrelDbContext>>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System, cipher));
                break;
            default:
                throw new InvalidOperationException($"Store:Provider '{config["Store:Provider"]}' is not supported. Use InMemory, Cosmos or Postgres.");
        }

        switch (config["Queue:Provider"])
        {
            case "InMemory":
                services.AddSingleton<InMemoryProcessingQueue>();
                services.AddSingleton<IProcessingQueue>(sp => sp.GetRequiredService<InMemoryProcessingQueue>());
                services.AddSingleton<IJobQueries>(sp => sp.GetRequiredService<InMemoryProcessingQueue>());
                break;
            case "StorageQueue":
                services.AddSingleton(_ => AdapterConfiguration.StorageQueue(config));
                services.AddSingleton<IProcessingQueue>(sp => new StorageProcessingQueue(sp.GetRequiredService<QueueClient>(), AdapterConfiguration.StoragePoisonQueue(config)));
                break;
            case "Postgres":
                services.AddSingleton<PostgresProcessingQueue>();
                services.AddSingleton<IProcessingQueue>(sp => sp.GetRequiredService<PostgresProcessingQueue>());
                services.AddSingleton<IJobQueries>(sp => sp.GetRequiredService<PostgresProcessingQueue>());
                break;
            default:
                throw new InvalidOperationException($"Queue:Provider '{config["Queue:Provider"]}' is not supported. Use InMemory, StorageQueue or Postgres.");
        }
    }
}
