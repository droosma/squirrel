using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The job handling of the worker against the in-memory store and queue (lease, back-off, poison, item gone).</summary>
public class JobProcessorTests
{
    private readonly ManualTime time = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue;
    private readonly WorkerOptions options = new() { MaxAttempts = 2, Lease = TimeSpan.FromMinutes(10) };
    private Func<PipelineContext, StepOutcome> fetch = c =>
    {
        c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", "x");
        return StepOutcome.Done([]);
    };

    private readonly FakeHandler fetchHandler;
    private readonly PipelineRunner runner;
    private readonly JobProcessor processor;

    public JobProcessorTests()
    {
        queue = new InMemoryProcessingQueue(time);
        fetchHandler = new FakeHandler(PipelineSteps.Fetch, "Fetch", c => fetch(c));
        var extract = new FakeHandler(PipelineSteps.Extract, "Extract", c =>
        {
            c.Text = "text";
            return StepOutcome.Done([]);
        });
        var summarise = new FakeHandler(PipelineSteps.Summarise, "Summarise", c =>
        {
            c.Summary = "summary";
            return StepOutcome.Done([]);
        });
        runner = new PipelineRunner(new HandlerRegistry([fetchHandler, extract, summarise]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        processor = new JobProcessor(queue, store, store, runner, options, time, NullLogger<JobProcessor>.Instance);
    }

    private async Task<CaptureItem> Stored(string id) => (await store.GetAsync(id, CancellationToken.None))!;

    private async Task<IReadOnlyList<CaptureStep>> Steps(string id) => await ((IStepStore)store).ListAsync(id, CancellationToken.None);

    private Task Enqueue(string id, string reason = ProcessingReason.Captured, string? fromStep = null) =>
        queue.EnqueueAsync(new ProcessingMessage(id, reason, fromStep), CancellationToken.None);

    [Fact]
    public async Task An_empty_queue_gives_false()
    {
        Assert.False(await processor.ProcessNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_job_runs_the_pipeline_and_is_completed()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));

        Assert.Equal(("summarised", "summary"), ((await Stored("a")).Status, (await Stored("a")).Summary));
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_job_whose_item_is_gone_is_completed_without_work_and_creates_nothing()
    {
        await Enqueue("deleted");

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));

        Assert.Empty(queue.Messages);
        Assert.Empty(queue.PoisonMessages);
        Assert.Equal(0, fetchHandler.Runs);
        Assert.Null(await store.GetAsync("deleted", CancellationToken.None));
    }

