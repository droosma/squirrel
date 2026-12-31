using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>Worker settings (configuration section Worker). Defaults fit one user on one machine.</summary>
public sealed class WorkerOptions
{
    /// <summary>How long a claimed job stays invisible. The worker renews it every third of this while the job runs.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(2);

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

    /// <summary>After a usage limit (blocked-quota), the job is released for this long; the attempt does not count (BUG-3).</summary>
    public TimeSpan QuotaDelay { get; set; } = TimeSpan.FromHours(1);

    private const string DefaultLanes = $"{QueueLanes.Ask},{QueueLanes.Default},{QueueLanes.Media},{QueueLanes.Knowledge}";

    // The default before lane ask. Existing installs hold it in their configuration, which an update does not rewrite (D109).
    private const string PreviousDefaultLanes = $"{QueueLanes.Default},{QueueLanes.Media},{QueueLanes.Knowledge}";

    private string lanes = DefaultLanes;

    /// <summary>The lanes to claim from, comma-separated, in priority order. "default" is the default lane. Exactly the previous default is read as the new one.</summary>
    public string Lanes
    {
        get => lanes;
        set => lanes = value == PreviousDefaultLanes ? DefaultLanes : value;
    }
}

/// <summary>
/// Claims one job and handles it: runs the pipeline, then completes, abandons with back-off, releases or poisons (D18, D29).
/// The lease is renewed while the pipeline runs. A run that settles the item also writes its time estimate (D107).
/// A job whose item is gone is completed without work
/// (docs/pipeline-contract.md, "Worker rules").
/// </summary>
public sealed class JobProcessor(IProcessingQueue queue, ICaptureStore store, IStepStore steps, PipelineRunner runner, WorkerOptions options, TimeProvider time, ILogger<JobProcessor> logger, IEnumerable<IKindJob>? kindJobs = null,
    IContentStore? content = null, IReadingQueueStore? readingQueue = null, IBackfillGate? backfill = null)
{
    private static string StatusBeforeBackfill(CaptureItem item) => item.Summary is null ? CaptureStatus.NeedsExtractor : CaptureStatus.Summarised;

    private static readonly HashSet<string> FinalStatuses =
        [CaptureStatus.Summarised, CaptureStatus.Processed, CaptureStatus.NeedsExtractor, CaptureStatus.Failed, CaptureStatus.BlockedAuth];

    // How long the clean-up after a shutdown may take (set the status back, release the job).
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly IReadOnlyList<string?> lanes = QueueLanes.Parse(options.Lanes);
    private readonly IReadOnlyList<IKindJob> kinds = kindJobs?.ToList() ?? [];

    /// <summary>Claims from the lanes in priority order and handles the first job. False when no lane has a visible job.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        foreach (var lane in lanes)
        {
            if (await queue.ClaimAsync(options.Lease, lane, cancellationToken) is { } job)
            {
                await HandleAsync(job, cancellationToken);
                return true;
            }
        }

        return false;
    }

    /// <summary>RetryBaseDelay * 2^(attempt - 1), at most RetryMaxDelay.</summary>
    public TimeSpan Backoff(int attempt)
    {
        var factor = Math.Pow(2, Math.Clamp(attempt - 1, 0, 20));
        var delay = options.RetryBaseDelay * factor;
        return delay < options.RetryMaxDelay ? delay : options.RetryMaxDelay;
    }

    private async Task HandleAsync(QueueJob job, CancellationToken cancellationToken)
    {
        var message = job.Message;
        if (message.Kind is not null && kinds.FirstOrDefault(k => k.Kind == message.Kind) is { } kind)
        {
            await HandleKindAsync(job, kind, cancellationToken);
            return;
        }

        if (message.Kind is not null)
        {
            logger.LogWarning("{ItemId}: job {JobId} has kind '{Kind}', which this worker does not know; poisoned.", message.ItemId, job.Id, message.Kind);
            await LeaseResultAsync(queue.PoisonAsync(job, cancellationToken), job, "poison");
            return;
        }

        var item = await store.GetAsync(message.ItemId, cancellationToken);
        if (item is null)
        {
            logger.LogInformation("{ItemId}: the item is gone; job {JobId} completed without work.", message.ItemId, job.Id);
            await LeaseResultAsync(queue.CompleteAsync(job, cancellationToken), job, "complete");
            return;
        }

        var backfilled = message.Reason == ProcessingReason.Backfill;
        if (backfilled && backfill?.Waits() == true)
        {
            logger.LogInformation("{ItemId}: the backfill waits for Claude; job {JobId} completed without a run.", item.Id, job.Id);
            backfill.Forget(item.Id);
            if (item.Status == CaptureStatus.Processing)
            {
                await store.UpdatePipelineAsync(item.Id, i => i.Status == CaptureStatus.Processing ? i with { Status = StatusBeforeBackfill(i), Progress = null } : i, cancellationToken);
            }

            await LeaseResultAsync(queue.CompleteAsync(job, cancellationToken), job, "complete");
            return;
        }

        if (!backfilled && message.Reason != ProcessingReason.Reprocess && FinalStatuses.Contains(item.Status))
        {
            logger.LogInformation("{ItemId}: status is {Status}; {Reason} job {JobId} skipped.", item.Id, item.Status, message.Reason, job.Id);
            await LeaseResultAsync(queue.CompleteAsync(job, cancellationToken), job, "complete");
            return;
        }

        if (job.Attempts > options.MaxAttempts)
        {
            await PoisonAsync(job, item, await LastErrorAsync(item.Id, cancellationToken), cancellationToken);
            return;
        }

        logger.LogInformation("{ItemId}: {Reason} job {JobId}, attempt {Attempt}, {Url}", item.Id, message.Reason, job.Id, job.Attempts, item.Url);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lease = new LeaseKeeper(queue, job, options.Lease, time, run, logger);
        PipelineResult result;
        try
        {
            var statusWhenBlocked = !backfilled ? null : item.Status == CaptureStatus.Processing ? StatusBeforeBackfill(item) : item.Status;
            result = await runner.RunAsync(item, message.FromStep, run.Token, message.Lane, lease.ConfirmAsync, statusWhenBlocked);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            await lease.StopAsync();
            if (!lease.Lost)
            {
                await StopAsync(lease.Job, item.Status);
                throw;
            }

            result = new PipelineResult(RunOutcome.Transient, Error: "lease lost");
        }
        catch (Exception ex)
        {
            // A store error outside the handler try/catch (content, steps, pipeline update) is a transient failure: the attempt counts and the lease stops below.
            logger.LogWarning(ex, "{ItemId}: the run of job {JobId} failed outside a handler.", item.Id, job.Id);
            result = new PipelineResult(RunOutcome.Transient, Error: ex.Message);
        }

        await lease.StopAsync();
        job = lease.Job;
        if (!lease.Lost && result.Outcome == RunOutcome.Finished)
        {
            await SetEstimateAsync(item, cancellationToken);
        }

        if (lease.Lost)
        {
            logger.LogWarning("{ItemId}: the lease of job {JobId} was lost during the run; the new claimer has the job.", item.Id, job.Id);
        }
        else if (backfilled && result.Status is CaptureStatus.BlockedQuota or CaptureStatus.BlockedAuth)
        {
            logger.LogWarning("{ItemId}: the backfill run stopped at a limit or a login failure; job {JobId} completed, the item keeps its status ({Error})", item.Id, job.Id, result.Error);
            if (!result.StepLimit)
            {
                backfill?.Blocked(result.Status, result.Error);
            }

            backfill?.Forget(item.Id);
            await LeaseResultAsync(queue.CompleteAsync(job, cancellationToken), job, "complete");
        }
        else if (result.Status == CaptureStatus.BlockedQuota)
        {
            logger.LogWarning("{ItemId}: Claude Code usage limit; job {JobId} released for {Delay} ({Error})", item.Id, job.Id, options.QuotaDelay, result.Error);
            await LeaseResultAsync(queue.ReleaseAsync(job, options.QuotaDelay, cancellationToken), job, "release");
        }
        else if (result.Outcome != RunOutcome.Transient)
        {
            logger.LogInformation("{ItemId}: {Outcome} {Status}", item.Id, result.Outcome, result.Status);
            await EnqueueFollowUpAsync(item.Id, result.FollowUpStep, cancellationToken);
            await LeaseResultAsync(queue.CompleteAsync(job, cancellationToken), job, "complete");
        }
        else if (job.Attempts >= options.MaxAttempts)
        {
            if (await HeldAsync(job, "poison", cancellationToken) is { } held)
            {
                await PoisonAsync(held, item, result.Error, cancellationToken);
            }
        }
        else
        {
            var delay = Backoff(job.Attempts);
            logger.LogInformation("{ItemId}: retry in {Delay} ({Error})", item.Id, delay, result.Error);
            await LeaseResultAsync(queue.AbandonAsync(job, delay, cancellationToken), job, "abandon");
        }
    }

    /// <summary>A job of a known kind (topic-digest, distil-backfill): not about an item, so no item status, step history or follow-up.</summary>
    private async Task HandleKindAsync(QueueJob job, IKindJob kind, CancellationToken cancellationToken)
    {
        if (job.Attempts > options.MaxAttempts && await kind.GiveUpAsync(job.Message, cancellationToken))
        {
            logger.LogWarning("Job {JobId} ({Kind}) stopped after {Attempts} attempts.", job.Id, kind.Kind, job.Attempts);
            await LeaseResultAsync(queue.PoisonAsync(job, cancellationToken), job, "poison");
            return;
        }

        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lease = new LeaseKeeper(queue, job, options.Lease, time, run, logger);
        KindJobResult? result = null;
        string? error = null;
        try
        {
            result = await kind.RunAsync(job.Message, job.Attempts >= options.MaxAttempts, lease.ConfirmAsync, run.Token);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            await lease.StopAsync();
            if (!lease.Lost)
            {
                await LeaseResultAsync(queue.ReleaseAsync(lease.Job, TimeSpan.Zero, CancellationToken.None), lease.Job, "release");
                throw;
            }

            error = "lease lost";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Job {JobId} of kind {Kind} failed.", job.Id, kind.Kind);
            error = ex.Message;
        }

        await lease.StopAsync();
        job = lease.Job;
        if (lease.Lost)
        {
            logger.LogWarning("The lease of job {JobId} ({Kind}) was lost during the run; the new claimer has the job.", job.Id, kind.Kind);
        }
        else if (result is { Status: KindJobStatus.Done })
        {
            await LeaseResultAsync(queue.CompleteAsync(job, cancellationToken), job, "complete");
        }
        else if (result is { Status: KindJobStatus.BlockedQuota })
        {
            logger.LogWarning("Claude Code usage limit; job {JobId} ({Kind}) released for {Delay}.", job.Id, kind.Kind, options.QuotaDelay);
            await LeaseResultAsync(queue.ReleaseAsync(job, options.QuotaDelay, cancellationToken), job, "release");
        }
        else if (result is { } later)
        {
            await LeaseResultAsync(queue.ReleaseAsync(job, later.Delay, cancellationToken), job, "release");
        }
        else if (job.Attempts >= options.MaxAttempts)
        {
            logger.LogWarning("Job {JobId} ({Kind}) stopped after {Attempts} attempts. Last error: {Error}", job.Id, kind.Kind, job.Attempts, error);
            await LeaseResultAsync(queue.PoisonAsync(job, cancellationToken), job, "poison");
        }
        else
        {
            await LeaseResultAsync(queue.AbandonAsync(job, Backoff(job.Attempts), cancellationToken), job, "abandon");
        }
    }

    /// <summary>Queues the job for a step that runs in lane knowledge (D83). A failed enqueue is logged: the item is done, and a reprocess from the step runs it.</summary>
    private async Task EnqueueFollowUpAsync(string itemId, string? step, CancellationToken cancellationToken)
    {
        if (step is null)
        {
            return;
        }

        try
        {
            await queue.EnqueueAsync(new ProcessingMessage(itemId, ProcessingReason.Reprocess, step, Lane: QueueLanes.Knowledge), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "{ItemId}: the {Step} job could not be queued; reprocess from {Step} runs it.", itemId, step, step);
        }
    }

    /// <summary>
    /// Shutdown during a run (BUG-7): the status goes back to what it was before the run when it is still processing,
    /// and the job is released, so the stop does not count as an attempt.
    /// </summary>
    private async Task StopAsync(QueueJob job, string statusBefore)
    {
        using var limit = new CancellationTokenSource(StopTimeout);
        try
        {
            if (await HeldAsync(job, "shutdown", limit.Token) is not { } held)
            {
                return;
            }

            await store.UpdatePipelineAsync(job.Message.ItemId, i => i.Status == CaptureStatus.Processing ? i with { Status = statusBefore, Progress = null } : i, limit.Token);
            await LeaseResultAsync(queue.ReleaseAsync(held, TimeSpan.Zero, limit.Token), held, "release");
            logger.LogInformation("{ItemId}: stopped by shutdown; job {JobId} released.", job.Message.ItemId, job.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{ItemId}: clean-up after the shutdown failed; the lease ends by itself.", job.Message.ItemId);
        }
    }

    private async Task PoisonAsync(QueueJob job, CaptureItem item, string? lastError, CancellationToken cancellationToken)
    {
        var error = $"Stopped after {job.Attempts} attempts. Last error: {lastError ?? "unknown"}";
        logger.LogWarning("{ItemId}: {Error}", job.Message.ItemId, error);
        // Fail the item first: if the poison then throws, the job stays and the next claim poisons it again.
        await runner.MarkFailedAsync(job.Message.ItemId, error, cancellationToken);
        await SetEstimateAsync(item, cancellationToken);
        await LeaseResultAsync(queue.PoisonAsync(job, cancellationToken), job, "poison");
    }

    private async Task SetEstimateAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        if (content is not null && readingQueue is not null)
        {
            await ReadingEstimator.WriteAsync(item, content, readingQueue, logger, cancellationToken);
        }
    }

    /// <summary>Renews the lease before a write to the item. Null, and logged, when the lease is lost: then nothing is written.</summary>
    private async Task<QueueJob?> HeldAsync(QueueJob job, string name, CancellationToken cancellationToken)
    {
        var held = await queue.RenewAsync(job, options.Lease, cancellationToken);
        if (held is null)
        {
            logger.LogWarning("{ItemId}: {Operation} of job {JobId} found the lease lost; nothing changed.", job.Message.ItemId, name, job.Id);
        }

        return held;
    }

    /// <summary>Logs a lost lease (then the queue changed nothing).</summary>
    private async Task LeaseResultAsync(Task<bool> operation, QueueJob job, string name)
    {
        if (!await operation)
        {
            logger.LogWarning("{ItemId}: {Operation} of job {JobId} found the lease lost; nothing changed.", job.Message.ItemId, name, job.Id);
        }
    }

    private async Task<string?> LastErrorAsync(string itemId, CancellationToken cancellationToken) =>
        (await steps.ListAsync(itemId, cancellationToken)).LastOrDefault(s => s.Error is not null)?.Error;
}

