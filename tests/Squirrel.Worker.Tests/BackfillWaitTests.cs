using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>A usage limit or a login failure of a backfill run: the links keep their status and the backfill waits.</summary>
public class BackfillWaitTests
{
    private const string Limit = "You've hit your limit \u00b7 resets Jan 1, 2027, 3am (Europe/Amsterdam)";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = new(2027, 1, 1, 2, 0, 0, TimeSpan.Zero);
    private static readonly ProcessingMessage Message = new(JobKinds.LearningsBackfill, ProcessingReason.Sweep, Kind: JobKinds.LearningsBackfill, Lane: QueueLanes.Knowledge);

    private readonly ManualTime time = new(Start);
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue;
    private readonly KnowledgeOptions options = new() { BackfillBatch = 20, BackfillPerDay = 50 };
    private readonly BackfillBudget budget;
    private readonly BackfillJob job;
    private readonly JobProcessor processor;
    private readonly BackfillStarter starter;
    private readonly List<string> read = [];
    private Func<StepOutcome?> failure = () => null;

    public BackfillWaitTests()
    {
        queue = new InMemoryProcessingQueue(time);
        budget = new BackfillBudget(options, time);
        var knowledge = new InMemoryKnowledgeStore(store);
        IHandler[] handlers =
        [
            new FakeHandler(PipelineSteps.Fetch, "Fetch", c =>
            {
                c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", "x");
                return StepOutcome.Done([]);
            }),
            new FakeHandler(PipelineSteps.Extract, "Extract", c =>
            {
                c.Text = "text";
                return StepOutcome.Done([]);
            }),
            new FakeHandler(PipelineSteps.Summarise, "Summarise", c =>
            {
                c.Summary = "summary";
                return StepOutcome.Done([]);
            }),
            new FakeHandler(PipelineSteps.Distil, "Distil", c =>
            {
                read.Add(c.Item.Id);
                return failure() ?? StepOutcome.Done([]);
            }, version: KnowledgeDistil.CurrentVersion, inputs: [Artifacts.Text]),
        ];
        var runner = Backfills.Runner(new HandlerRegistry(handlers), store, time);
        job = Backfills.Job(handlers, store, knowledge, queue, options, budget, time, new KnowledgeOwner("github", "1"));
        var workerOptions = new WorkerOptions();
        processor = new JobProcessor(queue, store, store, runner, workerOptions, time, NullLogger<JobProcessor>.Instance,
            [new BackfillKindJob(JobKinds.LearningsBackfill, job)], backfill: budget);
        starter = new BackfillStarter(job, queue, workerOptions, options, time, NullLogger<BackfillStarter>.Instance, budget: budget);
    }

    private async Task AddAsync(int count)
    {
        foreach (var n in Enumerable.Range(1, count))
        {
            var id = $"i{n:00}";
            await store.CreateIfAbsentAsync(Items.New(id, "summarised", $"2026-11-01T00:{n:00}:00.000Z") with { Summary = "s" }, Ct);
            await ((IContentStore)store).SaveAsync(id, Artifacts.Text, "text", Ct);
            await ((IContentStore)store).SaveAsync(id, Artifacts.Title, "", Ct);
        }
    }

    private async Task DrainAsync()
    {
        while (await processor.ProcessNextAsync(Ct))
        {
        }
    }

    private async Task<List<string>> StatusesAsync()
    {
        var statuses = new List<string>();
        foreach (var n in Enumerable.Range(1, 20))
        {
            statuses.Add((await store.GetAsync($"i{n:00}", Ct))!.Status);
        }

        return statuses;
    }

    private static StepOutcome Stop(string status, string error) => StepOutcome.Stop(status, error);

    private void FailFromTheThirdRead(string status, string error) => failure = () => read.Count >= 3 ? Stop(status, error) : null;

