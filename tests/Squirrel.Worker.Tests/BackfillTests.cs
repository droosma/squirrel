using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The backfill of all steps: which items, from which step, the order, the daily limit, the other lanes, a failure and the start of the job.</summary>
public class BackfillTests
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

    public BackfillTests()
    {
        queue = new InMemoryProcessingQueue(time);
        knowledge = new InMemoryKnowledgeStore(store);
        budget = new BackfillBudget(options, time);
    }

    private readonly BackfillProgress progress = new();

    private BackfillJob NewJob(IReadOnlyDictionary<string, OlderItems>? older = null, IReadOnlyList<IHandler>? handlers = null,
        IReadOnlyDictionary<string, PromptFile>? prompts = null) =>
        Backfills.Job(handlers ?? [Backfills.Learnings], store, knowledge, queue, options, budget, time, Me, older, progress, prompts);

    private static Dictionary<string, OlderItems> Only(OlderItems older) => new() { [PipelineSteps.Learnings] = older };

    private async Task AddAsync(string id, int minute, bool text = true, string url = "https://example.com/a", string? summary = "s")
    {
        var stamp = $"2026-11-01T{minute / 60:00}:{minute % 60:00}:00.000Z";
        await store.CreateIfAbsentAsync(Items.New(id, "summarised", stamp, url) with { Summary = summary }, Ct);
        if (text)
        {
            await ((IContentStore)store).SaveAsync(id, Artifacts.Text, "text", Ct);
            await ((IContentStore)store).SaveAsync(id, Artifacts.Title, "", Ct);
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

        await NewJob().RunAsync(Ct);

        Assert.Equal(["theirs", "older-version", "twice", "new", "paper"], Pending);
        Assert.All(queue.Messages, m => Assert.Equal((ProcessingReason.Reprocess, PipelineSteps.Learnings, QueueLanes.Knowledge), (m.Reason, m.FromStep, m.Lane)));
    }

    [Fact]
    public async Task It_queues_nothing_when_no_older_item_gets_the_version()
    {
        await AddAsync("a", 1);
        var job = NewJob(Only(OlderItems.None));

        Assert.False(await job.HasWorkAsync(Ct));
        await job.RunAsync(Ct);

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
        var job = NewJob(Only(new OlderItems(2)));

        await job.RunAsync(Ct);

        Assert.Equal(["a2", "b2", "b3"], Pending.Order());
    }

    [Fact]
    public void It_takes_the_older_items_of_the_prompt_files()
    {
        var older = NewJob().Older;

        Assert.Equal(LearningPrompt.Extract.Older, older[PipelineSteps.Learnings]);
        Assert.Equal(PromptFile.Load("distil.extract").Older, older[PipelineSteps.Distil]);
        Assert.Equal(OlderItems.None, older[PipelineSteps.Summarise]);
        Assert.Equal(OlderItems.None, older[PipelineSteps.Articles]);
    }

    [Theory]
    [InlineData("https://example.com/a")]
    [InlineData("https://arxiv.org/abs/2401.00001")]
    public async Task An_item_with_a_good_result_of_the_release_that_cut_at_90_is_queued_again(string url)
    {
        await AddAsync("a", 1, url: url);
        await RanAsync("a", version: "1");

        await NewJob().RunAsync(Ct);

        Assert.Equal(["a"], Pending);
    }

    [Fact]
    public async Task An_article_of_a_batch_is_queued_before_the_reel_that_mentions_it()
    {
        await AddAsync("article", 1);
        await AddAsync("reel", 2, url: "https://www.instagram.com/reel/abc/");
        await knowledge.AddLinkAsync(Me, new KnowledgeLink(KnowledgeModel.Mentions, "reel", "article", "model", "reel"), Ct);

        await NewJob().RunAsync(Ct);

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

    [Theory]
    [InlineData(null)]
    [InlineData("media")]
    public async Task It_waits_while_the_default_or_media_lane_has_a_job(string? lane)
    {
        await AddAsync("a", 1);
        await queue.EnqueueAsync(new ProcessingMessage("x", ProcessingReason.Captured, Lane: lane), Ct);

        var result = await NewJob().RunAsync(Ct);

        Assert.Equal((KindJobStatus.Later, options.BackfillPause), (result.Status, result.Delay));
        Assert.Single(queue.Messages);
    }

    [Theory]
    [InlineData(StepStatus.BlockedQuota, false)]
    [InlineData(StepStatus.BlockedAuth, false)]
    [InlineData(StepStatus.BlockedQuota, true)]
    [InlineData(StepStatus.BlockedAuth, true)]
    public async Task A_login_or_limit_failure_stops_it_for_the_day(string status, bool ofALaterStep)
    {
        foreach (var n in Enumerable.Range(1, 3))
        {
            await AddAsync($"i{n}", n);
        }

        var job = NewJob();
        await job.RunAsync(Ct);
        if (ofALaterStep)
        {
            await store.UpdatePipelineAsync("i3", i => i with { Status = status }, Ct);
        }
        else
        {
            await RanAsync("i3", status);
        }

        Assert.Equal(KindJobStatus.Done, (await job.RunAsync(Ct)).Status);
        await RanAsync("i3");
        await store.UpdatePipelineAsync("i3", i => i with { Status = CaptureStatus.Summarised }, Ct);
        Assert.Equal(KindJobStatus.Done, (await job.RunAsync(Ct)).Status);
        Assert.Equal(["i3", "i2"], Pending);

        time.Now += TimeSpan.FromDays(1);
        await job.RunAsync(Ct);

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
        await job.RunAsync(Ct);
        await RanAsync("i3", StepStatus.BlockedQuota);
        time.Now += TimeSpan.FromDays(1);

        var blocked = await job.RunAsync(Ct);

        Assert.Equal((KindJobStatus.Later, options.BackfillPause), (blocked.Status, blocked.Delay));
        Assert.Equal(["i3", "i2"], Pending);

        await RanAsync("i3");
        await job.RunAsync(Ct);
        await job.RunAsync(Ct);

        Assert.Equal(["i3", "i2", "i1"], Pending);
    }

    [Fact]
    public async Task An_item_that_failed_is_queued_again_the_next_day()
    {
        await AddAsync("a", 1);
        var job = NewJob();
        await job.RunAsync(Ct);
        await RanAsync("a", error: "no");
        time.Now += TimeSpan.FromDays(1);

        await job.RunAsync(Ct);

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

        var starter = Assert.Single(host.Services.GetServices<IHostedService>().OfType<BackfillStarter>());
        var items = host.Services.GetRequiredService<ICaptureStore>();
        await items.CreateIfAbsentAsync(Items.New("a", "summarised") with { Summary = "s" }, Ct);
        await host.Services.GetRequiredService<IContentStore>().SaveAsync("a", Artifacts.Text, "text", Ct);
        await host.Services.GetRequiredService<IContentStore>().SaveAsync("a", Artifacts.Title, "", Ct);

        await starter.StartAsync(Ct);
        var processor = host.Services.GetRequiredService<JobProcessor>();
        var queued = (InMemoryProcessingQueue)host.Services.GetRequiredService<IProcessingQueue>();
        for (var i = 0; i < 100 && queued.Messages.Count == 0; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(await processor.ProcessNextAsync(Ct));
        await starter.StopAsync(Ct);

        var run = Assert.Single(queued.Messages, m => m.Kind is null);
        Assert.Equal(("a", PipelineSteps.Distil), (run.ItemId, run.FromStep));
        await host.Services.GetRequiredService<IHeartbeatStore>().BeatAsync(WorkerHeartbeat.Pipeline, new Heartbeat(time.Now), Ct);
        var writer = Assert.Single(host.Services.GetServices<IHostedService>().OfType<HeartbeatWriter>());
        await writer.StartAsync(Ct);
        var beats = host.Services.GetRequiredService<IHeartbeatStore>();
        for (var i = 0; i < 100 && (await beats.LastBeatAsync(WorkerHeartbeat.Pipeline, Ct))!.BackfillLeft is null; i++)
        {
            await Task.Delay(20);
        }

        await writer.StopAsync(Ct);

        Assert.Equal(1, (await beats.LastBeatAsync(WorkerHeartbeat.Pipeline, Ct))!.BackfillLeft);
    }

    [Fact]
    public async Task A_waiting_vault_sync_job_does_not_stop_the_starter()
    {
        await AddAsync("a", 1);
        await queue.EnqueueAsync(JobKinds.VaultSyncMessage(new ItemOwner(Me.Provider, Me.UserId)), Ct);

        await new BackfillStarter(NewJob(), queue, new WorkerOptions(), options, time, NullLogger<BackfillStarter>.Instance, queue)
            .CheckAsync(Ct);

        Assert.Contains(Message, queue.Messages);
    }

    [Fact]
    public async Task A_check_that_fails_is_tried_again()
    {
        await AddAsync("a", 1);
        options.BackfillPause = TimeSpan.FromMilliseconds(10);
        var failing = new FailingOnce(queue);
        var starter = new BackfillStarter(NewJob(), failing, new WorkerOptions(), options, time, NullLogger<BackfillStarter>.Instance);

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
        var starter = new BackfillStarter(NewJob(), queue, new WorkerOptions { Lanes = "default" }, options, time, NullLogger<BackfillStarter>.Instance);

        await starter.StartAsync(Ct);
        await starter.ExecuteTask!;

        Assert.Empty(queue.Messages);
    }

    private BackfillJob DistilJob(OlderItems? older = null) =>
        Backfills.Job([Backfills.Distil], store, knowledge, queue, options, new BackfillBudget(options, time), time, Me,
            older is { } value ? new Dictionary<string, OlderItems> { [PipelineSteps.Distil] = value } : null);

    private async Task AddDistilAsync(string id, int day, string? distilVersion = null, string status = "summarised", string? summary = "s")
    {
        var stamp = $"2026-11-{day:00}T10:00:00.000Z";
        await store.CreateIfAbsentAsync(Items.New(id, status, stamp) with { Summary = summary }, Ct);
        await ((IContentStore)store).SaveAsync(id, Artifacts.Text, "text", Ct);
        if (distilVersion is not null)
        {
            await ((IStepStore)store).AddAsync(id, new CaptureStep("distil", "KnowledgeDistil", distilVersion, "done", null, null, null, null), Ct);
        }
    }

    [Fact]
    public async Task DistilBackfill_queues_newest_first_in_batches_of_the_batch_size_and_skips_items_with_a_current_distil_result()
    {
        await AddDistilAsync("d1", 1);
        await AddDistilAsync("d2", 2);
        await AddDistilAsync("d3", 3, KnowledgeDistil.CurrentVersion);
        await AddDistilAsync("d4", 4);
        await AddDistilAsync("old", 5, "0"); // an older handler version: queued again
        await AddDistilAsync("nosummary", 6, summary: null);
        await AddDistilAsync("failed", 7, status: "failed");
        var job = DistilJob();

        var first = await job.RunAsync(Ct);

        Assert.Equal(KindJobStatus.Later, first.Status);
        Assert.Equal(["old", "d4"], Pending);
        var queued = queue.Messages.Where(m => m.Kind is null).ToList();
        Assert.All(queued, m => Assert.Equal((ProcessingReason.Reprocess, PipelineSteps.Distil, QueueLanes.Knowledge), (m.Reason, m.FromStep, m.Lane)));

        // The queued items are not queued again by the next batch (the cap of 3 leaves room for one).
        var second = await job.RunAsync(Ct);
        Assert.Equal(KindJobStatus.Later, second.Status);
        Assert.Equal(["old", "d4", "d2"], Pending);
    }

    [Fact]
    public async Task DistilBackfill_queues_the_items_of_every_owner()
    {
        await store.CreateIfAbsentAsync(Items.New("theirs", "summarised") with { Summary = "s", Owner = new ItemOwner("github", "2") }, Ct);
        await ((IContentStore)store).SaveAsync("theirs", Artifacts.Text, "text", Ct);

        await DistilJob().RunAsync(Ct);

        Assert.Equal(["theirs"], Pending);
    }

    [Fact]
    public async Task DistilBackfill_stops_at_the_daily_cap_and_continues_the_next_day()
    {
        foreach (var n in Enumerable.Range(1, 6))
        {
            await AddDistilAsync($"i{n}", n);
        }

        var job = DistilJob();
        await job.RunAsync(Ct);
        await job.RunAsync(Ct);
        var capped = await job.RunAsync(Ct);

        Assert.Equal(3, Pending.Count());
        Assert.Equal(KindJobStatus.Done, capped.Status);

        time.Now += TimeSpan.FromHours(12);
        await job.RunAsync(Ct);

        Assert.Equal(5, Pending.Count());
    }

    [Fact]
    public async Task DistilBackfill_resumes_after_a_crash_by_selecting_items_without_a_distil_result()
    {
        foreach (var n in Enumerable.Range(1, 4))
        {
            await AddDistilAsync($"i{n}", n);
        }

        await DistilJob().RunAsync(Ct); // queues i4, i3; then the worker crashes and its memory is gone
        foreach (var id in new[] { "i4", "i3" })
        {
            await ((IStepStore)store).AddAsync(id, new CaptureStep("distil", "KnowledgeDistil", KnowledgeDistil.CurrentVersion, "done", null, null, null, null), Ct);
        }

        await DistilJob().RunAsync(Ct);

        Assert.Equal(["i4", "i3", "i2", "i1"], Pending);
    }

    [Fact]
    public async Task DistilBackfill_queues_nothing_when_no_older_item_gets_the_version()
    {
        await AddDistilAsync("a", 1);
        var job = DistilJob(OlderItems.None);

        Assert.Equal(KindJobStatus.Done, (await job.RunAsync(Ct)).Status);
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
            await ((IContentStore)store).SaveAsync($"a{n}", Artifacts.Text, "text", Ct);
            await ((IContentStore)store).SaveAsync($"b{n}", Artifacts.Text, "text", Ct);
        }

        var job = DistilJob(new OlderItems(200));
        await job.RunAsync(Ct);
        await job.RunAsync(Ct);

        Assert.Equal(400, Pending.Count());
        Assert.DoesNotContain("a4", Pending);
        Assert.DoesNotContain("b4", Pending);
        Assert.Contains("a5", Pending);
        Assert.Contains("b5", Pending);
    }

    [Fact]
    public async Task DistilBackfill_completes_when_no_item_is_left()
    {
        await AddDistilAsync("a", 1, KnowledgeDistil.CurrentVersion);

        Assert.Equal(KindJobStatus.Done, (await DistilJob().RunAsync(Ct)).Status);
        Assert.Empty(Pending);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("media")]
    public async Task DistilBackfill_waits_while_the_default_or_media_lane_has_a_job(string? lane)
    {
        await AddDistilAsync("a", 1);
        await queue.EnqueueAsync(new ProcessingMessage("x", ProcessingReason.Captured, Lane: lane), Ct);

        var result = await DistilJob().RunAsync(Ct);

        Assert.Equal((KindJobStatus.Later, options.BackfillPause), (result.Status, result.Delay));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task DistilBackfill_a_job_with_the_kind_is_run_by_the_worker_and_stays_queued_while_items_are_left()
    {
        await AddDistilAsync("a", 1);
        var runner = Backfills.Runner(new HandlerRegistry([]), store, time);
        var processor = new JobProcessor(queue, store, store, runner, new WorkerOptions(), time, NullLogger<JobProcessor>.Instance, [new BackfillKindJob(JobKinds.DistilBackfill, DistilJob())]);
        await queue.EnqueueAsync(new ProcessingMessage(JobKinds.DistilBackfill, ProcessingReason.Reprocess, Kind: JobKinds.DistilBackfill, Lane: QueueLanes.Knowledge), Ct);

        Assert.True(await processor.ProcessNextAsync(Ct));

        Assert.Equal([JobKinds.DistilBackfill, null], queue.Messages.Select(m => m.Kind).OrderByDescending(k => k));
        Assert.Equal(["a"], Pending);
    }
    [Fact]
    public async Task Two_versions_of_one_step_reach_60_older_items_in_50_and_then_10_and_then_nothing()
    {
        options.BackfillBatch = 20;
        options.BackfillPerDay = 50;
        foreach (var n in Enumerable.Range(0, 60))
        {
            await AddAsync($"i{n}", n);
            await RanAsync($"i{n}", version: "1");
        }

        var job = NewJob();
        var days = new List<(int Queued, int? Left)>();
        foreach (var _ in Enumerable.Range(1, 3))
        {
            var before = Pending.Count();
            await job.HasWorkAsync(Ct);
            var left = progress.Left;
            while ((await job.RunAsync(Ct)).Status == KindJobStatus.Later)
            {
                foreach (var id in Pending.ToList())
                {
                    if ((await ((IStepStore)store).ListAsync(id, Ct)).Count == 1)
                    {
                        await RanAsync(id);
                    }
                }
            }

            days.Add((Pending.Count() - before, left));
            time.Now += TimeSpan.FromDays(1);
        }

        Assert.Equal([(50, 60), (10, 10), (0, 0)], days);
        Assert.Equal(60, Pending.Distinct().Count());
    }

    [Fact]
    public async Task A_new_link_in_the_middle_goes_first()
    {
        foreach (var n in Enumerable.Range(1, 3))
        {
            await AddAsync($"i{n}", n);
        }

        var job = NewJob();
        await job.RunAsync(Ct);
        await queue.EnqueueAsync(new ProcessingMessage("new-link", ProcessingReason.Captured), Ct);

        Assert.Equal(KindJobStatus.Later, (await job.RunAsync(Ct)).Status);
        Assert.Equal(["i3", "i2", "new-link"], Pending);

        var first = (await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, Ct))!;
        Assert.Equal("new-link", first.Message.ItemId);
        await queue.CompleteAsync(first, Ct);
        await job.RunAsync(Ct);

        Assert.Equal(["i3", "i2", "i1"], Pending);
    }

    [Fact]
    public async Task An_item_with_two_old_steps_gets_one_run_a_day_from_the_first()
    {
        await AddAsync("a", 1);
        var job = NewJob(handlers: [Backfills.Distil, Backfills.Learnings]);

        await job.RunAsync(Ct);
        await job.RunAsync(Ct);

        var queued = Assert.Single(queue.Messages);
        Assert.Equal(("a", PipelineSteps.Distil), (queued.ItemId, queued.FromStep));
        Assert.Equal(1, progress.Left);
    }

    [Fact]
    public async Task A_step_with_older_none_queues_nothing()
    {
        await AddAsync("a", 1);
        await RanAsync("a");
        await ((IStepStore)store).AddAsync("a", new CaptureStep(PipelineSteps.Summarise, "ClaudeCodeHeadless", "1", "done", null, null, null, null), Ct);
        var job = NewJob(handlers: [Backfills.Handler(PipelineSteps.Summarise, "9"), Backfills.Handler(PipelineSteps.Articles, "9"), Backfills.Learnings]);

        Assert.False(await job.HasWorkAsync(Ct));
        await job.RunAsync(Ct);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_newer_result_of_a_later_release_is_not_queued_again()
    {
        await AddAsync("a", 1);
        await RanAsync("a", version: "99");

        await NewJob().RunAsync(Ct);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task An_item_whose_run_would_make_a_new_summary_is_not_queued()
    {
        await AddAsync("a", 1, text: false);

        await NewJob(handlers: [Backfills.Distil]).RunAsync(Ct);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_new_kind_of_extract_reaches_the_newest_older_items()
    {
        options.BackfillBatch = options.BackfillPerDay = 500;
        var contents = PromptFileTests.Contents();
        contents[Warnings.Step] = Warnings.Prompt().Replace("older: none", "older: newest 2", StringComparison.Ordinal);
        var prompts = PromptFile.Read(contents);
        var extracts = new ItemExtracts(null!, null!, Warnings.Kinds(), prompts, new ClaudeOptions(), NullLogger<ItemExtracts>.Instance);
        foreach (var n in Enumerable.Range(1, 3))
        {
            await AddAsync($"i{n}", n);
        }

        await NewJob(handlers: [extracts], prompts: prompts).RunAsync(Ct);

        Assert.Equal(["i3", "i2"], Pending);
        Assert.All(queue.Messages, m => Assert.Equal(PipelineSteps.Extracts, m.FromStep));
    }

    [Fact]
    public void A_second_kind_of_extract_raises_the_version_of_the_step()
    {
        var contents = PromptFileTests.Contents();
        contents[Warnings.Step] = Warnings.Prompt();
        contents["extracts.tools"] = Warnings.Prompt().Replace("kind: warnings", "kind: tools", StringComparison.Ordinal);
        var kinds = new ExtractKinds([.. Warnings.Kinds().All, new ExtractKind("tools", "Tools", "tools", 2, false)]);
        string Version(ExtractKinds list) =>
            new ItemExtracts(null!, null!, list, PromptFile.Read(contents), new ClaudeOptions(), NullLogger<ItemExtracts>.Instance).Version;

        Assert.Equal(("1", "2"), (Version(Warnings.Kinds()), Version(kinds)));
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

    private BackfillStarter Starter() =>
        new(NewJob(), queue, new WorkerOptions(), options, time, NullLogger<BackfillStarter>.Instance);

    private async Task RunUntilDoneAsync()
    {
        var job = (await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct))!;
        Assert.Equal(JobKinds.LearningsBackfill, job.Message.Kind);
        while ((await NewJob().RunAsync(Ct)).Status == KindJobStatus.Later)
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