    [Fact]
    public async Task A_transient_failure_abandons_the_job_with_back_off()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        fetch = _ => throw new HttpRequestException("HTTP 503");

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("processing", (await Stored("a")).Status);
        time.Now += TimeSpan.FromSeconds(29);
        Assert.Null(await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None));
        time.Now += TimeSpan.FromSeconds(2);
        Assert.Equal(2, (await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None))!.Attempts);
    }

    [Fact]
    public async Task The_poison_reason_comes_from_the_step_store_not_the_legacy_steps_column()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        fetch = _ => throw new HttpRequestException("HTTP 503");

        await processor.ProcessNextAsync(CancellationToken.None);
        await store.UpdatePipelineAsync("a", i => i with { Steps = [] }, CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(1);
        await processor.ProcessNextAsync(CancellationToken.None);

        var history = await ((IStepStore)store).ListAsync("a", CancellationToken.None);
        Assert.Contains(history, s => s.Step == "pipeline" && s.Error == "Stopped after 2 attempts. Last error: fetch: HTTP 503");
    }

    [Fact]
    public async Task A_transient_failure_at_the_last_attempt_poisons_the_job_and_fails_the_item_with_the_reason()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        fetch = _ => throw new HttpRequestException("HTTP 503");

        await processor.ProcessNextAsync(CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(1);
        await processor.ProcessNextAsync(CancellationToken.None);

        var item = await Stored("a");
        Assert.Equal("failed", item.Status);
        var last = (await Steps("a"))[^1];
        Assert.Equal(("pipeline", "Stopped after 2 attempts. Last error: fetch: HTTP 503"), (last.Step, last.Error));
        Assert.Equal([new ProcessingMessage("a", "captured")], queue.PoisonMessages);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task An_estimate_that_cannot_be_written_does_not_fail_the_job()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        // Reading the artifacts for the estimate throws; the run itself uses the working store.
        var failing = new JobProcessor(queue, store, store, runner, options, time, NullLogger<JobProcessor>.Instance,
            content: new UnreadableContent(), readingQueue: new InMemoryReadingQueueStore(store, new InMemoryKnowledgeStore(store), time));

        await failing.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("summarised", (await Stored("a")).Status);
        Assert.Empty(queue.Messages);
        Assert.Empty(queue.PoisonMessages);
    }

    [Fact]
    public async Task A_job_poisoned_at_the_last_attempt_sets_the_estimate_from_the_stored_text()
    {
        var owner = new ItemOwner("test", "test");
        var readingQueue = new InMemoryReadingQueueStore(store, new InMemoryKnowledgeStore(store), time);
        var estimating = new JobProcessor(queue, store, store, runner, options, time, NullLogger<JobProcessor>.Instance,
            content: store, readingQueue: readingQueue);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await readingQueue.AddAsync(owner, "a", CancellationToken.None);
        await ((IContentStore)store).SaveAsync("a", Artifacts.Text, new string('x', 2760), CancellationToken.None);
        await Enqueue("a");
        fetch = _ => throw new HttpRequestException("HTTP 503");

        await estimating.ProcessNextAsync(CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(1);
        await estimating.ProcessNextAsync(CancellationToken.None);

        var page = await readingQueue.ListAsync(owner, new QueueQuery(QueueQuery.Newest, null, null, null, 10), CancellationToken.None);
        Assert.Equal(new ReadingEstimate(120, "read"), Assert.Single(page.Items).Estimate);
        Assert.Single(queue.PoisonMessages);
    }

    private sealed class UnreadableContent : IContentStore
    {
        public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken) => throw new IOException("unreadable");
    }

    private JobProcessor ThrowingStoreProcessor() => new(queue, store, store,
        new PipelineRunner(new HandlerRegistry([fetchHandler, new FakeHandler(PipelineSteps.Extract, "Extract", c => { c.Text = "t"; return StepOutcome.Done([]); })]),
            store, new ThrowingContent(), store, time, NullLogger<PipelineRunner>.Instance),
        options, time, NullLogger<JobProcessor>.Instance);

    private sealed class ThrowingContent : IContentStore
    {
        public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken) => throw new IOException("disk full");

        public Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task A_store_error_during_the_run_abandons_the_job_with_back_off_and_stops_the_lease()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        await ThrowingStoreProcessor().ProcessNextAsync(CancellationToken.None);

        time.Now += TimeSpan.FromSeconds(31);
        Assert.Equal(2, (await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None))!.Attempts);
    }

    [Fact]
    public async Task Store_errors_at_every_attempt_poison_the_job_and_fail_the_item()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        var failing = ThrowingStoreProcessor();

        await failing.ProcessNextAsync(CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(1);
        await failing.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("failed", (await Stored("a")).Status);
        Assert.Single(queue.PoisonMessages);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_store_error_while_failing_the_item_leaves_the_job_for_the_next_claim_to_poison()
    {
        var steps = new FailingWorkerStepStore(store) { Fail = true };
        var failingRunner = new PipelineRunner(new HandlerRegistry([fetchHandler]), store, store, steps, time, NullLogger<PipelineRunner>.Instance);
        var failing = new JobProcessor(queue, store, store, failingRunner, options, time, NullLogger<JobProcessor>.Instance);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        for (var crash = 0; crash < options.MaxAttempts; crash++)
        {
            await queue.ClaimAsync(options.Lease, null, CancellationToken.None);
            time.Now += options.Lease + TimeSpan.FromSeconds(1);
        }

        await Record.ExceptionAsync(() => failing.ProcessNextAsync(CancellationToken.None));

        Assert.Empty(queue.PoisonMessages);
        steps.Fail = false;
        time.Now += options.Lease + TimeSpan.FromSeconds(1);
        await failing.ProcessNextAsync(CancellationToken.None);
        Assert.Equal("failed", (await Stored("a")).Status);
        Assert.Single(queue.PoisonMessages);
    }

    private sealed class FailingWorkerStepStore(IStepStore inner) : IStepStore
    {
        public bool Fail { get; set; }

        public Task<bool> AddAsync(string itemId, CaptureStep step, CancellationToken cancellationToken) =>
            Fail && step.Handler == "Worker" ? throw new IOException("store down") : inner.AddAsync(itemId, step, cancellationToken);

        public Task<bool> AddIfCountAsync(string itemId, CaptureStep step, int count, CancellationToken cancellationToken) =>
            inner.AddIfCountAsync(itemId, step, count, cancellationToken);

        public Task<IReadOnlyList<string>> ListItemIdsAsync(string step, CancellationToken cancellationToken) => inner.ListItemIdsAsync(step, cancellationToken);

        public Task<IReadOnlyList<CaptureStep>> ListAsync(string itemId, CancellationToken cancellationToken) => inner.ListAsync(itemId, cancellationToken);

        public Task<IReadOnlyDictionary<string, CaptureStep>> LatestStepsAsync(IReadOnlyCollection<string> itemIds, string step, CancellationToken cancellationToken) =>
            inner.LatestStepsAsync(itemIds, step, cancellationToken);

        public Task<IReadOnlyDictionary<string, CaptureStep>> LatestProblemStepsAsync(IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken) =>
            inner.LatestProblemStepsAsync(itemIds, cancellationToken);
    }

    [Fact]
    public async Task A_claim_above_the_maximum_attempts_poisons_without_running_for_example_after_crashes()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        for (var crash = 0; crash < options.MaxAttempts; crash++)
        {
            // A worker that dies keeps the lease until it ends.
            await queue.ClaimAsync(options.Lease, null, CancellationToken.None);
            time.Now += options.Lease + TimeSpan.FromSeconds(1);
        }

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(0, fetchHandler.Runs);
        Assert.Equal("failed", (await Stored("a")).Status);
        Assert.Equal("Stopped after 3 attempts. Last error: unknown", (await Steps("a"))[^1].Error);
        Assert.Single(queue.PoisonMessages);
    }

    [Fact]
    public async Task A_poison_names_the_last_step_error()
    {
        var failed = new CaptureStep("fetch", "Fetch", "1", "failed", null, null, null, "HTTP 503");
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await ((IStepStore)store).AddAsync("a", failed, CancellationToken.None);
        await ((IStepStore)store).AddAsync("a", failed with { Status = "done", Error = null }, CancellationToken.None);
        await Enqueue("a");
        for (var crash = 0; crash < options.MaxAttempts; crash++)
        {
            await queue.ClaimAsync(options.Lease, null, CancellationToken.None);
            time.Now += options.Lease + TimeSpan.FromSeconds(1);
        }

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("Stopped after 3 attempts. Last error: HTTP 503", (await Steps("a"))[^1].Error);
    }

    [Theory]
    [InlineData(ProcessingReason.Captured)]
    [InlineData(ProcessingReason.Sweep)]
    public async Task A_captured_or_sweep_job_for_an_item_with_a_final_status_is_skipped(string reason)
    {
        await store.CreateIfAbsentAsync(Items.New("a", status: "needs-extractor"), CancellationToken.None);
        await Enqueue("a", reason);

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(0, fetchHandler.Runs);
        Assert.Equal("needs-extractor", (await Stored("a")).Status);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_captured_job_for_an_item_left_in_processing_runs_again()
    {
        await store.CreateIfAbsentAsync(Items.New("a", status: "processing"), CancellationToken.None);
        await Enqueue("a");

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("summarised", (await Stored("a")).Status);
    }

    [Fact]
    public async Task A_reprocess_job_runs_also_for_a_final_status_and_passes_from_step()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        await processor.ProcessNextAsync(CancellationToken.None);
        await Enqueue("a", ProcessingReason.Reprocess, PipelineSteps.Summarise);

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(1, fetchHandler.Runs);
        Assert.Equal("summarised", (await Stored("a")).Status);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task Lanes_are_claimed_in_priority_order()
    {
        foreach (var id in new[] { "a", "b" })
        {
            await store.CreateIfAbsentAsync(Items.New(id), CancellationToken.None);
        }

        await Enqueue("a");
        await queue.EnqueueAsync(new ProcessingMessage("b", ProcessingReason.Captured, Lane: "fast"), CancellationToken.None);
        var laned = new JobProcessor(queue, store, store, runner, new WorkerOptions { Lanes = "fast, default" }, time, NullLogger<JobProcessor>.Instance);

        Assert.True(await laned.ProcessNextAsync(CancellationToken.None));
        Assert.Equal(("captured", "summarised"), ((await Stored("a")).Status, (await Stored("b")).Status));
        Assert.True(await laned.ProcessNextAsync(CancellationToken.None));
        Assert.Equal("summarised", (await Stored("a")).Status);
        Assert.False(await laned.ProcessNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_worker_with_the_default_options_claims_web_jobs_before_media_jobs()
    {
        await store.CreateIfAbsentAsync(Items.New("yt"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("web"), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("yt", ProcessingReason.Captured, Lane: "media"), CancellationToken.None);
        await Enqueue("web");
        var defaults = new JobProcessor(queue, store, store, runner, new WorkerOptions(), time, NullLogger<JobProcessor>.Instance);

        Assert.Equal("ask,default,media,knowledge", new WorkerOptions().Lanes);
        Assert.True(await defaults.ProcessNextAsync(CancellationToken.None));
        Assert.Equal(("summarised", "captured"), ((await Stored("web")).Status, (await Stored("yt")).Status));
        Assert.True(await defaults.ProcessNextAsync(CancellationToken.None));
        Assert.Equal("summarised", (await Stored("yt")).Status);
    }

    [Fact]
    public async Task A_worker_without_a_lane_in_its_list_leaves_that_lane_alone()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Captured, Lane: "slow"), CancellationToken.None);

        Assert.False(await processor.ProcessNextAsync(CancellationToken.None));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task A_job_of_an_unknown_kind_is_poisoned_without_work()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Captured, Kind: "research"), CancellationToken.None);

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));

        Assert.Equal(0, fetchHandler.Runs);
        Assert.Equal("captured", (await Stored("a")).Status);
        Assert.Single(queue.PoisonMessages);
    }

    [Fact]
    public async Task Shutdown_during_a_run_releases_the_job_without_an_attempt_and_sets_the_status_back()
    {
        await store.CreateIfAbsentAsync(Items.New("a", status: "summarised"), CancellationToken.None);
        await Enqueue("a", ProcessingReason.Reprocess);
        using var shutdown = new CancellationTokenSource();
        fetch = _ =>
        {
            shutdown.Cancel();
            throw new OperationCanceledException(shutdown.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(shutdown.Token));

        Assert.Equal("summarised", (await Stored("a")).Status);
        Assert.Null((await Stored("a")).Progress);
        var again = await queue.ClaimAsync(options.Lease, null, CancellationToken.None);
        Assert.Equal(1, again?.Attempts);
    }

    [Fact]
    public async Task A_finished_item_is_completed_not_failed_when_the_job_is_over_the_attempt_limit()
    {
        await store.CreateIfAbsentAsync(Items.New("a", status: "summarised"), CancellationToken.None);
        await Enqueue("a");
        for (var crash = 0; crash < options.MaxAttempts; crash++)
        {
            await queue.ClaimAsync(options.Lease, null, CancellationToken.None);
            time.Now += options.Lease + TimeSpan.FromSeconds(1);
        }

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("summarised", (await Stored("a")).Status);
        Assert.Empty(queue.PoisonMessages);
    }

    [Fact]
    public async Task A_poison_that_finds_the_lease_lost_still_fails_the_item_first()
    {
        var lossy = new LeaseLosingQueue(queue);
        var processorWithLoss = new JobProcessor(lossy, store, store, runner, options, time, NullLogger<JobProcessor>.Instance);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        for (var crash = 0; crash < options.MaxAttempts; crash++)
        {
            await queue.ClaimAsync(options.Lease, null, CancellationToken.None);
            time.Now += options.Lease + TimeSpan.FromSeconds(1);
        }

        await processorWithLoss.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("failed", (await Stored("a")).Status);
        Assert.Empty(queue.PoisonMessages);
    }

    [Fact]
    public async Task A_lost_lease_on_complete_or_abandon_changes_nothing_else()
    {
        var lossy = new LeaseLosingQueue(queue);
        var processorWithLoss = new JobProcessor(lossy, store, store, runner, options, time, NullLogger<JobProcessor>.Instance);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        Assert.True(await processorWithLoss.ProcessNextAsync(CancellationToken.None));

        Assert.Equal("summarised", (await Stored("a")).Status);
        Assert.Single(queue.Messages); // the complete found the lease lost: the job stays for the lease holder
    }

    [Fact]
    public async Task A_usage_limit_releases_the_job_for_the_quota_delay_without_counting_the_attempt()
    {
        var quota = new FakeHandler(PipelineSteps.Summarise, "Summarise", _ => StepOutcome.Stop(StepStatus.BlockedQuota, "usage limit reached"));
        var quotaRunner = new PipelineRunner(
            new HandlerRegistry([fetchHandler, quota], [PipelineSteps.Fetch, PipelineSteps.Summarise]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        var quotaProcessor = new JobProcessor(queue, store, store, quotaRunner, new WorkerOptions { MaxAttempts = 2, Lease = TimeSpan.FromMinutes(10), QuotaDelay = TimeSpan.FromHours(1) }, time, NullLogger<JobProcessor>.Instance);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        Assert.True(await quotaProcessor.ProcessNextAsync(CancellationToken.None));

        Assert.Equal("blocked-quota", (await Stored("a")).Status);
        time.Now += TimeSpan.FromMinutes(59);
        Assert.Null(await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None));
        time.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(1, (await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None))?.Attempts);
    }

    private (PipelineRunner Runner, JobProcessor Processor, FakeHandler Distil) WithDistil(Func<PipelineContext, StepOutcome> distil)
    {
        var handler = new FakeHandler(PipelineSteps.Distil, "Distil", distil);
        var steps = new[] { PipelineSteps.Fetch, PipelineSteps.Extract, PipelineSteps.Summarise, PipelineSteps.Distil };
        var handlers = new IHandler[]
        {
            fetchHandler,
            new FakeHandler(PipelineSteps.Extract, "Extract", c => { c.Text = "text"; return StepOutcome.Done([]); }),
            new FakeHandler(PipelineSteps.Summarise, "Summarise", c => { c.Summary = "summary"; return StepOutcome.Done([]); }),
            handler,
        };
        var knowledgeRunner = new PipelineRunner(new HandlerRegistry(handlers, steps), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        var knowledgeOptions = new WorkerOptions { MaxAttempts = 2, Lease = TimeSpan.FromMinutes(10), QuotaDelay = TimeSpan.FromHours(1) };
        return (knowledgeRunner, new JobProcessor(queue, store, store, knowledgeRunner, knowledgeOptions, time, NullLogger<JobProcessor>.Instance), handler);
    }

    [Fact]
    public async Task A_capture_run_stops_before_distil_and_queues_a_knowledge_job_that_runs_it()
    {
        var (_, knowledge, distil) = WithDistil(_ => StepOutcome.Done([]));
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        Assert.True(await knowledge.ProcessNextAsync(CancellationToken.None));

        Assert.Equal(("summarised", 0), ((await Stored("a")).Status, distil.Runs));
        var job = Assert.Single(queue.Messages);
        Assert.Equal((ProcessingReason.Reprocess, PipelineSteps.Distil, QueueLanes.Knowledge), (job.Reason, job.FromStep, job.Lane));

        Assert.True(await knowledge.ProcessNextAsync(CancellationToken.None));

        Assert.Equal(("summarised", 1, "summary"), ((await Stored("a")).Status, distil.Runs, (await Stored("a")).Summary));
        Assert.Empty(queue.Messages);
        Assert.Equal(PipelineSteps.Distil, (await Steps("a")).Last().Step);
    }

    [Fact]
    public async Task A_usage_limit_in_distil_releases_the_knowledge_job_without_counting_the_attempt()
    {
        var (_, knowledge, _) = WithDistil(_ => StepOutcome.Stop(StepStatus.BlockedQuota, "usage limit reached"));
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        await knowledge.ProcessNextAsync(CancellationToken.None);

        Assert.True(await knowledge.ProcessNextAsync(CancellationToken.None));

        Assert.Equal("blocked-quota", (await Stored("a")).Status);
        time.Now += TimeSpan.FromMinutes(59);
        Assert.Null(await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, CancellationToken.None));
        time.Now += TimeSpan.FromMinutes(2);
        var job = await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, CancellationToken.None);
        Assert.Equal(1, job?.Attempts);
    }

    [Fact]
    public async Task A_plan_without_a_distil_handler_has_no_distil_step_and_queues_no_follow_up()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("summarised", (await Stored("a")).Status);
        Assert.Empty(queue.Messages);
        var registry = new HandlerRegistry([fetchHandler], [PipelineSteps.Fetch, PipelineSteps.Distil]);
        Assert.Equal([PipelineSteps.Fetch], registry.Plan(await Stored("a")).Select(p => p.Step));
    }

    [Fact]
    public async Task The_lanes_are_polled_with_knowledge_last()
    {
        var (_, knowledge, distil) = WithDistil(_ => StepOutcome.Done([]));
        foreach (var id in new[] { "a", "b" })
        {
            await store.CreateIfAbsentAsync(Items.New(id), CancellationToken.None);
        }

        await Enqueue("a");
        await knowledge.ProcessNextAsync(CancellationToken.None); // a is summarised, its knowledge job waits
        await Enqueue("b");

        await knowledge.ProcessNextAsync(CancellationToken.None);

        Assert.Equal("summarised", (await Stored("b")).Status);
        Assert.Equal(0, distil.Runs);
        await knowledge.ProcessNextAsync(CancellationToken.None); // b's own knowledge job was queued after a's: a runs first
        Assert.Equal(1, distil.Runs);
    }

    [Fact]
    public async Task The_lease_is_renewed_every_third_of_the_lease_while_a_job_runs()
    {
        var counting = new RenewCountingQueue(queue);
        var leaseTime = new FakeTimeProvider(time.Now);
        var started = new TaskCompletionSource();
        using var release = new ManualResetEventSlim();
        var slow = new FakeHandler(PipelineSteps.Fetch, "Slow", c =>
        {
            started.SetResult();
            release.Wait(TestWait.Hang);
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", "x");
            return StepOutcome.Done([]);
        });
        var slowRunner = new PipelineRunner(new HandlerRegistry([slow], [PipelineSteps.Fetch]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        var slowProcessor = new JobProcessor(counting, store, store, slowRunner, new WorkerOptions { Lease = TimeSpan.FromMilliseconds(300) }, leaseTime, NullLogger<JobProcessor>.Instance);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        var run = Task.Run(() => slowProcessor.ProcessNextAsync(CancellationToken.None));
        await started.Task.WaitAsync(TestWait.Hang);
        // The first third of the lease: no renewal yet. Then each third renews once (a step before the timer exists is lost, so repeat it).
        var beforeTheHandler = counting.Renewals;
        leaseTime.Advance(TimeSpan.FromMilliseconds(99));
        Assert.Equal(beforeTheHandler, counting.Renewals);
        await TestWait.UntilAsync(() =>
        {
            leaseTime.Advance(TimeSpan.FromMilliseconds(100));
            return counting.Renewals >= beforeTheHandler + 3;
        });

        release.Set();
        await run.WaitAsync(TestWait.Hang);
        Assert.Empty(queue.Messages);
        Assert.Equal("processed", (await Stored("a")).Status);
    }

    [Fact]
    public async Task A_renewal_that_finds_the_lease_lost_stops_the_run_and_leaves_the_job()
    {
        var waiting = new WaitingHandler();
        var lossy = new RenewCountingQueue(queue);
        var leaseTime = new FakeTimeProvider(time.Now);
        var waitRunner = new PipelineRunner(new HandlerRegistry([waiting], [PipelineSteps.Fetch]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        var lossyProcessor = new JobProcessor(lossy, store, store, waitRunner, new WorkerOptions { Lease = TimeSpan.FromMilliseconds(300) }, leaseTime, NullLogger<JobProcessor>.Instance);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        var run = lossyProcessor.ProcessNextAsync(CancellationToken.None);
        await waiting.Started.Task.WaitAsync(TestWait.Hang);
        lossy.Held = 0;
        await TestWait.UntilAsync(() =>
        {
            leaseTime.Advance(TimeSpan.FromMilliseconds(100));
            return waiting.Cancelled.Task.IsCompleted;
        });

        Assert.True(await run.WaitAsync(TestWait.Hang));
        Assert.Single(queue.Messages);
        Assert.Equal("processing", (await Stored("a")).Status); // the new claimer runs it again
    }

    private JobProcessor With(IProcessingQueue other, params IHandler[] handlers) => new(other, store, store,
        new PipelineRunner(new HandlerRegistry(handlers, [PipelineSteps.Fetch, PipelineSteps.Extract, PipelineSteps.Summarise]), store, store, store, time, NullLogger<PipelineRunner>.Instance),
        options, time, NullLogger<JobProcessor>.Instance);

    [Theory]
    [InlineData(0, "captured", null, 0, null)]
    [InlineData(1, "processing", null, 0, null)]
    [InlineData(2, "processing", "fetch", 0, null)]
    [InlineData(3, "processing", "fetch", 1, null)]
    [InlineData(4, "processing", "extract", 1, null)]
    [InlineData(5, "processing", "extract", 2, null)]
    [InlineData(6, "processing", "summarise", 2, null)]
    [InlineData(7, "processing", "summarise", 3, "summary")]
    [InlineData(8, "summarised", null, 3, "summary")]
    public async Task A_run_that_lost_its_lease_writes_nothing_more(int held, string status, string? progress, int results, string? summary)
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        await With(new RenewCountingQueue(queue) { Held = held }, fetchHandler,
            new FakeHandler(PipelineSteps.Extract, "Extract", c => { c.Text = "text"; return StepOutcome.Done([]); }),
            new FakeHandler(PipelineSteps.Summarise, "Summarise", c => { c.Summary = "summary"; return StepOutcome.Done([]); }))
            .ProcessNextAsync(CancellationToken.None);

        var item = await Stored("a");
        Assert.Equal((status, progress, summary), (item.Status, item.Progress?.Step, item.Summary));
        Assert.Equal(results, (await Steps("a")).Count);
        Assert.Equal(results >= 2 ? "text" : null, await ((IContentStore)store).ReadAsync("a", Artifacts.Text, CancellationToken.None));
    }

    [Fact]
    public async Task A_failed_step_of_a_run_that_lost_its_lease_is_not_stored()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        fetch = _ => throw new HttpRequestException("HTTP 503");

        await With(new RenewCountingQueue(queue) { Held = 2 }, fetchHandler).ProcessNextAsync(CancellationToken.None);

        Assert.Empty(await Steps("a"));
    }

    [Fact]
    public async Task A_lease_lost_after_the_last_allowed_attempt_fails_nothing_and_poisons_nothing()
    {
        options.MaxAttempts = 1;
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        fetch = _ => throw new HttpRequestException("HTTP 503");

        await With(new RenewCountingQueue(queue) { Held = 3 }, fetchHandler).ProcessNextAsync(CancellationToken.None);

        Assert.Equal("processing", (await Stored("a")).Status);
        Assert.Equal("fetch", Assert.Single(await Steps("a")).Step);
        Assert.Empty(queue.PoisonMessages);
    }

    [Fact]
    public async Task A_shutdown_of_a_run_that_lost_its_lease_leaves_the_item_and_the_job()
    {
        await store.CreateIfAbsentAsync(Items.New("a", status: "summarised"), CancellationToken.None);
        await Enqueue("a", ProcessingReason.Reprocess);
        var lossy = new RenewCountingQueue(queue);
        using var shutdown = new CancellationTokenSource();
        fetch = _ =>
        {
            lossy.Held = 0;
            shutdown.Cancel();
            throw new OperationCanceledException(shutdown.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => With(lossy, fetchHandler).ProcessNextAsync(shutdown.Token));

        Assert.Equal("processing", (await Stored("a")).Status);
        Assert.Null(await queue.ClaimAsync(options.Lease, null, CancellationToken.None));
    }

    [Fact]
    public async Task The_renewal_before_a_write_waits_for_the_renewal_in_flight()
    {
        var slowRenewals = new SlowRenewalQueue(queue);
        var leaseTime = new FakeTimeProvider(time.Now);
        var handler = new FakeHandler(PipelineSteps.Fetch, "Fetch", c =>
        {
            slowRenewals.Hold();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!slowRenewals.InFlight.Task.IsCompleted && waited.Elapsed < TestWait.Hang)
            {
                leaseTime.Advance(TimeSpan.FromMilliseconds(100));
                Thread.Sleep(1);
            }

            _ = Task.Delay(200).ContinueWith(_ => slowRenewals.Release(), TaskScheduler.Default);
            return StepOutcome.Done([]);
        });
        var slowRunner = new PipelineRunner(new HandlerRegistry([handler], [PipelineSteps.Fetch]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        var processorWithSlow = new JobProcessor(slowRenewals, store, store, slowRunner, new WorkerOptions { Lease = TimeSpan.FromMilliseconds(300) }, leaseTime, NullLogger<JobProcessor>.Instance);
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");

        await processorWithSlow.ProcessNextAsync(CancellationToken.None).WaitAsync(TestWait.Hang);

        Assert.True(slowRenewals.InFlight.Task.IsCompleted);
        Assert.Equal(1, slowRenewals.MostAtOnce);
        Assert.Equal("processed", (await Stored("a")).Status);
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(7, 1800)]
    [InlineData(40, 1800)]
    public void Back_off_doubles_per_attempt_up_to_the_maximum(int attempt, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), processor.Backoff(attempt));
}

/// <summary>A handler that waits until the run is cancelled.</summary>
internal sealed class WaitingHandler : IHandler
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Step => PipelineSteps.Fetch;

    public string Name => "Waiting";

    public string Version => "1";

    public bool CanHandle(CaptureItem item) => true;

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        try
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Cancelled.TrySetResult();
            throw;
        }

        return StepOutcome.Done([]);
    }
}