    [Fact]
    public async Task A_limit_at_the_third_link_of_a_batch_changes_no_status_and_the_links_run_after_the_named_time()
    {
        await AddAsync(20);
        await job.RunAsync(Ct);
        Assert.Equal(20, queue.Messages.Count);
        FailFromTheThirdRead(StepStatus.BlockedQuota, Limit);

        await DrainAsync();

        Assert.All(await StatusesAsync(), s => Assert.Equal(CaptureStatus.Summarised, s));
        Assert.Equal(3, read.Count);
        Assert.Empty(queue.Messages);
        Assert.Equal(StepStatus.BlockedQuota, (await ((IStepStore)store).ListAsync(read[2], Ct)).Last().Status);
        Assert.Null((await store.GetAsync(read[2], Ct))!.Progress);
        Assert.Equal(new BackfillWait(BackfillWait.Limit, Reset), budget.Wait);

        time.Now = Reset - TimeSpan.FromSeconds(1);
        await job.RunAsync(Ct);
        await starter.CheckAsync(Ct);
        Assert.Empty(queue.Messages);

        failure = () => null;
        time.Now = Reset;
        await starter.CheckAsync(Ct);
        await DrainAsync();

        Assert.Null(budget.Wait);
        Assert.Equal(21, read.Count);
        Assert.Equal(20, read.Distinct().Count());
        Assert.All(await StatusesAsync(), s => Assert.Equal(CaptureStatus.Summarised, s));
    }

    [Fact]
    public async Task The_starter_queues_again_on_the_same_day_after_a_wait()
    {
        await AddAsync(1);
        await starter.CheckAsync(Ct);
        failure = () => Stop(StepStatus.BlockedQuota, "limit reached, resets 2pm (UTC)");
        await DrainAsync();
        time.Now += options.BackfillPause;
        await DrainAsync();
        Assert.Empty(queue.Messages);
        time.Now = Start.AddHours(2);

        await starter.CheckAsync(Ct);

        Assert.Equal([Message], queue.Messages);
    }

    [Fact]
    public async Task A_login_failure_waits_until_another_call_succeeds()
    {
        await AddAsync(20);
        await job.RunAsync(Ct);
        FailFromTheThirdRead(StepStatus.BlockedAuth, "not logged in");

        await DrainAsync();

        Assert.All(await StatusesAsync(), s => Assert.Equal(CaptureStatus.Summarised, s));
        Assert.Empty(queue.Messages);
        time.Now += TimeSpan.FromHours(23);
        await job.RunAsync(Ct);
        Assert.Empty(queue.Messages);
        Assert.Equal(new BackfillWait(BackfillWait.Login), budget.Wait);

        budget.CallSucceeded();
        await job.RunAsync(Ct);

        Assert.Equal(18, queue.Messages.Count);
    }

    [Fact]
    public async Task A_day_after_a_login_failure_the_backfill_tries_again()
    {
        await AddAsync(1);
        await starter.CheckAsync(Ct);
        failure = () => Stop(StepStatus.BlockedAuth, "not logged in");
        await DrainAsync();
        time.Now += options.BackfillPause;
        await DrainAsync();
        Assert.Empty(queue.Messages);
        time.Now += TimeSpan.FromDays(1);

        await starter.CheckAsync(Ct);

        Assert.Null(budget.Wait);
        Assert.Equal([Message], queue.Messages);
    }

