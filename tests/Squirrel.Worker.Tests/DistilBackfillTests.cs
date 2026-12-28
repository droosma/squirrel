using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The distil backfill job (D94): which items, newest first, batches, the daily cap and the other lanes.</summary>
public class DistilBackfillTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ProcessingMessage Message = new(JobKinds.DistilBackfill, ProcessingReason.Reprocess, Kind: JobKinds.DistilBackfill, Lane: QueueLanes.Knowledge);

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue;
    private readonly KnowledgeOptions options = new() { BackfillBatch = 2, BackfillPerDay = 3 };

    public DistilBackfillTests() => queue = new InMemoryProcessingQueue(time);

    private DistilBackfillJob NewJob() => new(store, store, queue, options, new BackfillBudget(options, time), time);

    private async Task AddAsync(string id, int day, string? distilVersion = null, string status = "summarised", string? summary = "s")
    {
        var stamp = $"2026-11-{day:00}T10:00:00.000Z";
        await store.CreateIfAbsentAsync(Items.New(id, status, stamp) with { Summary = summary }, Ct);
        if (distilVersion is not null)
        {
            await ((IStepStore)store).AddAsync(id, new CaptureStep("distil", "KnowledgeDistil", distilVersion, "done", null, null, null, null), Ct);
        }
    }

    private IEnumerable<string> Pending => queue.Messages.Where(m => m.Kind is null).Select(m => m.ItemId);

    [Fact]
    public async Task DistilBackfill_queues_newest_first_in_batches_of_the_batch_size_and_skips_items_with_a_current_distil_result()
    {
        await AddAsync("d1", 1);
        await AddAsync("d2", 2);
        await AddAsync("d3", 3, KnowledgeDistil.CurrentVersion);
        await AddAsync("d4", 4);
        await AddAsync("old", 5, "0"); // an older handler version: queued again
        await AddAsync("nosummary", 6, summary: null);
        await AddAsync("failed", 7, status: "failed");
        var job = NewJob();

        var first = await job.RunAsync(Message, false, Ct);

        Assert.Equal(KindJobStatus.Later, first.Status);
        Assert.Equal(["old", "d4"], Pending);
        var queued = queue.Messages.Where(m => m.Kind is null).ToList();
        Assert.All(queued, m => Assert.Equal((ProcessingReason.Reprocess, PipelineSteps.Distil, QueueLanes.Knowledge), (m.Reason, m.FromStep, m.Lane)));

        // The queued items are not queued again by the next batch (the cap of 3 leaves room for one).
        var second = await job.RunAsync(Message, false, Ct);
        Assert.Equal(KindJobStatus.Later, second.Status);
        Assert.Equal(["old", "d4", "d2"], Pending);
    }

    [Fact]
    public async Task DistilBackfill_queues_the_items_of_every_owner()
    {
        await store.CreateIfAbsentAsync(Items.New("theirs", "summarised") with { Summary = "s", Owner = new ItemOwner("github", "2") }, Ct);

        await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal(["theirs"], Pending);
    }

    [Fact]
    public async Task DistilBackfill_stops_at_the_daily_cap_and_continues_the_next_day()
    {
        foreach (var n in Enumerable.Range(1, 6))
        {
            await AddAsync($"i{n}", n);
        }

        var job = NewJob();
        await job.RunAsync(Message, false, Ct);
        await job.RunAsync(Message, false, Ct);
        var capped = await job.RunAsync(Message, false, Ct);

        Assert.Equal(3, Pending.Count());
        Assert.Equal(KindJobStatus.Later, capped.Status);
        Assert.Equal(TimeSpan.FromHours(12), capped.Delay);

        time.Advance(TimeSpan.FromHours(12));
        await job.RunAsync(Message, false, Ct);

        Assert.Equal(5, Pending.Count());
    }

    [Fact]
    public async Task DistilBackfill_resumes_after_a_crash_by_selecting_items_without_a_distil_result()
    {
        foreach (var n in Enumerable.Range(1, 4))
        {
            await AddAsync($"i{n}", n);
        }

        await NewJob().RunAsync(Message, false, Ct); // queues i4, i3; then the worker crashes and its memory is gone
        foreach (var id in new[] { "i4", "i3" })
        {
            await ((IStepStore)store).AddAsync(id, new CaptureStep("distil", "KnowledgeDistil", KnowledgeDistil.CurrentVersion, "done", null, null, null, null), Ct);
        }

        await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal(["i4", "i3", "i2", "i1"], Pending);
    }

    [Fact]
    public async Task DistilBackfill_queues_nothing_when_no_older_item_gets_the_version()
    {
        await AddAsync("a", 1);
        var job = new DistilBackfillJob(store, store, queue, options, new BackfillBudget(options, time), time) { Older = OlderItems.None };

        Assert.Equal(KindJobStatus.Done, (await job.RunAsync(Message, false, Ct)).Status);
        Assert.Empty(Pending);
    }

    [Fact]
    public async Task DistilBackfill_stops_at_the_newest_items_of_each_owner()
    {
        options.BackfillBatch = options.BackfillPerDay = 500;
        foreach (var n in Enumerable.Range(0, 205))
        {
            var minute = $"2026-11-01T{n / 60:00}:{n % 60:00}:00.000Z";
            await store.CreateIfAbsentAsync(Items.New($"a{n}", "summarised", minute) with { Summary = "s", Owner = new ItemOwner("github", "1") }, Ct);
            await store.CreateIfAbsentAsync(Items.New($"b{n}", "summarised", minute) with { Summary = "s", Owner = new ItemOwner("github", "2") }, Ct);
        }

        var job = new DistilBackfillJob(store, store, queue, options, new BackfillBudget(options, time), time) { Older = new OlderItems(200) };
        await job.RunAsync(Message, false, Ct);
        await job.RunAsync(Message, false, Ct);

        Assert.Equal(400, Pending.Count());
        Assert.DoesNotContain("a4", Pending);
        Assert.DoesNotContain("b4", Pending);
        Assert.Contains("a5", Pending);
        Assert.Contains("b5", Pending);
    }

    [Fact]
    public void DistilBackfill_takes_the_older_items_of_the_prompt_files() =>
        Assert.Equal(PromptFile.Load("distil.extract").Older, NewJob().Older);

    [Fact]
    public async Task DistilBackfill_completes_when_no_item_is_left()
    {
        await AddAsync("a", 1, KnowledgeDistil.CurrentVersion);

        Assert.Equal(KindJobStatus.Done, (await NewJob().RunAsync(Message, false, Ct)).Status);
        Assert.Empty(Pending);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("media")]
    public async Task DistilBackfill_waits_while_the_default_or_media_lane_has_a_job(string? lane)
    {
        await AddAsync("a", 1);
        await queue.EnqueueAsync(new ProcessingMessage("x", ProcessingReason.Captured, Lane: lane), Ct);

        var result = await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal((KindJobStatus.Later, options.BackfillPause), (result.Status, result.Delay));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task DistilBackfill_a_job_with_the_kind_is_run_by_the_worker_and_stays_queued_while_items_are_left()
    {
        await AddAsync("a", 1);
        var runner = new PipelineRunner(new HandlerRegistry([]), store, store, store, time, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);
        var processor = new JobProcessor(queue, store, store, runner, new WorkerOptions(), time, Microsoft.Extensions.Logging.Abstractions.NullLogger<JobProcessor>.Instance, [NewJob()]);
        await queue.EnqueueAsync(Message, Ct);

        Assert.True(await processor.ProcessNextAsync(Ct));

        Assert.Equal([JobKinds.DistilBackfill, null], queue.Messages.Select(m => m.Kind).OrderByDescending(k => k));
        Assert.Equal(["a"], Pending);
    }
}