/// <summary>A queue that counts renewals and passes everything to the inner queue. After <see cref="Held"/> renewals the lease is lost.</summary>
internal sealed class RenewCountingQueue(IProcessingQueue inner) : IProcessingQueue
{
    private int renewals;

    public int Renewals => renewals;

    public int Held { get; set; } = int.MaxValue;

    public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken) => inner.EnqueueAsync(message, cancellationToken);

    public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => inner.ClaimAsync(lease, lane, cancellationToken);

    public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken)
    {
        return Interlocked.Increment(ref renewals) > Held ? Task.FromResult<QueueJob?>(null) : inner.RenewAsync(job, lease, cancellationToken);
    }

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => inner.CompleteAsync(job, cancellationToken);

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.AbandonAsync(job, delay, cancellationToken);

    public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.ReleaseAsync(job, delay, cancellationToken);

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => inner.PoisonAsync(job, cancellationToken);

    public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => inner.IsEmptyAsync(lanes, cancellationToken);
}

/// <summary>A queue whose renewals wait after <see cref="Hold"/> until <see cref="Release"/>, and that counts how many run at once.</summary>
internal sealed class SlowRenewalQueue(IProcessingQueue inner) : IProcessingQueue
{
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool holding;
    private int running;

    public TaskCompletionSource InFlight { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int MostAtOnce { get; private set; }

    public void Hold() => holding = true;

    public void Release() => released.TrySetResult();

    public async Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken)
    {
        MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref running));
        if (holding)
        {
            InFlight.TrySetResult();
            await released.Task;
        }

        Interlocked.Decrement(ref running);
        return await inner.RenewAsync(job, lease, CancellationToken.None);
    }

    public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken) => inner.EnqueueAsync(message, cancellationToken);

    public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => inner.ClaimAsync(lease, lane, cancellationToken);

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => inner.CompleteAsync(job, cancellationToken);

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.AbandonAsync(job, delay, cancellationToken);

    public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.ReleaseAsync(job, delay, cancellationToken);

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => inner.PoisonAsync(job, cancellationToken);

    public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => inner.IsEmptyAsync(lanes, cancellationToken);
}

