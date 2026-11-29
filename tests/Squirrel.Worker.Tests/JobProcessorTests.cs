using Microsoft.Extensions.Logging.Abstractions;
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
    private readonly JobProcessor processor;

    public JobProcessorTests()
    {
        queue = new InMemoryProcessingQueue(time);
        fetchHandler = new FakeHandler(PipelineSteps.Fetch, "Fetch", c => fetch(c));
        var extract = new FakeHandler(PipelineSteps.Extract, "Extract", c =>
        {
            c.Text = "text";
            return StepOutcome.Done([], "text");
        });
        var summarise = new FakeHandler(PipelineSteps.Summarise, "Summarise", c =>
        {
            c.Summary = "summary";
            return StepOutcome.Done([]);
        });
        var runner = new PipelineRunner(new HandlerRegistry([fetchHandler, extract, summarise]), store, store, time, NullLogger<PipelineRunner>.Instance);
        processor = new JobProcessor(queue, store, runner, options, NullLogger<JobProcessor>.Instance);
    }

    private async Task<CaptureItem> Stored(string id) => (await store.GetAsync(id, CancellationToken.None))!;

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
        Assert.Null(await queue.ClaimAsync(TimeSpan.FromMinutes(1), CancellationToken.None));
        time.Now += TimeSpan.FromSeconds(2);
        Assert.Equal(2, (await queue.ClaimAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!.Attempts);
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
        Assert.Equal(("pipeline", "Stopped after 2 attempts. Last error: fetch: HTTP 503"), (item.Steps[^1].Step, item.Steps[^1].Error));
        Assert.Equal([new ProcessingMessage("a", "captured")], queue.PoisonMessages);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_claim_above_the_maximum_attempts_poisons_without_running_for_example_after_crashes()
    {
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await Enqueue("a");
        for (var crash = 0; crash < options.MaxAttempts; crash++)
        {
            // A worker that dies keeps the lease until it ends.
            await queue.ClaimAsync(options.Lease, CancellationToken.None);
            time.Now += options.Lease + TimeSpan.FromSeconds(1);
        }

        await processor.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(0, fetchHandler.Runs);
        Assert.Equal("failed", (await Stored("a")).Status);
        Assert.Equal("Stopped after 3 attempts. Last error: unknown", (await Stored("a")).Steps[^1].Error);
        Assert.Single(queue.PoisonMessages);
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

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(7, 1800)]
    [InlineData(40, 1800)]
    public void Back_off_doubles_per_attempt_up_to_the_maximum(int attempt, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), processor.Backoff(attempt));
}

public class SweeperTests
{
    private readonly ManualTime time = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue = new();

    private Sweeper Sweeper() => new(store, queue, time, new WorkerOptions { StuckAfter = TimeSpan.FromMinutes(10) }, NullLogger<Sweeper>.Instance);

    [Fact]
    public async Task Queues_only_items_in_captured_received_before_the_cutoff_archived_ones_too()
    {
        await store.CreateIfAbsentAsync(Items.New("old", receivedAt: "2026-11-29T11:49:59.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("new", receivedAt: "2026-11-29T11:50:01.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("done", status: "summarised", receivedAt: "2026-11-28T00:00:00.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("archived", receivedAt: "2026-11-28T00:00:00.000Z") with { ArchivedAt = "2026-11-28T00:00:00.000Z" }, CancellationToken.None);

        Assert.Equal(2, await Sweeper().SweepAsync(CancellationToken.None));

        Assert.Equal(["archived", "old"], queue.Messages.Select(m => m.ItemId).Order(StringComparer.Ordinal));
        Assert.All(queue.Messages, m => Assert.Equal(ProcessingReason.Sweep, m.Reason));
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
}
