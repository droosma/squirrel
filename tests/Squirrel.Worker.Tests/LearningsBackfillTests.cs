using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The learnings backfill (D928): which items, the order, the daily limit, the other lanes, a usage limit and the start of the job.</summary>
public class LearningsBackfillTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly ProcessingMessage Message = new(JobKinds.LearningsBackfill, ProcessingReason.Sweep, Kind: JobKinds.LearningsBackfill, Lane: QueueLanes.Knowledge);

    private readonly ManualTime time = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue;
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly KnowledgeOptions options = new() { BackfillBatch = 2, BackfillPerDay = 3 };
    private BackfillBudget budget;

    public LearningsBackfillTests()
    {
        queue = new InMemoryProcessingQueue(time);
        knowledge = new InMemoryKnowledgeStore(store);
        budget = new BackfillBudget(options, time);
    }

    private LearningsBackfillJob NewJob() => new(store, store, store, knowledge, queue, Me, options, budget);

    private async Task AddAsync(string id, int minute, bool text = true, string url = "https://example.com/a", string? summary = "s")
    {
        var stamp = $"2026-11-01T{minute / 60:00}:{minute % 60:00}:00.000Z";
        await store.CreateIfAbsentAsync(Items.New(id, "summarised", stamp, url) with { Summary = summary }, Ct);
        if (text)
        {
            await ((IContentStore)store).SaveAsync(id, Artifacts.Text, "text", Ct);
        }
    }

    private Task RanAsync(string id, string status = "done", string? error = null, string? version = null) =>
        ((IStepStore)store).AddAsync(id, new CaptureStep(PipelineSteps.Learnings, "ItemLearnings", version ?? ItemLearnings.CurrentVersion, status, null, null,
            error is null ? null : System.Text.Json.JsonSerializer.SerializeToElement(new { error }), null), Ct);

    private IEnumerable<string> Pending => queue.Messages.Where(m => m.Kind is null).Select(m => m.ItemId);

    [Fact]
    public async Task It_queues_learnings_for_the_newest_items_that_have_text_a_summary_and_no_good_result()
    {
        options.BackfillBatch = 20;
        options.BackfillPerDay = 50;
        await AddAsync("new", 1);
        await AddAsync("good", 2);
        await RanAsync("good");
        await AddAsync("good-then-error", 3);
        await RanAsync("good-then-error");
        await RanAsync("good-then-error", error: "no");
        await AddAsync("twice", 4);
        await RanAsync("twice", error: "no");
        await RanAsync("twice", error: "no");
        await AddAsync("thrice", 5);
        foreach (var _ in Enumerable.Range(1, 3))
        {
            await RanAsync("thrice", error: "no");
        }

        await AddAsync("older-version", 6);
        await RanAsync("older-version", version: "0");
        await AddAsync("no-text", 7, text: false);
        await AddAsync("no-summary", 8, summary: null);
        await AddAsync("repo", 9, url: "https://github.com/a/b");
        await AddAsync("paper", 0, url: "https://arxiv.org/abs/2401.00001");
        await store.CreateIfAbsentAsync(Items.New("theirs", "summarised", "2026-11-02T00:00:00.000Z") with { Summary = "s", Owner = new ItemOwner("github", "2"), ArchivedAt = "2026-11-03T00:00:00.000Z" }, Ct);
        await ((IContentStore)store).SaveAsync("theirs", Artifacts.Text, "text", Ct);

        await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal(["theirs", "older-version", "twice", "new", "paper"], Pending);
        Assert.All(queue.Messages, m => Assert.Equal((ProcessingReason.Reprocess, PipelineSteps.Learnings, QueueLanes.Knowledge), (m.Reason, m.FromStep, m.Lane)));
    }

    [Fact]
    public async Task It_queues_nothing_when_no_older_item_gets_the_version()
    {
        await AddAsync("a", 1);
        var job = new LearningsBackfillJob(store, store, store, knowledge, queue, Me, options, budget) { Older = OlderItems.None };

        Assert.False(await job.HasWorkAsync(Ct));
        await job.RunAsync(Message, false, Ct);

        Assert.Empty(Pending);
    }

    [Fact]
    public async Task It_stops_at_the_newest_items_of_each_owner_also_when_those_have_a_result()
    {
        options.BackfillBatch = 20;
        options.BackfillPerDay = 50;
        foreach (var (id, minute, owner) in new[] { ("a1", 1, "1"), ("a2", 2, "1"), ("a3", 3, "1"), ("b1", 1, "2"), ("b2", 2, "2"), ("b3", 3, "2") })
        {
            await store.CreateIfAbsentAsync(Items.New(id, "summarised", $"2026-11-01T00:0{minute}:00.000Z") with { Summary = "s", Owner = new ItemOwner("github", owner) }, Ct);
            await ((IContentStore)store).SaveAsync(id, Artifacts.Text, "text", Ct);
        }

        await RanAsync("a3");
        var job = new LearningsBackfillJob(store, store, store, knowledge, queue, Me, options, budget) { Older = new OlderItems(2) };

        await job.RunAsync(Message, false, Ct);

        Assert.Equal(["a2", "b2", "b3"], Pending.Order());
    }

    [Fact]
    public void It_takes_the_older_items_of_the_prompt_files() => Assert.Equal(LearningPrompt.Extract.Older, NewJob().Older);

    [Theory]
    [InlineData("https://example.com/a")]
    [InlineData("https://arxiv.org/abs/2401.00001")]
    public async Task An_item_with_a_good_result_of_the_release_that_cut_at_90_is_queued_again(string url)
    {
        await AddAsync("a", 1, url: url);
        await RanAsync("a", version: "1");

        await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal(["a"], Pending);
    }

    [Fact]
    public async Task An_article_of_a_batch_is_queued_before_the_reel_that_mentions_it()
    {
        await AddAsync("article", 1);
        await AddAsync("reel", 2, url: "https://www.instagram.com/reel/abc/");
        await knowledge.AddLinkAsync(Me, new KnowledgeLink(KnowledgeModel.Mentions, "reel", "article", "model", "reel"), Ct);

        await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal(["article", "reel"], Pending);
    }

    [Fact]
    public async Task Old_items_are_queued_fifty_a_day_until_none_is_left()
    {
        options.BackfillBatch = 20;
        options.BackfillPerDay = 50;
        foreach (var n in Enumerable.Range(0, 120))
        {
            await AddAsync($"i{n}", n);
        }

        var starter = Starter();
        var days = new List<int>();
        foreach (var _ in Enumerable.Range(1, 4))
        {
            var before = Pending.Count();
            await starter.CheckAsync(Ct);
            if (queue.Messages.Any(m => m.Kind == JobKinds.LearningsBackfill))
            {
                await RunUntilDoneAsync();
            }

            days.Add(Pending.Count() - before);
            foreach (var id in Pending.ToList())
            {
                await RanAsync(id);
            }

            await DrainAsync();
            time.Now += TimeSpan.FromDays(1);
        }

        Assert.Equal([50, 50, 20, 0], days);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task The_daily_limit_is_shared_with_the_distil_backfill()
    {
        foreach (var n in Enumerable.Range(1, 6))
        {
            await AddAsync($"i{n}", n);
        }

        await new DistilBackfillJob(store, store, queue, options, budget, time).RunAsync(Message, false, Ct);
        await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal(3, Pending.Count());
        Assert.Equal(KindJobStatus.Done, (await NewJob().RunAsync(Message, false, Ct)).Status);
        Assert.Equal(3, Pending.Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("media")]
    public async Task It_waits_while_the_default_or_media_lane_has_a_job(string? lane)
    {
        await AddAsync("a", 1);
        await queue.EnqueueAsync(new ProcessingMessage("x", ProcessingReason.Captured, Lane: lane), Ct);

        var result = await NewJob().RunAsync(Message, false, Ct);

        Assert.Equal((KindJobStatus.Later, options.BackfillPause), (result.Status, result.Delay));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task A_usage_limit_stops_it_until_the_blocked_item_has_run()
    {
        foreach (var n in Enumerable.Range(1, 3))
        {
            await AddAsync($"i{n}", n);
        }

        var job = NewJob();
        await job.RunAsync(Message, false, Ct);
        await RanAsync("i3", StepStatus.BlockedQuota);

        var blocked = await job.RunAsync(Message, false, Ct);

        Assert.Equal((KindJobStatus.Later, options.BackfillPause), (blocked.Status, blocked.Delay));
        Assert.Equal(["i3", "i2"], Pending);

        await RanAsync("i3");
        await job.RunAsync(Message, false, Ct);

        Assert.Equal(["i3", "i2", "i1"], Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_usage_limit_still_stops_it_after_midnight_and_an_item_that_waits_is_not_queued_again(bool failedBefore)
    {
        foreach (var n in Enumerable.Range(1, 3))
        {
            await AddAsync($"i{n}", n);
        }

        if (failedBefore)
        {
            await RanAsync("i2", error: "no");
        }

        var job = NewJob();
        await job.RunAsync(Message, false, Ct);
        await RanAsync("i3", StepStatus.BlockedQuota);
        time.Now += TimeSpan.FromDays(1);

        var blocked = await job.RunAsync(Message, false, Ct);

        Assert.Equal((KindJobStatus.Later, options.BackfillPause), (blocked.Status, blocked.Delay));
        Assert.Equal(["i3", "i2"], Pending);

        await RanAsync("i3");
        await job.RunAsync(Message, false, Ct);
        await job.RunAsync(Message, false, Ct);

        Assert.Equal(["i3", "i2", "i1"], Pending);
    }

    [Fact]
    public async Task An_item_that_failed_is_queued_again_the_next_day()
    {
        await AddAsync("a", 1);
        var job = NewJob();
        await job.RunAsync(Message, false, Ct);
        await RanAsync("a", error: "no");
        time.Now += TimeSpan.FromDays(1);

        await job.RunAsync(Message, false, Ct);

        Assert.Equal(["a", "a"], Pending);
    }

    [Fact]
    public async Task The_starter_queues_its_job_only_after_the_distil_backfill_job_has_left_the_lane()
    {
        await AddAsync("a", 1);
        await queue.EnqueueAsync(new ProcessingMessage(JobKinds.DistilBackfill, ProcessingReason.Reprocess, Kind: JobKinds.DistilBackfill, Lane: QueueLanes.Knowledge), Ct);
        var distil = (await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct))!;
        await queue.ReleaseAsync(distil, TimeSpan.FromHours(12), Ct);
        var starter = Starter();

        await starter.CheckAsync(Ct);

        Assert.Equal(JobKinds.DistilBackfill, Assert.Single(queue.Messages).Kind);

        time.Now += TimeSpan.FromHours(12);
        await DrainAsync();
        await starter.CheckAsync(Ct);

        Assert.Equal(Message, Assert.Single(queue.Messages));
    }

    [Fact]
    public async Task A_restart_does_not_queue_a_second_job_while_the_first_waits()
    {
        await AddAsync("a", 1);

        await Starter().CheckAsync(Ct);
        await Starter().CheckAsync(Ct);

        Assert.Equal(Message, Assert.Single(queue.Messages));
    }

    [Fact]
    public async Task The_starter_queues_no_job_without_an_item_and_one_job_a_day()
    {
        var starter = Starter();
        await starter.CheckAsync(Ct);
        Assert.Empty(queue.Messages);

        await AddAsync("a", 1);
        await starter.CheckAsync(Ct);
        Assert.Empty(queue.Messages);

        time.Now += TimeSpan.FromDays(1);
        await starter.CheckAsync(Ct);
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task The_worker_starts_the_backfill_and_runs_it()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Store:Provider"] = "InMemory";
        builder.Configuration["Queue:Provider"] = "InMemory";
        builder.Configuration["Knowledge:Owner"] = "github:1";
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();

        var starter = Assert.Single(host.Services.GetServices<IHostedService>().OfType<LearningsBackfillStarter>());
        var items = host.Services.GetRequiredService<ICaptureStore>();
        await items.CreateIfAbsentAsync(Items.New("a", "summarised") with { Summary = "s" }, Ct);
        await host.Services.GetRequiredService<IContentStore>().SaveAsync("a", Artifacts.Text, "text", Ct);

        await starter.StartAsync(Ct);
        var processor = host.Services.GetRequiredService<JobProcessor>();
        var queued = (InMemoryProcessingQueue)host.Services.GetRequiredService<IProcessingQueue>();
        for (var i = 0; i < 100 && queued.Messages.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(await processor.ProcessNextAsync(Ct));
        await starter.StopAsync(Ct);

        Assert.Equal(["a"], queued.Messages.Where(m => m.Kind is null).Select(m => m.ItemId));
    }

    [Fact]
    public async Task A_waiting_vault_sync_job_does_not_stop_the_starter()
    {
        await AddAsync("a", 1);
        await queue.EnqueueAsync(JobKinds.VaultSyncMessage(new ItemOwner(Me.Provider, Me.UserId)), Ct);

        await new LearningsBackfillStarter(NewJob(), queue, new WorkerOptions(), options, time, NullLogger<LearningsBackfillStarter>.Instance, queue)
            .CheckAsync(Ct);

        Assert.Contains(Message, queue.Messages);
    }

    [Fact]
    public async Task A_check_that_fails_is_tried_again()
    {
        await AddAsync("a", 1);
        options.BackfillPause = TimeSpan.FromMilliseconds(10);
        var failing = new FailingOnce(queue);
        var starter = new LearningsBackfillStarter(NewJob(), failing, new WorkerOptions(), options, time, NullLogger<LearningsBackfillStarter>.Instance);

        await starter.StartAsync(Ct);
        for (var i = 0; i < 200 && queue.Messages.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        await starter.StopAsync(Ct);

        Assert.True(failing.Failed);
        Assert.Equal(Message, Assert.Single(queue.Messages));
    }

    [Fact]
    public async Task A_worker_that_does_not_serve_lane_knowledge_queues_no_job()
    {
        await AddAsync("a", 1);
        var starter = new LearningsBackfillStarter(NewJob(), queue, new WorkerOptions { Lanes = "default" }, options, time, NullLogger<LearningsBackfillStarter>.Instance);

        await starter.StartAsync(Ct);
        await starter.ExecuteTask!;

        Assert.Empty(queue.Messages);
    }

    private sealed class FailingOnce(IProcessingQueue inner) : IProcessingQueue
    {
        public bool Failed { get; private set; }

        public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken)
        {
            if (Failed)
            {
                return inner.IsEmptyAsync(lanes, cancellationToken);
            }

            Failed = true;
            throw new InvalidOperationException("The database is down.");
        }

        public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken) => inner.EnqueueAsync(message, cancellationToken);
        public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => inner.ClaimAsync(lease, lane, cancellationToken);
        public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) => inner.RenewAsync(job, lease, cancellationToken);
        public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => inner.CompleteAsync(job, cancellationToken);
        public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.AbandonAsync(job, delay, cancellationToken);
        public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => inner.ReleaseAsync(job, delay, cancellationToken);
        public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => inner.PoisonAsync(job, cancellationToken);
    }

    private LearningsBackfillStarter Starter() =>
        new(NewJob(), queue, new WorkerOptions(), options, time, NullLogger<LearningsBackfillStarter>.Instance);

    private async Task RunUntilDoneAsync()
    {
        var job = (await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct))!;
        Assert.Equal(JobKinds.LearningsBackfill, job.Message.Kind);
        while ((await NewJob().RunAsync(job.Message, false, Ct)).Status == KindJobStatus.Later)
        {
        }

        await queue.CompleteAsync(job, Ct);
    }

    private async Task DrainAsync()
    {
        while (await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct) is { } job)
        {
            await queue.CompleteAsync(job, Ct);
        }
    }
}