/// <summary>
/// Renews the lease of a running job every third of the lease (D29), and before each write of the run. A renewal that finds the lease lost
/// cancels the run. A periodic renewal that throws (for example, the database is down for a moment) is logged and tried again at the next interval.
/// </summary>
internal sealed class LeaseKeeper
{
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim turn = new(1, 1);
    private readonly IProcessingQueue queue;
    private readonly TimeSpan lease;
    private readonly CancellationTokenSource run;
    private readonly Task loop;

    public LeaseKeeper(IProcessingQueue queue, QueueJob job, TimeSpan lease, TimeProvider time, CancellationTokenSource run, ILogger logger)
    {
        this.queue = queue;
        this.lease = lease;
        this.run = run;
        Job = job;
        loop = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await Task.Delay(lease / 3, time, stop.Token);
                    if (!await RenewAsync(stop.Token))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "{ItemId}: lease renewal of job {JobId} failed; trying again.", Job.Message.ItemId, Job.Id);
                }
            }
        });
    }

    /// <summary>The job with the latest lease token.</summary>
    public QueueJob Job { get; private set; }

    public bool Lost { get; private set; }

    /// <summary>Renews now, so the write that follows has a whole lease. Throws <see cref="OperationCanceledException"/> when the lease is lost.</summary>
    public async Task ConfirmAsync(CancellationToken cancellationToken)
    {
        await RenewAsync(cancellationToken);
        // Not run.Token: after a shutdown the lease is still held, and a handler then stores what it did.
        if (Lost)
        {
            throw new OperationCanceledException(run.Token);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Stops renewing and waits for a renewal in flight. Safe to call twice.</summary>
    public async Task StopAsync()
    {
        if (!stop.IsCancellationRequested)
        {
            await stop.CancelAsync();
        }

        await loop;
    }

    // One renewal at a time: an adapter can give a new lease token with each one.
    private async Task<bool> RenewAsync(CancellationToken cancellationToken)
    {
        await turn.WaitAsync(cancellationToken);
        try
        {
            if (!Lost && await queue.RenewAsync(Job, lease, cancellationToken) is { } renewed)
            {
                Job = renewed;
                return true;
            }

            Lost = true;
            await run.CancelAsync();
            return false;
        }
        finally
        {
            turn.Release();
        }
    }
}

/// <summary>The sweep (D19): queues items that stay in captured too long, for example after a failed enqueue, and research runs and chat messages that have no job.</summary>
public sealed class Sweeper(ICaptureStore store, IResearchStore research, IProcessingQueue queue, TimeProvider time, WorkerOptions options, ILogger<Sweeper> logger,
    IJobQueries? jobs = null, IStepStore? steps = null, IEnumerable<IKindJob>? kindJobs = null)
{
    private static readonly TimeSpan AnswerGrace = TimeSpan.FromHours(1);

    private static readonly TimeSpan AnswerAgain = TimeSpan.FromDays(1);

    private readonly bool answers = kindJobs?.Any(k => k.Kind == JobKinds.ThingAnswer) == true;

    // When the sweep last queued the answer job of a post. In memory: after a restart the sweep queues once more, which is safe.
    private readonly Dictionary<string, DateTimeOffset> answerQueued = [];

    private readonly IReadOnlyList<string?> lanes = QueueLanes.Parse(options.Lanes);

    /// <summary>
    /// Only when the queue is empty in the lanes of this worker (BUG-4: never a second job for an item that has one): enqueues a sweep job for every item
    /// in captured with receivedAt before now - StuckAfter; when the lanes hold knowledge, a research-run job for every research with a queued or busy run or in pending
    /// and a research-look job for every looking question;
    /// and, when they hold ask, a research-chat job for every message that is not final and was created before now - StuckAfter.
    /// Returns the number of jobs.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        if (!await queue.IsEmptyAsync(lanes, cancellationToken)
            && (jobs is null || !await jobs.IsEmptyExceptAsync(lanes, JobKinds.MayWaitLong, cancellationToken)))
        {
            logger.LogDebug("Sweep skipped: the queue has jobs.");
            return 0;
        }

        var cutoff = time.GetUtcNow() - options.StuckAfter;
        var query = new CaptureQuery([CaptureStatus.Captured], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
        var count = 0;
        do
        {
            // The sweep is a worker path: it re-queues stuck items of every owner, so it reads unscoped.
            var page = await store.ListAsync(query, cancellationToken);
            foreach (var item in page.Items.Where(i => CaptureValidator.ParseTimestamp(i.ReceivedAt) < cutoff && lanes.Contains(QueueLanes.For(i.SourceType, i.Url))))
            {
                await queue.EnqueueAsync(new ProcessingMessage(item.Id, ProcessingReason.Sweep, Lane: QueueLanes.For(item.SourceType, item.Url)), cancellationToken);
                count++;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);

        if (count > 0)
        {
            logger.LogInformation("Sweep: {Count} items in captured queued again.", count);
        }

        return count + await SweepResearchAsync(cancellationToken) + await SweepChatAsync(cutoff, cancellationToken) + await SweepAnswersAsync(cancellationToken);
    }

    /// <summary>
    /// A yes on a guess whose item is not there one hour later (a poisoned or lost job): its job is queued again, at most once a day for each post.
    /// </summary>
    private async Task<int> SweepAnswersAsync(CancellationToken cancellationToken)
    {
        if (!answers || steps is null || jobs is null || !lanes.Contains(QueueLanes.Knowledge))
        {
            return 0;
        }

        var ids = await steps.ListItemIdsAsync(PipelineSteps.Answers, cancellationToken);
        var things = await steps.LatestStepsAsync(ids, PipelineSteps.Things, cancellationToken);
        var repos = await steps.LatestStepsAsync(ids, PipelineSteps.Repos, cancellationToken);
        var given = await steps.LatestStepsAsync(ids, PipelineSteps.Answers, cancellationToken);
        var found = await steps.LatestStepsAsync(ids, PipelineSteps.Found, cancellationToken);
        var now = time.GetUtcNow();
        var count = 0;
        foreach (var id in ids)
        {
            var step = given.GetValueOrDefault(id);
            var stored = ThingAnswer.Of(step);
            var due = StoredThing.Of(things.GetValueOrDefault(id), repos.GetValueOrDefault(id), step)
                .Select(t => t.Waiting(stored, found.GetValueOrDefault(id), now))
                .Any(w => w is not null && CaptureValidator.ParseTimestamp(w.Answer.At ?? string.Empty).GetValueOrDefault() <= now - AnswerGrace);
            if (!due || (answerQueued.TryGetValue(id, out var last) && now - last < AnswerAgain)
                || await jobs.HasWaitingAsync(JobKinds.ThingAnswer, id, cancellationToken))
            {
                continue;
            }

            await queue.EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Sweep, Kind: JobKinds.ThingAnswer, Lane: QueueLanes.Knowledge), cancellationToken);
            answerQueued[id] = now;
            count++;
        }

        if (count > 0)
        {
            logger.LogInformation("Sweep: {Count} answers on a guess queued again.", count);
        }

        return count;
    }

    private async Task<int> SweepResearchAsync(CancellationToken cancellationToken)
    {
        if (!lanes.Contains(QueueLanes.Knowledge))
        {
            return 0;
        }

        var queued = await research.ListQueuedRunsAsync(cancellationToken);
        foreach (var id in queued)
        {
            // A host that died after the start left no request: without it the job would do nothing.
            await research.RequestRunAsync(id, cancellationToken);
        }

        // The queue is empty, so a busy run has no job either: its last attempt could not record the failure.
        List<string> ids = [.. queued, .. await research.ListBusyRunsAsync(cancellationToken)];
        foreach (var id in ids)
        {
            await queue.EnqueueAsync(ResearchJobs.Run(id), cancellationToken);
        }

        if (ids.Count > 0)
        {
            logger.LogInformation("Sweep: {Count} research runs with no job queued.", ids.Count);
        }

        var looks = await research.ListLookingQuestionsAsync(cancellationToken);
        foreach (var id in looks)
        {
            await queue.EnqueueAsync(ResearchJobs.LookQuestion(id), cancellationToken);
        }

        if (looks.Count > 0)
        {
            logger.LogInformation("Sweep: {Count} looks queued.", looks.Count);
        }

        return ids.Count + looks.Count;
    }

    private async Task<int> SweepChatAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        if (!lanes.Contains(QueueLanes.Ask))
        {
            return 0;
        }

        // Old messages only: the API stores a message before it queues the job.
        var ids = await research.ListOpenMessagesAsync(cutoff, cancellationToken);
        foreach (var id in ids)
        {
            await queue.EnqueueAsync(ResearchJobs.Chat(id), cancellationToken);
        }

        if (ids.Count > 0)
        {
            logger.LogInformation("Sweep: {Count} chat messages with no job queued.", ids.Count);
        }

        return ids.Count;
    }
}
