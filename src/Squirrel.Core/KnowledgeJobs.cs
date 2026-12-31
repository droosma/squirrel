using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>The values of <see cref="ProcessingMessage.Kind"/> besides the pipeline run (null). Topic digest and distil backfill run in lane <see cref="QueueLanes.Knowledge"/> (D93, D94); owner backfill runs in the default lane (D98).</summary>
public static class JobKinds
{
    public const string ThingAnswer = "thing-answer";

    /// <summary><c>ItemId</c> is the digest run id.</summary>
    public const string TopicDigest = "topic-digest";

    /// <summary><c>ItemId</c> is this same literal: the job is not about one item.</summary>
    public const string DistilBackfill = "distil-backfill";

    /// <summary><c>ItemId</c> is this same literal: the job is not about one item. It runs in lane <c>knowledge</c> (docs/pipeline-contract.md "Learnings").</summary>
    public const string LearningsBackfill = "learnings-backfill";

    /// <summary><c>ItemId</c> is this same literal: the job is not about one item. It runs in the default lane (docs/pipeline-contract.md "Owner backfill").</summary>
    public const string OwnerBackfill = "owner-backfill";

    /// <summary><c>ItemId</c> is this same literal. It runs in the default lane (docs/pipeline-contract.md "Reading version").</summary>
    public const string ReadingBackfill = "reading-backfill";

    /// <summary><c>ItemId</c> is the ask id. It runs in lane <c>ask</c> (docs/pipeline-contract.md "Asks").</summary>
    public const string Ask = "ask";

    /// <summary><c>ItemId</c> is the research id. It runs in lane <c>knowledge</c> (docs/pipeline-contract.md "Research").</summary>
    public const string ResearchRun = "research-run";

    /// <summary><c>ItemId</c> is the message id. It runs in lane <c>ask</c> (docs/pipeline-contract.md "Research").</summary>
    public const string ResearchChat = "research-chat";

    /// <summary><c>ItemId</c> is the research id (weekly look) or the question id ("Look"). It runs in lane <c>knowledge</c> (docs/pipeline-contract.md "New sources").</summary>
    public const string ResearchLook = "research-look";

    /// <summary><c>ItemId</c> is <see cref="VaultSyncItemId"/>. It runs in lane <c>knowledge</c> (docs/pipeline-contract.md "Vault sync").</summary>
    public const string VaultSync = "vault-sync";

    /// <summary>A job of these kinds can wait for hours, so it does not count where an empty queue starts work (the sweep, the backfill).</summary>
    public static readonly IReadOnlyCollection<string> MayWaitLong = [VaultSync, ThingAnswer];

    public static string VaultSyncItemId(ItemOwner owner) => $"{owner.Provider}:{owner.UserId}";

    public static ProcessingMessage VaultSyncMessage(ItemOwner owner) =>
        new(VaultSyncItemId(owner), ProcessingReason.VaultSync, Kind: VaultSync, Lane: QueueLanes.Knowledge);
}

/// <summary>How many older items the backfill has left, for the worker heartbeat. Null: not counted yet.</summary>
public sealed class BackfillProgress
{
    private volatile int left = -1;

    public int? Left
    {
        get => left < 0 ? null : left;
        set => left = value ?? -1;
    }
}

/// <summary>Settings of the knowledge jobs (configuration section Knowledge).</summary>
public sealed class KnowledgeOptions
{
    /// <summary>The most items that the backfill of all steps together queues in one UTC day (Knowledge:BackfillPerDay).</summary>
    public int BackfillPerDay { get; set; } = 50;

    /// <summary>The items queued by one backfill batch.</summary>
    public int BackfillBatch { get; set; } = 20;

    /// <summary>How long the backfill job waits when the lanes default and media have jobs, or before the next batch.</summary>
    public TimeSpan BackfillPause { get; set; } = TimeSpan.FromMinutes(5);
}

public enum KindJobStatus
{
    /// <summary>The worker completes the job.</summary>
    Done,

    /// <summary>A usage limit: the worker releases the job for <see cref="WorkerOptions.QuotaDelay"/> (D52).</summary>
    BlockedQuota,

    /// <summary>The worker releases the job for <see cref="KindJobResult.Delay"/>: it runs again.</summary>
    Later,
}

public sealed record KindJobResult(KindJobStatus Status, TimeSpan Delay = default)
{
    public static readonly KindJobResult Done = new(KindJobStatus.Done);

    public static readonly KindJobResult BlockedQuota = new(KindJobStatus.BlockedQuota);

    public static KindJobResult Later(TimeSpan delay) => new(KindJobStatus.Later, delay);
}

/// <summary>
/// A job that is not a pipeline run (<see cref="ProcessingMessage.Kind"/> is set). An exception is a transient failure: the worker retries with back-off.
/// <paramref name="finalAttempt"/> is true when the next failure poisons the job.
/// </summary>
public interface IKindJob
{
    string Kind { get; }

    Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken cancellationToken);

    /// <summary>
    /// What the worker calls. A job that runs a step handler gives it <paramref name="confirmLease"/> (docs/pipeline-contract.md "Worker rules").
    /// </summary>
    Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, Func<CancellationToken, Task> confirmLease, CancellationToken cancellationToken) =>
        RunAsync(message, finalAttempt, cancellationToken);

    /// <summary>
    /// Called before <see cref="RunAsync"/> when the claim has more attempts than <see cref="WorkerOptions.MaxAttempts"/> (a killed worker or a lost
    /// lease used the last one). True: the job recorded its failure and the worker poisons it without work. False (the default): the job runs.
    /// </summary>
    Task<bool> GiveUpAsync(ProcessingMessage message, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>Body of the 202 of POST /api/topics/digest.</summary>
public sealed record DigestRunView(string RunId, string Status);

/// <summary>
/// POST /api/topics/digest (docs/capture-contract.md, v7). Cookie session only, like the token routes. A second press while a run is open returns that run.
/// A new run queues a digest job and one backfill pass, both in lane knowledge (D93, D94).
/// </summary>
public sealed class DigestEndpoints(IKnowledgeStore knowledge, IProcessingQueue queue, IAccessPolicy policy, ILogger<DigestEndpoints> logger)
{
    public async Task<EndpointResult> PostAsync(CallerIdentity? caller, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        var owner = new KnowledgeOwner(caller!.Provider, caller.UserId);
        var (run, created) = await knowledge.RequestDigestRunAsync(owner, cancellationToken);
        if (created)
        {
            try
            {
                await queue.EnqueueAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest, Lane: QueueLanes.Knowledge), cancellationToken);
                await queue.EnqueueAsync(new ProcessingMessage(JobKinds.DistilBackfill, ProcessingReason.Reprocess, Kind: JobKinds.DistilBackfill, Lane: QueueLanes.Knowledge), cancellationToken);
            }
            catch
            {
                // No job: close the run, or the next press would return a run that never starts.
                await knowledge.FinishDigestRunAsync(owner, run.Id, DigestRunStatus.Failed, 0, 0, 0, CancellationToken.None);
                throw;
            }
        }

        return new EndpointResult(202, new DigestRunView(run.Id, run.Status));
    }
}