/// <summary>A queue whose complete, abandon, release and poison always find the lease lost.</summary>
internal sealed class LeaseLosingQueue(IProcessingQueue inner) : IProcessingQueue
{
    public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken) => inner.EnqueueAsync(message, cancellationToken);

    public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => inner.ClaimAsync(lease, lane, cancellationToken);

    public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) => inner.RenewAsync(job, lease, cancellationToken);

    public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => Task.FromResult(false);

    public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => inner.IsEmptyAsync(lanes, cancellationToken);
}

public class SweeperTests
{
    private readonly ManualTime time = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue = new();

    private readonly InMemoryResearchStore research;

    public SweeperTests() => research = new InMemoryResearchStore(time);

    private Sweeper Sweeper(string lanes = "default,media") => new(store, research, queue, time, new WorkerOptions { StuckAfter = TimeSpan.FromMinutes(10), Lanes = lanes }, NullLogger<Sweeper>.Instance);

    [Fact]
    public async Task A_waiting_vault_sync_job_does_not_stop_the_sweep()
    {
        await store.CreateIfAbsentAsync(new CaptureItem("stuck", 2, "https://example.com/stuck", null, null, null, "web", CaptureStatus.Captured,
            "2026-01-01T00:00:00.000Z", "2026-01-01T00:00:00.000Z", "web", null, [], [], null, "2026-01-01T00:00:00.000Z"), CancellationToken.None);
        await queue.EnqueueAsync(JobKinds.VaultSyncMessage(new ItemOwner("github", "1")), CancellationToken.None);
        var options = new WorkerOptions { Lanes = "default,knowledge" };

        var swept = await new Sweeper(store, research, queue, time, options, NullLogger<Sweeper>.Instance, queue).SweepAsync(CancellationToken.None);

        Assert.Equal(1, swept);
    }

