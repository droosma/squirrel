using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Worker;

/// <summary>
/// The owner backfill (D98, docs/pipeline-contract.md "Owner backfill"): gives the items stored before item ownership the owner they get at read time.
/// One run assigns at most <see cref="BatchSize"/> rows, every update conditioned on the row still having no owner, so a row with an owner never changes
/// and two jobs cannot overwrite each other's work. A full batch means more may be left: the job queues exactly one successor job and completes; a short
/// batch means none are left: the knowledge rows of the items move to their owners (#560) and the job completes. A cancel or a crash only delays it: the lease ends and the next claim runs the same idempotent batch.
/// Without an instance owner the job completes with a warning and changes nothing.
/// </summary>
public sealed class OwnerBackfillJob(ICaptureStore store, IKnowledgeStore knowledge, OwnerPolicy policy, IProcessingQueue queue, ILogger<OwnerBackfillJob> log) : IKindJob
{
    /// <summary>The most rows one run assigns (docs/pipeline-contract.md "Owner backfill").</summary>
    public const int BatchSize = 500;

    public string Kind => JobKinds.OwnerBackfill;

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken cancellationToken)
    {
        if (policy.InstanceOwner is not { } owner)
        {
            log.LogWarning("Owner backfill: no instance owner is set (Auth:Owner, falling back to Knowledge:Owner); the job completed without assigning anything. Items with no owner stay visible to nobody (D98).");
            return KindJobResult.Done;
        }

        var assigned = await store.AssignMissingOwnerAsync(owner, BatchSize, cancellationToken);
        if (assigned < BatchSize)
        {
            // Items without an owner may have been distilled into another graph than the one of the owner they have now (#560).
            await knowledge.MoveToItemOwnersAsync(cancellationToken);
            log.LogInformation("Owner backfill: assigned {Count} item(s) to the instance owner {Provider}:{UserId}; no item is left without an owner.", assigned, owner.Provider, owner.UserId);
            return KindJobResult.Done;
        }

        await queue.EnqueueAsync(new ProcessingMessage(JobKinds.OwnerBackfill, ProcessingReason.Sweep, Kind: JobKinds.OwnerBackfill), cancellationToken);
        log.LogInformation("Owner backfill: assigned a full batch of {Count} item(s) to the instance owner {Provider}:{UserId}; queued one successor job.", BatchSize, owner.Provider, owner.UserId);
        return KindJobResult.Done;
    }
}
