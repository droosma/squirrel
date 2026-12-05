using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Specialized;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// ProcessingQueue adapter: Azure Storage Queue, plain JSON (no base64), message TTL -1 (never expires).
/// Lease = visibility timeout, attempts = dequeue count + priorAttempts, lease token = pop receipt.
/// One queue per lane: the default lane is <paramref name="client"/> (captures), lane x is captures-x, made on an enqueue.
/// Poisoned messages of every lane go to <paramref name="poison"/> (captures-poison). See docs/pipeline-contract.md, "Adapters".
/// </summary>
public sealed class StorageProcessingQueue(QueueClient client, QueueClient poison) : IProcessingQueue
{
    public static readonly TimeSpan NeverExpires = TimeSpan.FromSeconds(-1);

    // How long poisoning or a release may take between the lease check and the delete.
    private static readonly TimeSpan MoveLease = TimeSpan.FromSeconds(30);

    private const string PriorAttempts = "priorAttempts";

    public async Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
    {
        var queue = Queue(message.Lane);
        if (message.Lane is not null)
        {
            await queue.CreateIfNotExistsAsync(cancellationToken: cancellationToken); // a lane queue is made on its first enqueue
        }

        await queue.SendMessageAsync(JsonSerializer.Serialize(message, SquirrelJson.Options), visibilityTimeout: null, timeToLive: NeverExpires, cancellationToken);
    }

    public async Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken)
    {
        try
        {
            var message = (await Queue(lane).ReceiveMessageAsync(lease, cancellationToken)).Value;
            if (message is null)
            {
                return null;
            }

            var prior = JsonNode.Parse(message.MessageText)?[PriorAttempts]?.GetValue<int>() ?? 0;
            var body = JsonSerializer.Deserialize<ProcessingMessage>(message.MessageText, SquirrelJson.Options)!;
            return new QueueJob(message.MessageId, body, (int)message.DequeueCount + prior, message.PopReceipt);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null; // no job was ever queued in this lane, so its queue does not exist
        }
    }

    public async Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken)
    {
        string? receipt = null;
        var held = await IfLeaseHeld(async () =>
            receipt = (await Queue(job).UpdateMessageAsync(job.Id, job.LeaseToken, visibilityTimeout: lease, cancellationToken: cancellationToken)).Value.PopReceipt);
        return held ? job with { LeaseToken = receipt! } : null;
    }

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) =>
        IfLeaseHeld(() => Queue(job).DeleteMessageAsync(job.Id, job.LeaseToken, cancellationToken));

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        IfLeaseHeld(() => Queue(job).UpdateMessageAsync(job.Id, job.LeaseToken, visibilityTimeout: delay, cancellationToken: cancellationToken));

    /// <summary>The dequeue count cannot go down, so a copy with priorAttempts = attempts - 1 replaces the message.</summary>
    public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
        MoveAsync(job, Queue(job), delay, WithPriorAttempts(job.Message, job.Attempts - 1), cancellationToken);

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) =>
        MoveAsync(job, poison, null, JsonSerializer.Serialize(job.Message, SquirrelJson.Options), cancellationToken);

    /// <summary>Sums the approximate counts (visible and invisible messages) of the default queue and every lane queue.</summary>
    public async Task<bool> IsEmptyAsync(CancellationToken cancellationToken)
    {
        var service = client.GetParentQueueServiceClient();
        await foreach (var queue in service.GetQueuesAsync(prefix: client.Name, cancellationToken: cancellationToken))
        {
            if (queue.Name != client.Name && (queue.Name == poison.Name || !queue.Name.StartsWith(client.Name + "-", StringComparison.Ordinal)))
            {
                continue;
            }

            if ((await service.GetQueueClient(queue.Name).GetPropertiesAsync(cancellationToken)).Value.ApproximateMessagesCount > 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Checks the lease first (an update), then sends the copy to <paramref name="target"/>, then deletes the claimed message.</summary>
    private Task<bool> MoveAsync(QueueJob job, QueueClient target, TimeSpan? delay, string body, CancellationToken cancellationToken) =>
        IfLeaseHeld(async () =>
        {
            var source = Queue(job);
            var receipt = (await source.UpdateMessageAsync(job.Id, job.LeaseToken, visibilityTimeout: MoveLease, cancellationToken: cancellationToken)).Value;
            await target.SendMessageAsync(body, visibilityTimeout: delay, timeToLive: NeverExpires, cancellationToken);
            await source.DeleteMessageAsync(job.Id, receipt.PopReceipt, cancellationToken);
        });

    private static string WithPriorAttempts(ProcessingMessage message, int prior)
    {
        var body = JsonSerializer.SerializeToNode(message, SquirrelJson.Options)!.AsObject();
        body[PriorAttempts] = prior;
        return body.ToJsonString();
    }

    private QueueClient Queue(QueueJob job) => Queue(job.Message.Lane);

    private QueueClient Queue(string? lane) =>
        lane is null ? client : client.GetParentQueueServiceClient().GetQueueClient(LaneQueueName(lane));

    private string LaneQueueName(string lane) =>
        QueueLanes.IsValid(lane) ? $"{client.Name}-{lane}" : throw new ArgumentException($"'{lane}' is not a valid lane name.", nameof(lane));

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