    [Fact]
    public async Task A_waiting_backfill_takes_a_link_out_of_processing()
    {
        await AddAsync(1);
        await job.RunAsync(Ct);
        await store.UpdatePipelineAsync("i01", i => i with { Status = CaptureStatus.Processing, Progress = new RunProgress(PipelineSteps.Distil, 1, 1) }, Ct);
        budget.Blocked(CaptureStatus.BlockedQuota, Limit);

        await DrainAsync();

        var item = (await store.GetAsync("i01", Ct))!;
        Assert.Equal(CaptureStatus.Summarised, item.Status);
        Assert.Null(item.Progress);
        Assert.Empty(read);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_successful_call_does_not_end_the_wait_for_a_limit()
    {
        budget.Blocked(CaptureStatus.BlockedQuota, Limit);

        budget.CallSucceeded();

        Assert.True(budget.Waits());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_limit_without_a_time_waits_until_the_next_utc_day()
    {
        budget.Blocked(CaptureStatus.BlockedQuota, "usage limit reached");

        Assert.Equal(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero), budget.Wait!.Until);
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData(StepStatus.BlockedQuota)]
    [InlineData(StepStatus.BlockedAuth)]
    public async Task A_new_link_that_meets_the_limit_is_blocked_as_before_and_goes_on_by_itself(string status)
    {
        await AddAsync(1);
        await job.RunAsync(Ct);
        failure = () => Stop(status, Limit);
        await processor.ProcessNextAsync(Ct);
        await store.CreateIfAbsentAsync(Items.New("new", "captured", "2026-12-29T12:00:00.000Z"), Ct);
        await queue.EnqueueAsync(new ProcessingMessage("new", ProcessingReason.Captured), Ct);

        await processor.ProcessNextAsync(Ct);
        await processor.ProcessNextAsync(Ct);

        Assert.Equal(status, (await store.GetAsync("new", Ct))!.Status);
        if (status == StepStatus.BlockedQuota)
        {
            failure = () => null;
            time.Now += TimeSpan.FromHours(1);
            await DrainAsync();

            Assert.Equal(CaptureStatus.Summarised, (await store.GetAsync("new", Ct))!.Status);
        }
    }

    [Fact]
    public async Task A_link_that_a_broken_run_left_in_processing_gets_summarised()
    {
        await AddAsync(1);
        await job.RunAsync(Ct);
        await store.UpdatePipelineAsync("i01", i => i with { Status = CaptureStatus.Processing }, Ct);
        failure = () => Stop(StepStatus.BlockedQuota, Limit);

        await processor.ProcessNextAsync(Ct);

        Assert.Equal(CaptureStatus.Summarised, (await store.GetAsync("i01", Ct))!.Status);
    }

    [Theory]
    [InlineData("""{"is_error":false,"structured_output":{}}""", false)]
    [InlineData("""{"is_error":true,"result":"not logged in"}""", true)]
    public async Task A_claude_call_that_succeeds_ends_the_wait_for_a_login(string output, bool waits)
    {
        budget.Blocked(CaptureStatus.BlockedAuth, null);
        var cli = new BackfillClaudeCli(new FixedCli(output), budget);

        await cli.RunAsync([], "", TimeSpan.FromSeconds(1), Ct);

        Assert.Equal(waits, budget.Waits());
    }

    [Fact]
    public async Task The_worker_connects_the_wait_to_the_processor_the_calls_and_the_heartbeat()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Store:Provider"] = "InMemory";
        builder.Configuration["Queue:Provider"] = "InMemory";
        builder.Configuration["Knowledge:Owner"] = "github:1";
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        var services = host.Services;
        var wired = services.GetRequiredService<BackfillBudget>();
        wired.Blocked(CaptureStatus.BlockedAuth, null);
        var items = services.GetRequiredService<ICaptureStore>();
        await items.CreateIfAbsentAsync(Items.New("a", "summarised") with { Summary = "s" }, Ct);
        var queued = (InMemoryProcessingQueue)services.GetRequiredService<IProcessingQueue>();
        await queued.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Backfill, PipelineSteps.Distil, Lane: QueueLanes.Knowledge), Ct);

        Assert.True(await services.GetRequiredService<JobProcessor>().ProcessNextAsync(Ct));
        await Assert.Single(services.GetServices<IHostedService>().OfType<BackfillStarter>()).CheckAsync(Ct);

        Assert.Empty(queued.Messages);
        Assert.Empty(await services.GetRequiredService<IStepStore>().ListAsync("a", Ct));
        Assert.IsType<BackfillClaudeCli>(services.GetRequiredService<IClaudeCli>());
        var writer = Assert.Single(services.GetServices<IHostedService>().OfType<HeartbeatWriter>());
        var beats = services.GetRequiredService<IHeartbeatStore>();
        await writer.StartAsync(Ct);
        for (var i = 0; i < 500 && await beats.LastBeatAsync(WorkerHeartbeat.Pipeline, Ct) is null; i++)
        {
            await Task.Delay(20);
        }

        await writer.StopAsync(Ct);
        Assert.Equal(new BackfillWait(BackfillWait.Login), (await beats.LastBeatAsync(WorkerHeartbeat.Pipeline, Ct))!.BackfillWait);
    }

    private sealed class FixedCli(string output) : IClaudeCli
    {
        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string standardInput, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ClaudeCliResult(0, output, ""));
    }
}
