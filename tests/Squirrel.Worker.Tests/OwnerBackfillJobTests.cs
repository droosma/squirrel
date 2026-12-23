using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>
/// The owner-backfill job and its start-time queueing (D98, docs/pipeline-contract.md "Owner backfill"): batches of at most 500 with one
/// successor per full batch, owned rows never change, no instance owner means a warning and nothing, and a cancel only delays the chain.
/// </summary>
public class OwnerBackfillJobTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ItemOwner InstanceOwner = new("github", "1");
    private static readonly ItemOwner OtherOwner = new("github", "2");
    private static readonly ProcessingMessage Message = new(JobKinds.OwnerBackfill, ProcessingReason.Sweep, Kind: JobKinds.OwnerBackfill);

    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue = new();

    private OwnerBackfillJob NewJob(ICaptureStore? store = null, IProcessingQueue? queue = null, OwnerPolicy? policy = null, ILogger<OwnerBackfillJob>? log = null) =>
        new(store ?? this.store, new InMemoryKnowledgeStore(this.store), policy ?? new OwnerPolicy(InstanceOwner), queue ?? this.queue, log ?? NullLogger<OwnerBackfillJob>.Instance);

    private OwnerBackfillStarter NewStarter(OwnerPolicy? policy = null, WorkerOptions? options = null) =>
        new(store, policy ?? new OwnerPolicy(InstanceOwner), queue, options ?? new WorkerOptions(), NullLogger<OwnerBackfillStarter>.Instance);

    private async Task<List<string>> AddAsync(int count, string prefix, ItemOwner? owner = null)
    {
        var ids = new List<string>(count);
        for (var n = 0; n < count; n++)
        {
            var id = $"{prefix}{n}";
            ids.Add(id);
            await store.CreateIfAbsentAsync(Items.New(id) with { Owner = owner }, Ct);
        }

        return ids;
    }

    private async Task<int> OwnedCountAsync(IEnumerable<string> ids, ItemOwner owner)
    {
        var count = 0;
        foreach (var id in ids)
        {
            if ((await store.GetAsync(id, Ct))?.Owner == owner)
            {
                count++;
            }
        }

        return count;
    }

    [Fact]
    public async Task OwnerBackfill_assigns_1200_unowned_rows_in_three_batches_and_a_second_run_assigns_zero()
    {
        var ids = await AddAsync(1200, "u");

        // Batch 1: a full batch of 500, so the job queues exactly one successor and completes.
        var first = new InMemoryProcessingQueue();
        await NewJob(queue: first).RunAsync(Message, false, Ct);
        Assert.Equal(500, await OwnedCountAsync(ids, InstanceOwner));
        var successor = Assert.Single(first.Messages);
        Assert.Equal((Message.ItemId, Message.Reason, Message.Kind, (string?)null), (successor.ItemId, successor.Reason, successor.Kind, successor.Lane));

        // Batch 2: the successor fills the second batch and queues its own successor.
        var second = new InMemoryProcessingQueue();
        await NewJob(queue: second).RunAsync(successor, false, Ct);
        Assert.Equal(1000, await OwnedCountAsync(ids, InstanceOwner));
        Assert.Single(second.Messages);

        // Batch 3: a short batch of 200 means none are left; the job completes without a successor, so the chain ends.
        var third = new InMemoryProcessingQueue();
        await NewJob(queue: third).RunAsync(second.Messages.Single(), false, Ct);
        Assert.Equal(1200, await OwnedCountAsync(ids, InstanceOwner));
        Assert.Empty(third.Messages);

        // A second run with no unowned row left assigns zero and queues nothing.
        var again = new InMemoryProcessingQueue();
        var result = await NewJob(queue: again).RunAsync(Message, false, Ct);
        Assert.Equal(KindJobStatus.Done, result.Status);
        Assert.Equal(1200, await OwnedCountAsync(ids, InstanceOwner));
        Assert.Empty(again.Messages);
    }

    /// <summary>#560: Auth:Owner and Knowledge:Owner name different users, and the items were distilled before they had an owner.</summary>
    [Fact]
    public async Task OwnerBackfill_moves_the_knowledge_of_the_items_it_assigns_to_their_owner()
    {
        await AddAsync(1, "u");
        var knowledge = new InMemoryKnowledgeStore(store);
        var knowledgeOwner = new KnowledgeOwner(OtherOwner.Provider, OtherOwner.UserId);
        var instance = new KnowledgeOwner(InstanceOwner.Provider, InstanceOwner.UserId);
        var topic = (await knowledge.CreateTopicAsync(knowledgeOwner, "rust", "topic", "proposed", null, null, Ct))!;
        await knowledge.AddLinkAsync(knowledgeOwner, new KnowledgeLink("item-topic", "u0", topic.Id, "model", "u0"), Ct);

        await new OwnerBackfillJob(store, knowledge, new OwnerPolicy(InstanceOwner), queue, NullLogger<OwnerBackfillJob>.Instance).RunAsync(Message, false, Ct);

        Assert.Empty(await knowledge.ListTopicsAsync(knowledgeOwner, null, Ct));
        Assert.Equal(1, Assert.Single(await knowledge.ListTopicsAsync(instance, null, Ct)).ItemCount);
    }

    [Fact]
    public async Task OwnerBackfill_never_changes_a_row_with_an_owner()
    {
        var unowned = await AddAsync(3, "u");
        var owned = await AddAsync(2, "o", OtherOwner);

        var result = await NewJob().RunAsync(Message, false, Ct); // a short batch: done, no successor

        Assert.Equal(KindJobStatus.Done, result.Status);
        Assert.Equal(3, await OwnedCountAsync(unowned, InstanceOwner));
        foreach (var id in owned)
        {
            Assert.Equal(OtherOwner, (await store.GetAsync(id, Ct))?.Owner);
        }

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task OwnerBackfill_without_an_instance_owner_completes_with_a_warning_and_changes_nothing()
    {
        var ids = await AddAsync(2, "u");
        var log = new RecordingLogger();

        var result = await NewJob(policy: new OwnerPolicy(null), log: log).RunAsync(Message, false, Ct);

        Assert.Equal(KindJobStatus.Done, result.Status);
        Assert.Contains(log.Warnings, warning => warning.Contains("instance owner", StringComparison.OrdinalIgnoreCase));
        foreach (var id in ids)
        {
            Assert.Null((await store.GetAsync(id, Ct))?.Owner);
        }

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task OwnerBackfill_a_cancel_after_the_first_batch_only_delays_it_and_a_rerun_assigns_the_rest()
    {
        var ids = await AddAsync(1200, "u");
        var ownedByOther = await AddAsync(1, "o", OtherOwner);
        using var cancel = new CancellationTokenSource();
        var stopped = NewJob(store: new CancellingAfterFirstBatch(store, cancel), queue: new CancelHonouringQueue(queue));

        await Assert.ThrowsAsync<OperationCanceledException>(() => stopped.RunAsync(Message, false, cancel.Token));

        // The first batch is committed and the successor was not queued: the cancel hit the enqueue, like it hits a real queue.
        Assert.Equal(500, await OwnedCountAsync(ids, InstanceOwner));
        Assert.Empty(queue.Messages);

        // The rerun continues the chain where it stopped and fills the rest.
        await NewJob().RunAsync(Message, false, Ct);
        Assert.Equal(1000, await OwnedCountAsync(ids, InstanceOwner));
        Assert.Single(queue.Messages);
        var rerun = await NewJob().RunAsync(queue.Messages.Single(), false, Ct);
        Assert.Equal(KindJobStatus.Done, rerun.Status);
        Assert.Equal(1200, await OwnedCountAsync(ids, InstanceOwner));
        Assert.Equal(OtherOwner, (await store.GetAsync(ownedByOther.Single(), Ct))?.Owner);
    }

    [Fact]
    public async Task OwnerBackfill_a_job_of_the_kind_is_run_by_the_worker_and_the_chain_fills_the_rows()
    {
        var ids = await AddAsync(600, "u");
        var owned = await AddAsync(1, "o", OtherOwner);
        var processor = new JobProcessor(queue, store, store,
            new PipelineRunner(new HandlerRegistry([]), store, store, store, TimeProvider.System, NullLogger<PipelineRunner>.Instance),
            new WorkerOptions(), TimeProvider.System, NullLogger<JobProcessor>.Instance, [NewJob()]);
        await queue.EnqueueAsync(Message, Ct);

        Assert.True(await processor.ProcessNextAsync(Ct)); // batch 1: 500 rows, one successor
        Assert.True(await processor.ProcessNextAsync(Ct)); // batch 2: the short batch, no successor
        Assert.False(await processor.ProcessNextAsync(Ct)); // the chain ended
        Assert.Equal(600, await OwnedCountAsync(ids, InstanceOwner));
        Assert.Equal(OtherOwner, (await store.GetAsync(owned.Single(), Ct))?.Owner);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task OwnerBackfillStarter_queues_one_job_at_start_when_an_unowned_row_exists()
    {
        await AddAsync(1, "u");

        await NewStarter().StartAsync(Ct);

        var message = Assert.Single(queue.Messages);
        Assert.Equal((Message.ItemId, Message.Reason, Message.Kind, (string?)null), (message.ItemId, message.Reason, message.Kind, message.Lane));
    }

    [Fact]
    public async Task OwnerBackfillStarter_queues_nothing_when_every_row_has_an_owner_or_no_instance_owner_is_set()
    {
        await AddAsync(1, "o", InstanceOwner);
        await NewStarter().StartAsync(Ct);
        Assert.Empty(queue.Messages);

        await AddAsync(1, "u");
        await NewStarter(policy: new OwnerPolicy(null)).StartAsync(Ct);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task OwnerBackfillStarter_queues_nothing_when_the_default_lane_is_not_served()
    {
        await AddAsync(1, "u");

        await NewStarter(options: new WorkerOptions { Lanes = "media,knowledge" }).StartAsync(Ct);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public void The_worker_registers_the_owner_policy_and_the_owner_backfill_job()
    {
        using var host = BuildHost(new Dictionary<string, string?> { ["Auth:Owner"] = "github:1" });

        Assert.Equal(InstanceOwner, host.Services.GetRequiredService<OwnerPolicy>().InstanceOwner);
        Assert.Contains(host.Services.GetServices<IKindJob>(), job => job is OwnerBackfillJob);
    }

    [Fact]
    public void The_worker_registers_the_owner_backfill_job_even_without_an_instance_owner_so_a_queued_job_is_not_poisoned()
    {
        using var host = BuildHost([]);

        Assert.Null(host.Services.GetRequiredService<OwnerPolicy>().InstanceOwner);
        Assert.Contains(host.Services.GetServices<IKindJob>(), job => job is OwnerBackfillJob);
    }

    private static IHost BuildHost(Dictionary<string, string?> extra)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory",
            ["Queue:Provider"] = "InMemory",
        }.Concat(extra).ToDictionary(p => p.Key, p => p.Value));
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        return builder.Build();
    }

    /// <summary>A logger that records the warnings, to assert the job warns without an instance owner.</summary>
    private sealed class RecordingLogger : ILogger<OwnerBackfillJob>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>A store that assigns through the real in-memory store and cancels the run after the first batch: the worker stops between batches.</summary>
    private sealed class CancellingAfterFirstBatch(ICaptureStore inner, CancellationTokenSource cancel) : ICaptureStore
    {
        public async Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken)
        {
            var assigned = await inner.AssignMissingOwnerAsync(owner, max, cancellationToken);
            cancel.Cancel();
            return assigned;
        }

        public Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>A queue that honours cancellation on enqueue, like the queue adapters: a cancelled enqueue adds nothing.</summary>
    private sealed class CancelHonouringQueue(IProcessingQueue inner) : IProcessingQueue
    {
        public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return inner.EnqueueAsync(message, cancellationToken);
        }

        public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => inner.ClaimAsync(lease, lane, cancellationToken);
        public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) => inner.RenewAsync(job, lease, cancellationToken);
        public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => inner.CompleteAsync(job, cancellationToken);
        public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.AbandonAsync(job, delay, cancellationToken);
        public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.ReleaseAsync(job, delay, cancellationToken);
        public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => inner.PoisonAsync(job, cancellationToken);
        public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => inner.IsEmptyAsync(lanes, cancellationToken);
    }
}
