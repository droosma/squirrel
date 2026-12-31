using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>
/// The worker host end to end with the in-memory store and queue: real registration, loop, runner, Readability and the Claude handler,
/// with a fake fetch handler (no network) and a fake Claude CLI (never the real one).
/// </summary>
public class WorkerHostTests
{
    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["Store:Provider"] = "InMemory",
        ["Queue:Provider"] = "InMemory",
        ["Worker:PollInterval"] = "00:00:00.050",
    };

    private static IHost Build(FakeClaudeCli cli, Dictionary<string, string?>? settings = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(settings ?? Settings);
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(cli));
        // The fetch handler is the first IHandler. Replace it with one that serves a page per URL.
        var fetch = builder.Services.First(d => d.ServiceType == typeof(IHandler));
        builder.Services.Remove(fetch);
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Fetch, "GenericHttpFetch", c =>
        {
            var html = c.Item.Url.Contains("instagram", StringComparison.Ordinal)
                ? "<html><head><meta property=\"og:title\" content=\"A reel\"></head><body><p>Log in</p></body></html>"
                : ReadabilityExtractTests.Article(ReadabilityExtractTests.ArticleText);
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", html);
            return StepOutcome.Done([]);
        })));
        return builder.Build();
    }

    private static async Task<CaptureItem> WaitForFinalStatus(ICaptureStore store, string id)
    {
        CaptureItem? item = null;
        await TestWait.UntilAsync(async () => (item = await store.GetAsync(id, CancellationToken.None)) is { Status: not ("captured" or "processing") });
        return item!;
    }

    private static List<PlannedStep> WithoutExtracts(HandlerRegistry registry, CaptureItem item) =>
        registry.Plan(item).Where(p => p.Step != PipelineSteps.Extracts).ToList();

    [Fact]
    public async Task A_new_kind_runs_as_the_last_step_of_the_worker()
    {
        var cli = new LearningCli { Kind = _ => LearningCli.Success(new { entries = new[] { new { text = "Never as root.", detail = "", quote = "" } } }) };
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Settings) { ["Knowledge:Owner"] = "github:1" });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(cli));
        builder.Services.Replace(ServiceDescriptor.Singleton(Warnings.Prompts()));
        builder.Services.Replace(ServiceDescriptor.Singleton(Warnings.Kinds()));
        using var host = builder.Build();
        var item = Items.New("a");
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(item, CancellationToken.None);
        var last = new HandlerRegistry(host.Services.GetServices<IHandler>()).Plan(item)[^1];

        await last.Handler!.RunAsync(new PipelineContext(item) { Text = "Page." }, CancellationToken.None);

        Assert.Equal(PipelineSteps.Extracts, last.Step);
        var entry = Assert.Single(await host.Services.GetRequiredService<IExtractStore>().ListAsync("a", CancellationToken.None));
        Assert.Equal(("warnings", "Never as root."), (entry.Kind, entry.Text));
    }

    [Fact]
    public void The_worker_registers_the_three_source_searches()
    {
        using var host = Build(new FakeClaudeCli(() => FakeClaudeCli.Success("A summary.")));

        Assert.Equal(["hackernews", "github", "arxiv"], host.Services.GetRequiredService<IReadOnlyList<ISourceSearch>>().Select(s => s.Place));
    }

    [Fact]
    public async Task The_worker_summarises_an_article_parks_a_thin_page_and_completes_a_job_for_a_deleted_item()
    {
        var cli = new FakeClaudeCli(() => FakeClaudeCli.Success("A page about Rust ownership.", "rust", "invented"));
        using var host = Build(cli);
        var store = host.Services.GetRequiredService<ICaptureStore>();
        var queue = host.Services.GetRequiredService<IProcessingQueue>();
        var capture = new CaptureService(store, queue, TimeProvider.System, NullLogger<CaptureService>.Instance);
        await store.CreateIfAbsentAsync(Items.New("tagged", status: "summarised", tags: ["rust"]), CancellationToken.None);
        var (articleId, reelId, goneId) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        foreach (var (id, url) in new[] { (articleId, "https://example.com/rust"), (reelId, "https://www.instagram.com/reel/abc/"), (goneId, "https://example.com/gone") })
        {
            Assert.Equal(CaptureOutcome.Created, (await capture.CaptureAsync(new CaptureRequest(2, id, url, null, null, null, "2026-11-29T10:00:00Z", "test/1"), new ItemOwner("test", "test"), CancellationToken.None)).Outcome);
        }

        await capture.DeleteAsync(new OwnerScope(new ItemOwner("test", "test"), IncludeUnowned: true), goneId, CancellationToken.None);

        await host.StartAsync();
        var article = await WaitForFinalStatus(store, articleId);
        var reel = await WaitForFinalStatus(store, reelId);
        await TestWait.UntilAsync(() => ((InMemoryProcessingQueue)queue).Messages.Count == 0);

        await host.StopAsync();

        Assert.NotNull(await host.Services.GetRequiredService<IHeartbeatStore>().LastBeatAsync(WorkerHeartbeat.Pipeline, CancellationToken.None));
        Assert.Equal(("summarised", "A page about Rust ownership."), (article.Status, article.Summary));
        var steps = host.Services.GetRequiredService<IStepStore>();
        var articleSteps = await steps.ListAsync(articleId, CancellationToken.None);
        var reelSteps = await steps.ListAsync(reelId, CancellationToken.None);
        Assert.Equal(["fetch", "extract", "summarise", "links", "follow"], articleSteps.Select(s => s.Step));
        Assert.Equal("rust", articleSteps[2].Result!.Value.GetProperty("suggestedTags")[0].GetProperty("tag").GetString());
        Assert.Equal(2, articleSteps[2].Result!.Value.GetProperty("suggestedTags").GetArrayLength()); // the fake also proposes a new tag
        Assert.Empty(article.Tags);
        Assert.NotNull(await host.Services.GetRequiredService<IContentStore>().ReadAsync(articleId, Artifacts.Text, CancellationToken.None));
        Assert.NotEmpty(await host.Services.GetRequiredService<IContentStore>().ReadAsync(articleId, Artifacts.Reading, CancellationToken.None) ?? "");
        Assert.Equal(("needs-extractor", (string?)null), (reel.Status, reel.Summary));
        Assert.StartsWith("No Instagram caption", reelSteps[^1].Error);
        Assert.Single(cli.Calls);
        Assert.Null(await store.GetAsync(goneId, CancellationToken.None));
        Assert.Empty(((InMemoryProcessingQueue)queue).Messages);
    }

    [Fact]
    public async Task A_settings_change_during_a_job_stops_the_worker_after_the_job_and_counts_no_second_attempt()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cli = new FakeClaudeCli(() =>
        {
            started.Set();
            release.Wait(TestWait.Hang);
            return FakeClaudeCli.Success("A page about Rust ownership.");
        });
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(Settings);
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(cli));
        var fetch = builder.Services.First(d => d.ServiceType == typeof(IHandler));
        builder.Services.Remove(fetch);
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Fetch, "GenericHttpFetch", c =>
        {
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", ReadabilityExtractTests.Article(ReadabilityExtractTests.ArticleText));
            return StepOutcome.Done([]);
        })));
        // As Program.cs does with a store version it read at start.
        builder.Services.AddHostedService(sp => new SettingsWatcher(sp.GetRequiredService<ISettingsStore>(), new SettingsBaseline(0),
            sp.GetRequiredService<PipelineWorker>().DrainAsync, sp.GetRequiredService<IHostApplicationLifetime>()));
        using var host = builder.Build();
        var store = host.Services.GetRequiredService<ICaptureStore>();
        var queue = (InMemoryProcessingQueue)host.Services.GetRequiredService<IProcessingQueue>();
        var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await store.CreateIfAbsentAsync(Items.New("running", url: "https://example.com/a"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Items.New("waiting", url: "https://example.com/b"), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("running", ProcessingReason.Captured), CancellationToken.None);
        await host.StartAsync();
        Assert.True(started.Wait(TestWait.Hang));

        await host.Services.GetRequiredService<ISettingsStore>().WriteAsync(new Dictionary<string, StoredSetting?>(), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("waiting", ProcessingReason.Captured), CancellationToken.None);
        await Task.Delay(SettingsWatcher.Interval + TimeSpan.FromSeconds(1));
        Assert.False(stopping.IsCancellationRequested);
        release.Set();
        await TestWait.UntilAsync(() => stopping.IsCancellationRequested);

        Assert.True(stopping.IsCancellationRequested);
        await host.StopAsync();
        Assert.Equal("summarised", (await store.GetAsync("running", CancellationToken.None))!.Status);
        Assert.Single(cli.Calls);
        // The job that ran is completed (no retry; only its follow-up step is queued). The job after the change was never claimed.
        Assert.Equal([("waiting", ProcessingReason.Captured), ("running", ProcessingReason.Reprocess)], queue.Messages.Select(m => (m.ItemId, m.Reason)));
        Assert.Equal("captured", (await store.GetAsync("waiting", CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task The_worker_makes_the_reading_version_of_a_saved_item_at_start()
    {
        using var host = Build(new FakeClaudeCli(() => FakeClaudeCli.Success("unused")));
        var store = host.Services.GetRequiredService<ICaptureStore>();
        var content = host.Services.GetRequiredService<IContentStore>();
        await store.CreateIfAbsentAsync(Items.New("old", status: "summarised"), CancellationToken.None);
        await content.SaveAsync("old", Artifacts.Html, ReadingPageTests.Page("list"), CancellationToken.None);
        await content.SaveAsync("old", Artifacts.Page, """{"finalUrl":"https://example.com/a","contentType":"text/html"}""", CancellationToken.None);

        await host.StartAsync();
        for (var i = 0; i < 100 && await content.ReadAsync("old", Artifacts.Reading, CancellationToken.None) is null; i++)
        {
            await Task.Delay(50);
        }

        await host.StopAsync();

        Assert.NotEmpty(await content.ReadAsync("old", Artifacts.Reading, CancellationToken.None) ?? "");
    }

    [Fact]
    public async Task A_settled_run_on_a_queued_item_sets_the_estimate()
    {
        using var host = Build(new FakeClaudeCli(() => FakeClaudeCli.Success("A page about Rust ownership.")));
        var store = host.Services.GetRequiredService<ICaptureStore>();
        var readingQueue = host.Services.GetRequiredService<IReadingQueueStore>();
        var owner = new ItemOwner("test", "test");
        await store.CreateIfAbsentAsync(Items.New("a"), CancellationToken.None);
        await readingQueue.AddAsync(owner, "a", CancellationToken.None);
        await host.Services.GetRequiredService<IProcessingQueue>().EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Captured), CancellationToken.None);

        await host.StartAsync();
        await WaitForFinalStatus(store, "a");
        async Task<QueueEntryView> Entry() =>
            Assert.Single((await readingQueue.ListAsync(owner, new QueueQuery(QueueQuery.Newest, null, null, null, 10), CancellationToken.None)).Items);
        await TestWait.UntilAsync(async () => (await Entry()).Estimate is not null);

        await host.StopAsync();

        var text = await host.Services.GetRequiredService<IContentStore>().ReadAsync("a", Artifacts.Text, CancellationToken.None);
        Assert.Equal(ReadingEstimates.From(SourceTypes.Web, null, null, text!.Length), (await Entry()).Estimate);
    }

    [Fact]
    public async Task A_worker_with_the_lanes_that_a_v0_17_0_install_wrote_processes_an_ask()
    {
        // worker.env of a v0.17.0 guest, new or updated; squirrel-update does not rewrite this value (D109).
        using var host = Build(new FakeClaudeCli(() => FakeClaudeCli.Success("unused")), new(Settings) { ["Worker:Lanes"] = "default,media,knowledge" });
        var asks = host.Services.GetRequiredService<IAskStore>();
        var ask = await asks.CreateAsync(new ItemOwner("test", "test"), "What did I save about Rust?", CancellationToken.None);
        await host.Services.GetRequiredService<IProcessingQueue>().EnqueueAsync(
            new ProcessingMessage(ask.Id, ProcessingReason.Ask, Kind: JobKinds.Ask, Lane: QueueLanes.Ask), CancellationToken.None);

        await host.StartAsync();
        async Task<string> Status() => (await asks.GetForWorkerAsync(ask.Id, CancellationToken.None))!.Status;
        await TestWait.UntilAsync(async () => await Status() is not (AskStatus.Pending or AskStatus.Answering));

        await host.StopAsync();

        Assert.Equal(AskStatus.Answered, await Status());
    }

    [Fact]
    public void The_worker_refuses_the_cosmos_store_because_it_has_no_content_store()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Provider"] = "Cosmos" }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => services.AddSquirrelWorker(config, new HostingEnvironment { EnvironmentName = "Production" }));
        Assert.Contains("content store", error.Message);
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Development", true)]
    public void Private_fetch_addresses_are_allowed_only_in_development(string environment, bool allowed)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(Settings) { ["Fetch:AllowPrivateAddresses"] = "true" }).Build();
        void Add() => new ServiceCollection().AddSquirrelWorker(config, new HostingEnvironment { EnvironmentName = environment });

        if (allowed)
        {
            Add();
        }
        else
        {
            Assert.Contains("Fetch:AllowPrivateAddresses", Assert.Throws<InvalidOperationException>(Add).Message);
        }
    }

    [Fact]
    public void Settings_bind_from_configuration()
    {
        using var host = Build(new FakeClaudeCli(() => FakeClaudeCli.Success("s")), new Dictionary<string, string?>(Settings)
        {
            ["Worker:MaxAttempts"] = "7",
            ["Extract:MinTextLength"] = "42",
            ["Claude:Model"] = "opus",
            ["Claude:Timeout"] = "00:01:00",
        });

        Assert.Equal(7, host.Services.GetRequiredService<WorkerOptions>().MaxAttempts);
        Assert.Equal(42, host.Services.GetRequiredService<ExtractOptions>().MinTextLength);
        Assert.Equal(("opus", TimeSpan.FromMinutes(1)), (host.Services.GetRequiredService<ClaudeOptions>().Model, host.Services.GetRequiredService<ClaudeOptions>().Timeout));
    }

    private MediaOptions MediaWith(Dictionary<string, string?> extra)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Settings).Concat(extra).ToDictionary(p => p.Key, p => p.Value));
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        return host.Services.GetRequiredService<MediaOptions>();
    }

    [Fact]
    public void Media_keys_win_over_the_old_youtube_keys()
    {
        var media = MediaWith(new() { ["Media:YtDlpPath"] = "/new", ["YouTube:YtDlpPath"] = "/old", ["YouTube:MaxDurationMinutes"] = "45" });

        Assert.Equal(("/new", 45), (media.YtDlpPath, media.MaxDurationMinutes));
    }

    [Fact]
    public void The_old_youtube_keys_still_work()
    {
        var media = MediaWith(new() { ["YouTube:YtDlpPath"] = "/old", ["YouTube:Enabled"] = "true" });

        Assert.Equal(("/old", true), (media.YtDlpPath, media.Enabled));
    }

    [Fact]
    public void Without_media_or_youtube_keys_the_defaults_apply()
    {
        var media = MediaWith([]);

        Assert.Equal(("yt-dlp", 90, false), (media.YtDlpPath, media.MaxDurationMinutes, media.Enabled));
    }

    [Theory]
    [InlineData("github:1", true)]
    [InlineData(null, false)]
    public void The_confirm_step_needs_a_knowledge_owner(string? owner, bool registered)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Settings) { ["Knowledge:Owner"] = owner });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        var confirm = new HandlerRegistry(host.Services.GetServices<IHandler>()).Plan(Items.New("a")).SingleOrDefault(p => p.Step == PipelineSteps.Confirm);

        Assert.Equal(registered, confirm is not null);
        if (registered)
        {
            Assert.IsType<EntityConfirm>(confirm!.Handler);
        }
    }

    [Theory]
    [InlineData("github:1", true)]
    [InlineData(null, false)]
    public void The_found_step_comes_before_learnings_needs_a_knowledge_owner_and_binds_its_options(string? owner, bool registered)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Settings)
        {
            ["Knowledge:Owner"] = owner, ["Found:Enabled"] = "false", ["Found:MaxPerItem"] = "2", ["Found:MaxPerDay"] = "3",
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        var plan = WithoutExtracts(new HandlerRegistry(host.Services.GetServices<IHandler>()), Items.New("a"));
        var last = registered ? plan[^2] : plan[^1];

        Assert.Equal(registered, last.Step == PipelineSteps.Found);
        Assert.Equal(registered, plan[^1].Step == PipelineSteps.Learnings);
        if (registered)
        {
            Assert.IsType<FoundItems>(last.Handler);
            Assert.Equal("enabled=False\nmaxPerItem=2\nmaxPerDay=3", last.Handler!.Configuration);
        }

        Assert.Equal(registered, host.Services.GetServices<IKindJob>().Any(k => k.Kind == JobKinds.ThingAnswer));
    }

    [Theory]
    [InlineData("github:1", true)]
    [InlineData(null, false)]
    public void The_things_step_comes_before_confirm_and_found_and_needs_a_knowledge_owner(string? owner, bool registered)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Settings) { ["Knowledge:Owner"] = owner });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        var registry = new HandlerRegistry(host.Services.GetServices<IHandler>());
        var plan = WithoutExtracts(registry, Items.New("a", url: "https://www.instagram.com/reel/abc/")).Select(p => p.Step).ToList();

        Assert.Equal(registered, plan.Contains(PipelineSteps.Things));
        Assert.DoesNotContain(PipelineSteps.Articles, plan);
        Assert.DoesNotContain(PipelineSteps.Things, registry.Plan(Items.New("a")).Select(p => p.Step));
        if (registered)
        {
            Assert.Equal([PipelineSteps.Things, PipelineSteps.Confirm, PipelineSteps.Found, PipelineSteps.Learnings], plan[^4..]);
        }
    }

    /// <summary>#560: an item without an owner belongs to Auth:Owner, also when Knowledge:Owner names another user.</summary>
    [Fact]
    public async Task The_distil_step_puts_an_item_without_an_owner_in_the_graph_of_the_auth_owner()
    {
        var cli = new FakeClaudeCli(() => new ClaudeCliResult(0,
            """{"type":"result","is_error":false,"result":"","structured_output":{"topics":[{"name":"rust","fromNote":false}],"entities":[],"claims":[],"questions":[]}}""", ""));
        using var host = Build(cli, new Dictionary<string, string?>(Settings) { ["Auth:Owner"] = "github:1", ["Knowledge:Owner"] = "github:2" });
        var item = Items.New("a") with { Summary = "A summary." };
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(item, CancellationToken.None);
        var distil = host.Services.GetServices<IHandler>().OfType<KnowledgeDistil>().Single();

        await distil.RunAsync(new PipelineContext(item) { Text = "Page." }, CancellationToken.None);

        var knowledge = host.Services.GetRequiredService<IKnowledgeStore>();
        Assert.Single(await knowledge.ListTopicsAsync(new KnowledgeOwner("github", "1"), null, CancellationToken.None));
        Assert.Empty(await knowledge.ListTopicsAsync(new KnowledgeOwner("github", "2"), null, CancellationToken.None));
    }

    [Fact]
    public void The_youtube_fetch_handler_comes_before_the_generic_one_and_its_settings_bind()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Settings)
        {
            ["Media:Enabled"] = "true",
            ["Media:YtDlpPath"] = "/opt/yt-dlp",
            ["Media:MaxDurationMinutes"] = "30",
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        var provider = host.Services;
        var registry = new HandlerRegistry(provider.GetServices<IHandler>());

        var youtube = registry.Plan(Items.New("a", url: "https://youtu.be/dQw4w9WgXcQ")).Single(p => p.Step == PipelineSteps.Fetch).Handler;
        var generic = registry.Plan(Items.New("b", url: "https://example.com/a")).Single(p => p.Step == PipelineSteps.Fetch).Handler;

        Assert.IsType<YouTubeMetadata>(youtube);
        var transcript = registry.Plan(Items.New("a", url: "https://youtu.be/dQw4w9WgXcQ")).Single(p => p.Step == PipelineSteps.Extract).Handler;
        Assert.IsType<ScreenText>(transcript);
        Assert.Equal("YouTubeTranscript", transcript!.Name);
        Assert.IsType<ReadabilityExtract>(registry.Plan(Items.New("b", url: "https://example.com/a")).Single(p => p.Step == PipelineSteps.Extract).Handler);
        Assert.IsType<GenericHttpFetch>(generic);
        Assert.Equal(("/opt/yt-dlp", 30), (provider.GetRequiredService<MediaOptions>().YtDlpPath, provider.GetRequiredService<MediaOptions>().MaxDurationMinutes));
        Assert.Contains("maxDurationMinutes=30", youtube!.Configuration);
        Assert.NotNull(provider.GetRequiredService<IYtDlpRunner>());
        Assert.NotEqual(0, provider.GetRequiredService<PublicAddressProxy>().Port);
    }

    [Fact]
    public void Youtube_items_use_the_generic_fetch_when_youtube_is_not_enabled()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(Settings);
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        var registry = new HandlerRegistry(host.Services.GetServices<IHandler>());

        var fetch = registry.Plan(Items.New("a", url: "https://youtu.be/dQw4w9WgXcQ")).Single(p => p.Step == PipelineSteps.Fetch).Handler;

        Assert.IsType<GenericHttpFetch>(fetch);
        Assert.DoesNotContain(host.Services.GetServices<IHandler>(), h => h is YouTubeMetadata);
    }
}
