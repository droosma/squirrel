using Azure.Storage.Queues;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;

namespace Squirrel.Adapters;

/// <summary>Builds the Azure clients from configuration. Both hosts use the same keys (Cosmos:*, Storage:*).</summary>
public static class AdapterConfiguration
{
    /// <summary>The items container from Cosmos:ConnectionString, Cosmos:ConnectionMode, Cosmos:DatabaseName and Cosmos:ContainerName.</summary>
    public static Container CosmosContainer(IConfiguration config) =>
        new CosmosClient(Required(config, "Cosmos:ConnectionString"), CosmosCaptureStore.ClientOptions(config["Cosmos:ConnectionMode"]))
            .GetContainer(config["Cosmos:DatabaseName"] ?? "squirrel", config["Cosmos:ContainerName"] ?? "items");

    /// <summary>The queue client from Storage:ConnectionString and Storage:QueueName. Messages are plain text (no base64).</summary>
    public static QueueClient StorageQueue(IConfiguration config) => Queue(config, config["Storage:QueueName"] ?? "captures");

    /// <summary>The poison queue: the queue name plus "-poison" (captures-poison).</summary>
    public static QueueClient StoragePoisonQueue(IConfiguration config) => Queue(config, (config["Storage:QueueName"] ?? "captures") + "-poison");

    /// <summary>The Storage Queue adapter with both queues.</summary>
    public static StorageProcessingQueue StorageProcessingQueue(IConfiguration config) => new(StorageQueue(config), StoragePoisonQueue(config));

    private static QueueClient Queue(IConfiguration config, string name) =>
        new(Required(config, "Storage:ConnectionString"), name, new QueueClientOptions { MessageEncoding = QueueMessageEncoding.None });

    public static string Required(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Configuration value '{key}' is missing.");
}
