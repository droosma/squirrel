using Squirrel.Core;

namespace Squirrel.Worker;

public sealed class VaultSyncSchedule(IVaultStore store, IProcessingQueue queue, IJobQueries jobs, WorkerOptions options, TimeProvider time,
    ILogger<VaultSyncSchedule> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!QueueLanes.Parse(options.Lanes).Contains(QueueLanes.Knowledge))
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "The notes could not be queued; trying again in {Interval}.", Interval);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        foreach (var connection in await store.ListConnectionsAsync(cancellationToken))
        {
            if (connection.Trouble is VaultTrouble.SignedOut or VaultTrouble.Refused
                || (connection.Trouble == VaultTrouble.Busy && connection.RetryAfter > time.GetUtcNow())
                || await jobs.HasWaitingAsync(JobKinds.VaultSync, JobKinds.VaultSyncItemId(connection.Owner), cancellationToken))
            {
                continue;
            }

            await queue.EnqueueAsync(JobKinds.VaultSyncMessage(connection.Owner), cancellationToken);
        }
    }
}