    [Fact]
    public async Task Queues_only_items_in_captured_received_before_the_cutoff_archived_ones_too()
    {
        await store.CreateIfAbsentAsync(Items.New("old", receivedAt: "2026-11-29T11:49:59.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("at-cutoff", receivedAt: "2026-11-29T11:50:00.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("new", receivedAt: "2026-11-29T11:50:01.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("done", status: "summarised", receivedAt: "2026-11-28T00:00:00.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("archived", receivedAt: "2026-11-28T00:00:00.000Z") with { ArchivedAt = "2026-11-28T00:00:00.000Z" }, CancellationToken.None);

        Assert.Equal(2, await Sweeper().SweepAsync(CancellationToken.None));

        Assert.Equal(["archived", "old"], queue.Messages.Select(m => m.ItemId).Order(StringComparer.Ordinal));
        Assert.All(queue.Messages, m => Assert.Equal(ProcessingReason.Sweep, m.Reason));
    }

    [Fact]
    public async Task Queues_a_youtube_item_in_lane_media()
    {
        await store.CreateIfAbsentAsync(Items.New("yt", receivedAt: "2026-11-29T11:00:00.000Z") with { SourceType = SourceTypes.YouTube }, CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("web", receivedAt: "2026-11-29T11:00:00.000Z"), CancellationToken.None);

        await Sweeper().SweepAsync(CancellationToken.None);

        Assert.Equal([("web", null), ("yt", "media")], queue.Messages.Select(m => (m.ItemId, m.Lane)).Order());
    }

    [Fact]
    public async Task Does_nothing_while_the_queue_has_a_job_so_no_item_gets_a_second_job()
    {
        await store.CreateIfAbsentAsync(Items.New("old", receivedAt: "2026-11-28T00:00:00.000Z"), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("old", ProcessingReason.Captured), CancellationToken.None);
        await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None);

        Assert.Equal(0, await Sweeper().SweepAsync(CancellationToken.None));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task A_job_in_a_lane_the_worker_does_not_serve_does_not_stop_the_sweep_and_its_items_are_skipped()
    {
        await store.CreateIfAbsentAsync(Items.New("web", receivedAt: "2026-11-28T00:00:00.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("yt", receivedAt: "2026-11-28T00:00:00.000Z") with { SourceType = SourceTypes.YouTube }, CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("other", ProcessingReason.Captured, Lane: QueueLanes.Media), CancellationToken.None);

        Assert.Equal(1, await Sweeper("default").SweepAsync(CancellationToken.None));
        Assert.Equal(0, await Sweeper("media").SweepAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Queues_a_stuck_item_of_every_owner()
    {
        // The sweep reads unscoped: an owned item that is stuck in captured gets a job again, as an unowned one does (review of #460).
        await store.CreateIfAbsentAsync(Items.New("owned", receivedAt: "2026-11-28T00:00:00.000Z") with { Owner = new ItemOwner("github", "42") }, CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("unowned", receivedAt: "2026-11-28T00:00:00.000Z"), CancellationToken.None);

        Assert.Equal(2, await Sweeper().SweepAsync(CancellationToken.None));
        Assert.Equal(["owned", "unowned"], queue.Messages.Select(m => m.ItemId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Reads_every_page()
    {
        for (var i = 0; i < 250; i++)
        {
            await store.CreateIfAbsentAsync(Items.New($"i{i:D3}", receivedAt: "2026-11-28T00:00:00.000Z"), CancellationToken.None);
        }

        Assert.Equal(250, await Sweeper().SweepAsync(CancellationToken.None));
        Assert.Equal(250, queue.Messages.Select(m => m.ItemId).Distinct().Count());
    }

    [Fact]
    public async Task Queues_a_run_for_each_research_with_a_queued_run_and_no_job()
    {
        var first = await QueuedRunAsync("t1");
        var second = await QueuedRunAsync("t2");
        var owner = new KnowledgeOwner("github", "42");
        var stopped = (await research.StartAsync(owner, "t3", "Question?", false, CancellationToken.None))!;
        await research.ChangeAsync(owner, stopped.Id, null, true, null, CancellationToken.None);

        Assert.Equal(2, await Sweeper("default,knowledge").SweepAsync(CancellationToken.None));

        Assert.Equal(new[] { first, second }.Order(StringComparer.Ordinal), queue.Messages.Select(m => m.ItemId).Order(StringComparer.Ordinal));
        Assert.All(queue.Messages, m => Assert.Equal((ProcessingReason.ResearchRun, JobKinds.ResearchRun, QueueLanes.Knowledge), (m.Reason, m.Kind, m.Lane)));
    }

    [Fact]
    public async Task Queues_no_research_run_when_the_worker_does_not_serve_lane_knowledge()
    {
        await QueuedRunAsync("t1");

        Assert.Equal(0, await Sweeper("default,media").SweepAsync(CancellationToken.None));
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task Queues_no_research_run_while_the_queue_has_a_job()
    {
        await QueuedRunAsync("t1");
        await queue.EnqueueAsync(new ProcessingMessage("other", ProcessingReason.Captured), CancellationToken.None);

        Assert.Equal(0, await Sweeper("default,knowledge").SweepAsync(CancellationToken.None));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task Queues_a_run_for_research_that_stays_running_or_waiting_with_no_job()
    {
        var running = await QueuedRunAsync("t1");
        var run = (await research.BeginRunAsync(running, CancellationToken.None))!.Value;
        var waiting = await QueuedRunAsync("t2");
        await research.WaitRunAsync(waiting, (await research.BeginRunAsync(waiting, CancellationToken.None))!.Value, CancellationToken.None);

        Assert.Equal(2, await Sweeper("default,knowledge").SweepAsync(CancellationToken.None));

        Assert.Equal(new[] { running, waiting }.Order(StringComparer.Ordinal), queue.Messages.Select(m => m.ItemId).Order(StringComparer.Ordinal));
        Assert.All(queue.Messages, m => Assert.Equal(JobKinds.ResearchRun, m.Kind));
        Assert.False(await research.FailRunAsync(running, "boom", run, CancellationToken.None));
    }

    [Fact]
    public async Task Queues_a_job_for_each_old_chat_message_that_is_not_final()
    {
        var owner = new KnowledgeOwner("github", "42");
        var id = (await research.StartAsync(owner, "t1", "Question?", false, CancellationToken.None))!.Id;
        var pending = (await research.AddMessageAsync(owner, id, "Pending?", CancellationToken.None))!;
        var answering = (await research.AddMessageAsync(owner, id, "Answering?", CancellationToken.None))!;
        await research.SetMessageStatusAsync(answering.Id, AskStatus.Answering, null, CancellationToken.None);
        var failed = (await research.AddMessageAsync(owner, id, "Failed?", CancellationToken.None))!;
        await research.SetMessageStatusAsync(failed.Id, AskStatus.Failed, "boom", CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(11);
        await research.AddMessageAsync(owner, id, "Just asked?", CancellationToken.None);

        Assert.Equal(2, await Sweeper("ask,default").SweepAsync(CancellationToken.None));

        Assert.Equal(new[] { pending.Id, answering.Id }.Order(StringComparer.Ordinal), queue.Messages.Select(m => m.ItemId).Order(StringComparer.Ordinal));
        Assert.All(queue.Messages, m => Assert.Equal((ProcessingReason.ResearchChat, JobKinds.ResearchChat, QueueLanes.Ask), (m.Reason, m.Kind, m.Lane)));
    }

    [Fact]
    public async Task Queues_no_chat_job_when_the_worker_does_not_serve_lane_ask()
    {
        var owner = new KnowledgeOwner("github", "42");
        var id = (await research.StartAsync(owner, "t1", "Question?", false, CancellationToken.None))!.Id;
        await research.AddMessageAsync(owner, id, "Pending?", CancellationToken.None);
        time.Now += TimeSpan.FromMinutes(11);

        Assert.Equal(0, await Sweeper("default,media").SweepAsync(CancellationToken.None));
        Assert.Empty(queue.Messages);
    }

    private async Task<string> QueuedRunAsync(string topicId)
    {
        var started = (await research.StartAsync(new KnowledgeOwner("github", "42"), topicId, "Question?", false, CancellationToken.None))!;
        Assert.True(await research.RequestRunAsync(started.Id, CancellationToken.None));
        return started.Id;
    }
}
