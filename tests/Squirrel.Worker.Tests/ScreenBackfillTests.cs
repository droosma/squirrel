using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

public class ScreenBackfillTests
{
    private const string Url = "https://www.instagram.com/p/Abcde12345/";

    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly ManualTime time = new(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue;
    private readonly BackfillBudget budget;
    private readonly BackfillJob job;
    private readonly JobProcessor processor;
    private readonly List<string> ran = [];
    private Func<string, StepOutcome?> failure = _ => null;
    private bool readable = true;

    public ScreenBackfillTests()
    {
        queue = new InMemoryProcessingQueue(time);
        var options = new KnowledgeOptions { BackfillBatch = 20, BackfillPerDay = 50 };
        budget = new BackfillBudget(options, time);
        IHandler Fake(string step, Func<PipelineContext, StepOutcome> run, string version = "1", IReadOnlyList<string>? inputs = null, IReadOnlyList<string>? outputs = null) =>
            new FakeHandler(step, step, c =>
            {
                ran.Add(step);
                return failure(step) ?? run(c);
            }, version, inputs: inputs, outputs: outputs);
        IHandler[] handlers =
        [
            Fake(PipelineSteps.Fetch, _ => StepOutcome.Done([])),
            Fake(PipelineSteps.Extract, c =>
            {
                if (!readable)
                {
                    return StepOutcome.Stop(StepStatus.NeedsExtractor, "Thin caption", new JsonObject { ["screen"] = false });
                }

                c.Text = "text";
                c.Title = "";
                return StepOutcome.Done([]);
            }, inputs: [Artifacts.Html, Artifacts.Page], outputs: [Artifacts.Text, Artifacts.Title]),
            Fake(PipelineSteps.Summarise, c =>
            {
                c.Summary = "summary";
                return StepOutcome.Done([]);
            }, inputs: [Artifacts.Text]),
            Fake(PipelineSteps.Distil, _ => StepOutcome.Done([]), KnowledgeDistil.CurrentVersion, [Artifacts.Text]),
        ];
        var runner = Backfills.Runner(new HandlerRegistry(handlers), store, time);
        job = new BackfillJob(store, store, new InMemoryKnowledgeStore(store), queue, new HandlerRegistry(handlers), runner, PromptFile.LoadAll(),
            new KnowledgeOwner("github", "1"), options, budget, new BackfillProgress())
        { ReadsScreen = true };
        processor = new JobProcessor(queue, store, store, runner, new WorkerOptions(), time, NullLogger<JobProcessor>.Instance, backfill: budget);
    }

    private static async Task AddAsync(ICaptureStore captures, IContentStore content, IStepStore steps, string id, string url = Url, bool page = true, bool? screen = null)
    {
        await captures.CreateIfAbsentAsync(Items.New(id, CaptureStatus.NeedsExtractor, url: url), Ct);
        if (!page)
        {
            return;
        }

        await content.SaveAsync(id, Artifacts.Html, "<html></html>", Ct);
        await content.SaveAsync(id, Artifacts.Page, """{"finalUrl":"https://www.instagram.com/p/Abcde12345/","contentType":"text/html"}""", Ct);
        var result = new JsonObject { ["textLength"] = 0 };
        if (screen is { } read)
        {
            result["screen"] = read;
        }

        await steps.AddAsync(id, new CaptureStep(PipelineSteps.Extract, "InstagramComments", "2", StepStatus.NeedsExtractor, "", "",
            JsonSerializer.SerializeToElement(result), "Thin caption: 0 characters, the minimum is 40."), Ct);
    }

    private Task AddAsync(string id, string url = Url, bool page = true, bool? screen = null) => AddAsync(store, store, store, id, url, page, screen);

    private IEnumerable<(string, string?)> Queued => queue.Messages.Select(m => (m.ItemId, m.FromStep));

    private async Task<CaptureItem> ItemAsync(string id) => (await store.GetAsync(id, Ct))!;

    private async Task RunAsync()
    {
        await job.RunAsync(Ct);
        while (await processor.ProcessNextAsync(Ct))
        {
        }
    }

    [Fact]
    public async Task An_older_post_without_text_gets_one_run_from_extract()
    {
        await AddAsync("thin");
        await AddAsync("tried", screen: false);
        await AddAsync("not-fetched", page: false);
        await AddAsync("web", url: "https://example.com/a");
        await AddAsync("profile", url: "https://www.instagram.com/ann/");

        await job.RunAsync(Ct);

        var message = Assert.Single(queue.Messages);
        Assert.Equal(("thin", ProcessingReason.Backfill, PipelineSteps.Extract, QueueLanes.Knowledge), (message.ItemId, message.Reason, message.FromStep, message.Lane));
        Assert.True(await processor.ProcessNextAsync(Ct));
        Assert.Equal([PipelineSteps.Extract, PipelineSteps.Summarise, PipelineSteps.Distil], ran);
        Assert.Equal((CaptureStatus.Summarised, "summary"), ((await ItemAsync("thin")).Status, (await ItemAsync("thin")).Summary));
    }

    [Fact]
    public async Task A_newer_item_goes_before_an_older_unreadable_post()
    {
        await AddAsync("thin");
        await store.CreateIfAbsentAsync(Items.New("new", CaptureStatus.Summarised, "2026-12-01T10:00:00.000Z", "https://example.com/a") with { Summary = "summary" }, Ct);
        await store.SaveAsync("new", Artifacts.Text, "text", Ct);

        await job.RunAsync(Ct);

        Assert.Equal([("new", PipelineSteps.Distil), ("thin", PipelineSteps.Extract)], Queued);
    }

    [Fact]
    public async Task A_post_with_nothing_readable_is_not_queued_again()
    {
        readable = false;
        await AddAsync("thin");

        await RunAsync();
        time.Now = time.Now.AddDays(1);
        await job.RunAsync(Ct);

        Assert.Equal([PipelineSteps.Extract], ran);
        Assert.Empty(queue.Messages);
        Assert.Equal(CaptureStatus.NeedsExtractor, (await ItemAsync("thin")).Status);
        Assert.False(await job.HasWorkAsync(Ct));
    }

    [Fact]
    public async Task A_limit_at_extract_keeps_the_status_and_the_post_runs_after_the_wait()
    {
        await AddAsync("thin");
        failure = step => step == PipelineSteps.Extract ? StepOutcome.Stop(StepStatus.BlockedQuota, "You've hit your limit") : null;

        await RunAsync();

        Assert.Equal(CaptureStatus.NeedsExtractor, (await ItemAsync("thin")).Status);
        time.Now = time.Now.AddDays(1);
        await job.RunAsync(Ct);
        Assert.Equal([("thin", PipelineSteps.Extract)], Queued);
    }

    [Fact]
    public async Task A_limit_at_the_summary_keeps_the_status_and_the_next_run_starts_at_the_summary()
    {
        await AddAsync("thin");
        failure = step => step == PipelineSteps.Summarise ? StepOutcome.Stop(StepStatus.BlockedQuota, "You've hit your limit") : null;

        await RunAsync();

        Assert.Equal(CaptureStatus.NeedsExtractor, (await ItemAsync("thin")).Status);
        time.Now = time.Now.AddDays(1);
        await job.RunAsync(Ct);
        Assert.Equal([("thin", PipelineSteps.Summarise)], Queued);
    }

    [Fact]
    public async Task A_limit_after_the_summary_leaves_the_post_summarised()
    {
        await AddAsync("thin");
        failure = step => step == PipelineSteps.Distil ? StepOutcome.Stop(StepStatus.BlockedQuota, "You've hit your limit") : null;

        await RunAsync();

        Assert.Equal(CaptureStatus.Summarised, (await ItemAsync("thin")).Status);
    }

    [Fact]
    public async Task A_waiting_backfill_gives_a_post_that_was_left_in_processing_its_status_back()
    {
        await AddAsync("thin");
        await job.RunAsync(Ct);
        await store.UpdatePipelineAsync("thin", i => i with { Status = CaptureStatus.Processing }, Ct);
        budget.Blocked(CaptureStatus.BlockedQuota, null);

        await processor.ProcessNextAsync(Ct);

        Assert.Equal(CaptureStatus.NeedsExtractor, (await ItemAsync("thin")).Status);
        Assert.Empty(ran);
    }

    [Fact]
    public async Task A_post_that_still_has_its_summary_is_left_alone()
    {
        await AddAsync("old");
        await store.UpdatePipelineAsync("old", i => i with { Summary = "old summary" }, Ct);
        await store.SaveAsync("old", Artifacts.Text, "old text", Ct);
        await store.AddAsync("old", new CaptureStep(PipelineSteps.Extract, "InstagramComments", "2", StepStatus.Done, "", "", null, null), Ct);

        await job.RunAsync(Ct);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task The_day_limit_of_the_reader_does_not_make_the_backfill_wait()
    {
        await AddAsync("thin");
        failure = step => step == PipelineSteps.Extract ? StepOutcome.Stop(StepStatus.BlockedQuota, "screen: limit") with { StepLimit = true } : null;

        await RunAsync();

        Assert.Null(budget.Wait);
        Assert.Empty(budget.Today().Queued);
        Assert.Equal(CaptureStatus.NeedsExtractor, (await ItemAsync("thin")).Status);
    }

    [Theory]
    [InlineData(ScreenBudget.PostsPerDay - 1, true)]
    [InlineData(ScreenBudget.PostsPerDay, false)]
    public async Task The_worker_queues_no_post_when_the_reader_has_no_place_today(int taken, bool queues)
    {
        using var host = Worker("true");
        var services = host.Services;
        for (var i = 0; i < taken; i++)
        {
            Assert.True(services.GetRequiredService<ScreenBudget>().TryTake($"other-{i}"));
        }

        await AddAsync(services.GetRequiredService<ICaptureStore>(), services.GetRequiredService<IContentStore>(), services.GetRequiredService<IStepStore>(), "thin");

        var result = await services.GetRequiredService<BackfillJob>().RunAsync(Ct);

        Assert.Equal(queues, ((InMemoryProcessingQueue)services.GetRequiredService<IProcessingQueue>()).Messages.Count == 1);
        Assert.Equal(queues, result != KindJobResult.Done);
        Assert.True(await services.GetRequiredService<BackfillJob>().HasWorkAsync(Ct));
    }

    private static IHost Worker(string screen)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Store:Provider"] = "InMemory";
        builder.Configuration["Queue:Provider"] = "InMemory";
        builder.Configuration["Knowledge:Owner"] = "github:1";
        builder.Configuration["Media:Enabled"] = "true";
        builder.Configuration["Media:Screen"] = screen;
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        return builder.Build();
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task The_worker_queues_the_older_posts_only_when_it_reads_the_screen(string screen, bool queues)
    {
        using var host = Worker(screen);
        var services = host.Services;
        await AddAsync(services.GetRequiredService<ICaptureStore>(), services.GetRequiredService<IContentStore>(), services.GetRequiredService<IStepStore>(), "thin");

        await services.GetRequiredService<BackfillJob>().RunAsync(Ct);

        Assert.Equal(queues, ((InMemoryProcessingQueue)services.GetRequiredService<IProcessingQueue>()).Messages.Count == 1);
    }
}
