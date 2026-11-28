using System.Text.Json;
using Azure.Storage.Queues;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>ProcessingQueue adapter: Azure Storage Queue, plain JSON (no base64), message TTL -1 (never expires).</summary>
public sealed class StorageProcessingQueue(QueueClient client) : IProcessingQueue
{
    public static readonly TimeSpan NeverExpires = TimeSpan.FromSeconds(-1);

    public async Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(message, SquirrelJson.Options);
        await client.SendMessageAsync(body, visibilityTimeout: null, timeToLive: NeverExpires, cancellationToken);
    }
}
