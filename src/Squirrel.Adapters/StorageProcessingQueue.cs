using System.Text.Json;
using Azure;
using Azure.Storage.Queues;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// ProcessingQueue adapter: Azure Storage Queue, plain JSON (no base64), message TTL -1 (never expires).
/// Lease = visibility timeout, attempts = dequeue count, lease token = pop receipt. Poisoned messages go to <paramref name="poison"/> (captures-poison).
/// </summary>
public sealed class StorageProcessingQueue(QueueClient client, QueueClient poison) : IProcessingQueue
{
    public static readonly TimeSpan NeverExpires = TimeSpan.FromSeconds(-1);

    // How long poisoning may take between the lease check and the delete.
    private static readonly TimeSpan PoisonLease = TimeSpan.FromSeconds(30);

    public async Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(message, SquirrelJson.Options);
        await client.SendMessageAsync(body, visibilityTimeout: null, timeToLive: NeverExpires, cancellationToken);
    }

    public async Task<QueueJob?> ClaimAsync(TimeSpan lease, CancellationToken cancellationToken)
    {
        var message = (await client.ReceiveMessageAsync(lease, cancellationToken)).Value;
        return message is null
            ? null
            : new QueueJob(message.MessageId, JsonSerializer.Deserialize<ProcessingMessage>(message.MessageText, SquirrelJson.Options)!, (int)message.DequeueCount, message.PopReceipt);
    }

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) =>
        IfLeaseHeld(() => client.DeleteMessageAsync(job.Id, job.LeaseToken, cancellationToken));

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        IfLeaseHeld(() => client.UpdateMessageAsync(job.Id, job.LeaseToken, visibilityTimeout: delay, cancellationToken: cancellationToken));

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) =>
        IfLeaseHeld(async () =>
        {
            // Check the lease first, so a lost lease puts no copy in the poison queue.
            var receipt = (await client.UpdateMessageAsync(job.Id, job.LeaseToken, visibilityTimeout: PoisonLease, cancellationToken: cancellationToken)).Value;
            await poison.SendMessageAsync(JsonSerializer.Serialize(job.Message, SquirrelJson.Options), visibilityTimeout: null, timeToLive: NeverExpires, cancellationToken);
            await client.DeleteMessageAsync(job.Id, receipt.PopReceipt, cancellationToken);
        });

    /// <summary>False when the service says the pop receipt no longer matches (a later receive or update has the message) or the message is gone.</summary>
    private static async Task<bool> IfLeaseHeld(Func<Task> operation)
    {
        try
        {
            await operation();
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404 || ex.ErrorCode == "PopReceiptMismatch")
        {
            return false;
        }
    }
}
