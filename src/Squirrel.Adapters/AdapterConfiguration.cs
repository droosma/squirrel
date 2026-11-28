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
    public static QueueClient StorageQueue(IConfiguration config) =>
        new(Required(config, "Storage:ConnectionString"), config["Storage:QueueName"] ?? "captures",
            new QueueClientOptions { MessageEncoding = QueueMessageEncoding.None });

    public static string Required(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Configuration value '{key}' is missing.");
}
