using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

/// <summary>
/// Queues one <c>learnings-backfill</c> job at start and once per UTC day, while an item is left (docs/pipeline-contract.md "Learnings", "Backfill").
/// The queue port cannot look up a job (D50), so it queues only while lane <c>knowledge</c> is empty: a job that still waits is not queued twice.
/// </summary>
public sealed class LearningsBackfillStarter(LearningsBackfillJob job, IProcessingQueue queue, WorkerOptions options, KnowledgeOptions knowledge, TimeProvider time,
    ILogger<LearningsBackfillStarter> logger, IJobQueries? jobs = null) : BackgroundService
{
    private static readonly ProcessingMessage Message =
        new(JobKinds.LearningsBackfill, ProcessingReason.Sweep, Kind: JobKinds.LearningsBackfill, Lane: QueueLanes.Knowledge);

    private DateOnly done;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!QueueLanes.Parse(options.Lanes).Contains(QueueLanes.Knowledge))
        {
            return;
        }

        using var timer = new PeriodicTimer(knowledge.BackfillPause, time);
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
                    logger.LogWarning(ex, "The learnings backfill could not be queued; the next check tries again.");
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
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (today == done
            || (!await queue.IsEmptyAsync([QueueLanes.Knowledge], cancellationToken)
                && (jobs is null || !await jobs.IsEmptyExceptAsync([QueueLanes.Knowledge], JobKinds.VaultSync, cancellationToken))))
        {
            return;
        }

        if (await job.HasWorkAsync(cancellationToken))
        {
            await queue.EnqueueAsync(Message, cancellationToken);
            logger.LogInformation("Older items have no current learnings; queued one learnings-backfill job.");
        }

        done = today;
    }
}
