using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

/// <summary>
/// Queues one <c>learnings-backfill</c> job at start, once per UTC day and after a wait, while an item is left (docs/pipeline-contract.md "Backfill").
/// The queue port cannot look up a job (D50), so it queues only while lane <c>knowledge</c> is empty: a job that still waits is not queued twice.
/// </summary>
public sealed class BackfillStarter(BackfillJob job, IProcessingQueue queue, WorkerOptions options, KnowledgeOptions knowledge, TimeProvider time,
    ILogger<BackfillStarter> logger, IJobQueries? jobs = null, BackfillBudget? budget = null) : BackgroundService
{
    private static readonly ProcessingMessage Message =
        new(JobKinds.LearningsBackfill, ProcessingReason.Sweep, Kind: JobKinds.LearningsBackfill, Lane: QueueLanes.Knowledge);

    private DateOnly done;
    private int waitsSeen;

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
                    logger.LogWarning(ex, "The backfill could not be queued; the next check tries again.");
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
        if (budget is not null)
        {
            if (budget.Waits())
            {
                return;
            }

            if (budget.WaitsBegun != waitsSeen)
            {
                waitsSeen = budget.WaitsBegun;
                done = default;
            }
        }

        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (today == done
            || (!await queue.IsEmptyAsync([QueueLanes.Knowledge], cancellationToken)
                && (jobs is null || !await jobs.IsEmptyExceptAsync([QueueLanes.Knowledge], JobKinds.MayWaitLong, cancellationToken))))
        {
            return;
        }

        if (await job.HasWorkAsync(cancellationToken))
        {
            await queue.EnqueueAsync(Message, cancellationToken);
            logger.LogInformation("Older items wait for a new version of a step; queued one backfill job.");
        }

        done = today;
    }
}
