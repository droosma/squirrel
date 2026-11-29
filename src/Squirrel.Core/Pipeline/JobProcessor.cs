using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>Worker settings (configuration section Worker). Defaults fit one user on one machine.</summary>
public sealed class WorkerOptions
{
    /// <summary>How long a claimed job stays invisible. Longer than the longest run (fetch + Claude Code timeout).</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Runs per job. A claim above this number poisons the job and sets the item to failed (D18, D29).</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Back-off after a transient failure: RetryBaseDelay * 2^(attempt - 1), at most RetryMaxDelay.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How long the worker waits when the queue is empty.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the sweep runs (D19).</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>An item that stays in captured longer than this after receivedAt is queued again by the sweep.</summary>
    public TimeSpan StuckAfter { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Claims one job and handles it: runs the pipeline, then completes, abandons with back-off, or poisons (D18, D29).
/// A job whose item is gone is completed without work (docs/pipeline-contract.md, "Worker rules").
/// </summary>
public sealed class JobProcessor(IProcessingQueue queue, ICaptureStore store, PipelineRunner runner, WorkerOptions options, ILogger<JobProcessor> logger)
{
    private static readonly HashSet<string> FinalStatuses =
        [CaptureStatus.Summarised, CaptureStatus.NeedsExtractor, CaptureStatus.Failed, CaptureStatus.BlockedAuth];

    /// <summary>Handles one job. False when no job is visible.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var job = await queue.ClaimAsync(options.Lease, cancellationToken);
        if (job is null)
        {
            return false;
        }

        var message = job.Message;
        var item = await store.GetAsync(message.ItemId, cancellationToken);
        if (item is null)
        {
            logger.LogInformation("{ItemId}: the item is gone; job {JobId} completed without work.", message.ItemId, job.Id);
            await queue.CompleteAsync(job, cancellationToken);
            return true;
        }

        if (job.Attempts > options.MaxAttempts)
        {
            await PoisonAsync(job, LastError(item), cancellationToken);
            return true;
        }

        if (message.Reason != ProcessingReason.Reprocess && FinalStatuses.Contains(item.Status))
        {
            logger.LogInformation("{ItemId}: status is {Status}; {Reason} job {JobId} skipped.", item.Id, item.Status, message.Reason, job.Id);
            await queue.CompleteAsync(job, cancellationToken);
            return true;
        }

        logger.LogInformation("{ItemId}: {Reason} job {JobId}, attempt {Attempt}, {Url}", item.Id, message.Reason, job.Id, job.Attempts, item.Url);
        var result = await runner.RunAsync(item, message.FromStep, cancellationToken);
        if (result.Outcome != RunOutcome.Transient)
        {
            logger.LogInformation("{ItemId}: {Outcome} {Status}", item.Id, result.Outcome, result.Status);
            await queue.CompleteAsync(job, cancellationToken);
        }
        else if (job.Attempts >= options.MaxAttempts)
        {
            await PoisonAsync(job, result.Error, cancellationToken);
        }
        else
        {
            var delay = Backoff(job.Attempts);
            logger.LogInformation("{ItemId}: retry in {Delay} ({Error})", item.Id, delay, result.Error);
            await queue.AbandonAsync(job, delay, cancellationToken);
        }

        return true;
    }

    /// <summary>RetryBaseDelay * 2^(attempt - 1), at most RetryMaxDelay.</summary>
    public TimeSpan Backoff(int attempt)
    {
        var factor = Math.Pow(2, Math.Clamp(attempt - 1, 0, 20));
        var delay = options.RetryBaseDelay * factor;
        return delay < options.RetryMaxDelay ? delay : options.RetryMaxDelay;
    }

    private async Task PoisonAsync(QueueJob job, string? lastError, CancellationToken cancellationToken)
    {
        var error = $"Stopped after {job.Attempts} attempts. Last error: {lastError ?? "unknown"}";
        logger.LogWarning("{ItemId}: {Error}", job.Message.ItemId, error);
        await queue.PoisonAsync(job, cancellationToken);
        await runner.MarkFailedAsync(job.Message.ItemId, error, cancellationToken);
    }

    private static string? LastError(CaptureItem item) => item.Steps.LastOrDefault(s => s.Error is not null)?.Error;
}

/// <summary>The sweep (D19): queues items that stay in captured too long, for example after a failed enqueue.</summary>
public sealed class Sweeper(ICaptureStore store, IProcessingQueue queue, TimeProvider time, WorkerOptions options, ILogger<Sweeper> logger)
{
    /// <summary>Enqueues a sweep job for every item in captured with receivedAt before now - StuckAfter. Returns the number of jobs.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - options.StuckAfter;
        var query = new CaptureQuery(CaptureStatus.Captured, null, null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
        var count = 0;
        do
        {
            var page = await store.ListAsync(query, cancellationToken);
            foreach (var item in page.Items.Where(i => CaptureValidator.ParseTimestamp(i.ReceivedAt) < cutoff))
            {
                await queue.EnqueueAsync(new ProcessingMessage(item.Id, ProcessingReason.Sweep), cancellationToken);
                count++;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);

        if (count > 0)
        {
            logger.LogInformation("Sweep: {Count} items in captured queued again.", count);
        }

        return count;
    }
}
