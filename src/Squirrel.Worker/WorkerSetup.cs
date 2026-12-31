using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

/// <summary>The pipeline services of the worker: settings, handlers in registry order, runner, job processor, sweep and the loop.</summary>
public static class WorkerSetup
{
    /// <summary>
    /// Sections Worker, Fetch, Extract and Claude. Handlers register specific first, generic last (<see cref="HandlerRegistry"/>).
    /// The store, queue and content store come from <c>AddSquirrelStorage</c>. Fetch:AllowPrivateAddresses works only in Development (SEC-1).
    /// </summary>
    public static void AddSquirrelWorker(this IServiceCollection services, IConfiguration config, IHostEnvironment environment,
        Func<HttpMessageHandler>? web = null)
    {
        if (config["Store:Provider"] == "Cosmos")
        {
            throw new InvalidOperationException(
                "The worker needs a content store for extracted text. Cosmos has none yet: large text goes to Blob Storage later (D9). Use Store:Provider Postgres.");
        }

        // A prompt file that is not right fails the start, with its name (docs/pipeline-contract.md "Prompt files").
        services.AddSingleton(PromptFile.LoadAll());
        // A kind file that is not right fails the start the same way (docs/pipeline-contract.md "Kinds").
        var thingKinds = LoadThingKinds();

        var fetch = config.GetSection("Fetch").Get<FetchOptions>() ?? new FetchOptions();
        if (fetch.AllowPrivateAddresses && !environment.IsDevelopment())
        {
            throw new InvalidOperationException("Fetch:AllowPrivateAddresses is allowed only in the Development environment.");
        }

        var claude = config.GetSection("Claude").Get<ClaudeOptions>() ?? new ClaudeOptions();
        services.AddSingleton(config.GetSection("Worker").Get<WorkerOptions>() ?? new WorkerOptions());
        services.AddSingleton(config.GetSection("Extract").Get<ExtractOptions>() ?? new ExtractOptions());
        services.AddSingleton(claude);
        var github = config.GetSection("GitHub").Get<GitHubOptions>() ?? new GitHubOptions();
        services.AddSingleton(github);
        services.TryAddSingleton(TimeProvider.System);
        var cli = new ProcessClaudeCli(claude.Path);
        services.AddSingleton<IClaudeCli>(sp => sp.GetService<BackfillBudget>() is { } budget ? new BackfillClaudeCli(cli, budget) : cli);
        HttpMessageHandler Web() => web?.Invoke() ?? GenericHttpFetch.CreateHttpHandler(fetch);
        // The notes in OneDrive: the requests to Microsoft have the egress rules of the other fetches (D66).
        services.AddOneDrive(config, () => GenericHttpFetch.CreateHttpHandler(fetch));

        // D84: the old YouTube:* media keys are read first, then Media:* overrides them (one release of compatibility).
        var media = new MediaOptions();
        config.GetSection("YouTube").Bind(media);
        config.GetSection("Media").Bind(media);
        var legacyKeys = LegacyMediaKeys(config);
        if (legacyKeys.Count > 0)
        {
            services.AddHostedService(sp => new LegacyMediaKeysNotice(legacyKeys, sp.GetRequiredService<ILogger<LegacyMediaKeysNotice>>()));
        }

        services.AddSingleton(media);
        PostMediaFolder.CleanStale(media.TempRoot);
        // D129: without its speech model the worker runs as with media off, and restarts when the model is there.
        var modelMissing = SpeechModel.IsMissing(media.Enabled, media.Transcriber, media.WhisperModelPath);
        services.AddSingleton(new WorkerMedia(media.Enabled, modelMissing, media.WhisperModelPath));
        if (media.Enabled)
        {
            services.AddHostedService<MediaModelWatcher>();
        }

        services.AddSingleton(config.GetSection("YouTube").Get<YouTubeOptions>() ?? new YouTubeOptions());
        services.AddSingleton<IYtDlpRunner>(new YtDlpRunner(media.YtDlpPath));
        services.AddSingleton(new PublicAddressProxy(SafeConnect.For(fetch)));
        ScreenText WithScreen(IServiceProvider sp, IHandler inner, ScreenReader screen) => new(inner, sp.GetRequiredService<InstagramCaptionExtract>(),
            screen, sp.GetRequiredService<PostMediaFolder>(), sp.GetRequiredService<IContentStore>());

        // Handlers are first-match: the reel comments handler goes in front of the reel extract handlers it wraps (the transcript when Media is on, else the caption).
        services.AddSingleton<IHandler>(sp =>
        {
            var inner = (IHandler?)sp.GetService<InstagramReelTranscript>() ?? sp.GetRequiredService<InstagramCaptionExtract>();
            if (sp.GetService<ScreenReader>() is { } screen)
            {
                inner = WithScreen(sp, inner, screen);
            }

            return new InstagramComments(inner, sp.GetRequiredService<IYtDlpRunner>(), sp.GetRequiredService<PublicAddressProxy>());
        });
        if (media.Enabled && !modelMissing)
        {
            services.AddSingleton<IHandler, YouTubeMetadata>();
            services.AddSingleton<IAudioConverter>(new FfmpegConverter(media.FfmpegPath));
            services.AddSingleton(CreateTranscriber(media));
            YouTubeTranscript.CleanStale(media.TempRoot);
            services.AddSingleton<YouTubeTranscript>();
            services.AddSingleton<IHandler>(sp => sp.GetService<ScreenReader>() is { } screen
                ? WithScreen(sp, sp.GetRequiredService<YouTubeTranscript>(), screen)
                : sp.GetRequiredService<YouTubeTranscript>());
            services.AddSingleton(sp => new PodcastHttp(new HttpClient(GenericHttpFetch.CreateHttpHandler(fetch)) { Timeout = Timeout.InfiniteTimeSpan }, fetch));
            services.AddSingleton<IHandler>(sp => new PodcastFeed(sp.GetRequiredService<PodcastHttp>(), media, fetch, sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IHandler, PodcastTranscript>();
            services.AddSingleton(sp => new InstagramReelTranscript(
                sp.GetRequiredService<InstagramCaptionExtract>(), sp.GetRequiredService<IYtDlpRunner>(), sp.GetRequiredService<PublicAddressProxy>(),
                sp.GetRequiredService<IAudioConverter>(), sp.GetRequiredService<ITranscriber>(), media));
            services.AddSingleton<IHandler>(sp => sp.GetRequiredService<InstagramReelTranscript>());
            if (media.Screen)
            {
                services.AddSingleton<IPostMediaDownload, YtDlpPostMedia>();
                services.AddSingleton(sp => new PostMediaFolder(sp.GetRequiredService<IPostMediaDownload>(), media));
                services.AddSingleton(sp => new ScreenBudget(sp.GetRequiredService<TimeProvider>()));
                services.AddSingleton(sp => new ScreenReader(sp.GetRequiredService<IClaudeCli>(), new PictureFrames(media.FfmpegPath),
                    sp.GetRequiredService<ScreenBudget>(), sp.GetRequiredService<ClaudeOptions>()));
            }
        }

        services.AddSingleton(sp =>
            new GenericHttpFetch(new HttpClient(Web()) { Timeout = fetch.Timeout }, fetch, sp.GetRequiredService<TimeProvider>()));
        var browser = config.GetSection("Browser").Get<BrowserOptions>() ?? new BrowserOptions();
        if (browser.Enabled)
        {
            services.AddSingleton<IBrowserDriver>(sp => new AgentBrowserDriver(browser, sp.GetRequiredService<PublicAddressProxy>()));
            services.AddSingleton<IHandler>(sp => new FetchWithBrowserFallback(sp.GetRequiredService<GenericHttpFetch>(), new BrowserFetch(sp.GetRequiredService<IBrowserDriver>(), browser)));
        }
        else
        {
            services.AddSingleton<IHandler>(sp => sp.GetRequiredService<GenericHttpFetch>());
        }

        services.AddSingleton<InstagramCaptionExtract>();
        services.AddSingleton<IHandler>(sp => sp.GetRequiredService<InstagramCaptionExtract>());
        services.AddSingleton<ReadabilityExtract>();
        services.AddSingleton<IHandler>(sp => sp.GetRequiredService<ReadabilityExtract>());
        services.AddSingleton<IKindJob, ReadingBackfillJob>();
        services.AddSingleton<IHandler, ClaudeCodeHeadless>();
        services.AddSingleton(sp => CreateGitHubClient(web?.Invoke(), github, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IHandler, GitHubLinks>();
        services.AddSingleton<IHandler>(sp => new LinkFollow(sp.GetRequiredService<GenericHttpFetch>(), config.GetSection("Follow").Get<FollowOptions>() ?? new FollowOptions()));
        // D99: one instance owner rule (Auth:Owner, falling back to Knowledge:Owner) for the backfill and for the knowledge of items with no owner.
        var ownerPolicy = OwnerPolicy.FromConfiguration(config["Auth:Owner"], config["Knowledge:Owner"]);
        // Before every other service that reads the owner: the user that the setting stands for is read at start and then again (capture contract v29).
        if (services.Any(s => s.ServiceType == typeof(IUserLogins)))
        {
            services.AddHostedService<OwnerFollow>();
        }

        if (KnowledgeOwner.Parse(config["Knowledge:Owner"]) is not null && ownerPolicy.InstanceOwner is not null)
        {
            // Without Knowledge:Owner (provider:userId) there is no distil step (D83).
            FallbackOwner Owner(IServiceProvider sp) => new(ownerPolicy, sp.GetService<IUserLogins>(), sp.GetRequiredService<TimeProvider>());
            services.AddSingleton<IHandler>(sp => new KnowledgeDistil(sp.GetRequiredService<IClaudeCli>(), sp.GetRequiredService<IKnowledgeStore>(),
                Owner(sp), sp.GetRequiredService<ClaudeOptions>(), sp.GetRequiredService<IResearchStore>(), sp.GetRequiredService<IProcessingQueue>(),
                sp.GetRequiredService<ILogger<KnowledgeDistil>>()));
            var knowledgeOptions = new KnowledgeOptions();
            if (int.TryParse(config["Knowledge:BackfillPerDay"], out var perDay) && perDay >= 0)
            {
                knowledgeOptions.BackfillPerDay = perDay;
            }

            services.AddSingleton<IHandler>(sp => CreateThings(sp.GetRequiredService<IClaudeCli>(), sp.GetRequiredService<IGitHubClient>(),
                CreateBookFinder(web?.Invoke(), config["GoogleBooks:ApiKey"]),
                CreateArticleFind(sp.GetRequiredService<IClaudeCli>(), sp.GetRequiredService<GenericHttpFetch>(), Web, fetch,
                    sp.GetRequiredService<IContentStore>(), sp.GetRequiredService<ClaudeOptions>(), sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<ILoggerFactory>()),
                thingKinds,
                sp.GetRequiredService<IKnowledgeStore>(), sp.GetRequiredService<IStepStore>(), sp.GetRequiredService<IContentStore>(), Owner(sp),
                sp.GetRequiredService<ClaudeOptions>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<ScreenReader>(), sp.GetService<PostMediaFolder>()));
            var found = config.GetSection("Found").Get<FoundOptions>() ?? new FoundOptions();
            services.AddSingleton(sp => new FoundItems(sp.GetRequiredService<ICaptureStore>(), sp.GetRequiredService<IStepStore>(),
                sp.GetRequiredService<IContentStore>(), sp.GetRequiredService<IProcessingQueue>(), sp.GetRequiredService<IKnowledgeStore>(), Owner(sp),
                found, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<FoundItems>>(), thingKinds));
            services.AddSingleton<IHandler>(sp => sp.GetRequiredService<FoundItems>());
            services.AddSingleton<IKindJob, ThingAnswerJob>();
            services.AddSingleton<IHandler>(sp => new ItemLearnings(sp.GetRequiredService<IClaudeCli>(), sp.GetRequiredService<ILearningStore>(),
                sp.GetRequiredService<IKnowledgeStore>(), sp.GetRequiredService<IContentStore>(), sp.GetRequiredService<IStepStore>(),
                Owner(sp), sp.GetRequiredService<ClaudeOptions>(), sp.GetRequiredService<IExtractStore>(), sp.GetRequiredService<ExtractKinds>(),
                sp.GetRequiredService<ILogger<ItemLearnings>>()));
            services.AddSingleton<IHandler>(sp => new ItemExtracts(sp.GetRequiredService<IClaudeCli>(), sp.GetRequiredService<IExtractStore>(),
                sp.GetRequiredService<ExtractKinds>(), sp.GetRequiredService<IReadOnlyDictionary<string, PromptFile>>(),
                sp.GetRequiredService<ClaudeOptions>(), sp.GetRequiredService<ILogger<ItemExtracts>>()));
            services.AddSingleton(knowledgeOptions);
            services.AddSingleton<IKindJob, TopicDigestJob>();
            services.AddSingleton<BackfillBudget>();
            services.AddSingleton<IBackfillGate>(sp => sp.GetRequiredService<BackfillBudget>());
            services.AddSingleton(sp => new BackfillJob(sp.GetRequiredService<ICaptureStore>(), sp.GetRequiredService<IStepStore>(),
                sp.GetRequiredService<IKnowledgeStore>(), sp.GetRequiredService<IProcessingQueue>(), sp.GetRequiredService<HandlerRegistry>(),
                sp.GetRequiredService<PipelineRunner>(), sp.GetRequiredService<IReadOnlyDictionary<string, PromptFile>>(), Owner(sp), knowledgeOptions,
                sp.GetRequiredService<BackfillBudget>(), sp.GetRequiredService<BackfillProgress>())
            {
                ReadsScreen = sp.GetService<ScreenReader>() is not null,
                ScreenHasPlace = id => sp.GetService<ScreenBudget>()?.HasPlace(id) ?? true,
            });
            services.AddSingleton<IKindJob>(sp => new BackfillKindJob(JobKinds.LearningsBackfill, sp.GetRequiredService<BackfillJob>()));
            services.AddSingleton<IKindJob>(sp => new BackfillKindJob(JobKinds.DistilBackfill, sp.GetRequiredService<BackfillJob>()));
            services.AddHostedService<BackfillStarter>();
            services.AddSingleton<IHandler>(sp => new EntityConfirm(sp.GetRequiredService<IKnowledgeStore>(),
                sp.GetRequiredService<IGitHubClient>(), new ConfirmOptions(Owner(sp))));
        }

        services.AddSingleton<HandlerRegistry>();
        services.AddSingleton<BackfillProgress>();
        services.AddSingleton<PipelineRunner>();
        services.AddSingleton<JobProcessor>();
        services.AddSingleton<Sweeper>();
        // D98, D99: the owner-backfill job fills the owner of the items stored before ownership. The job is registered even without an
        // instance owner: a queued job then completes with a warning instead of being poisoned as an unknown kind.
        services.AddSingleton(ownerPolicy);
        services.AddSingleton<IKindJob, OwnerBackfillJob>();
        services.AddSingleton<IKindJob, AskAnswerJob>();
        services.AddSingleton<ResearchEvidence>();
        services.AddSingleton(sp => SourceSearch.All(fetch, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<IKindJob, ResearchRunJob>();
        services.AddSingleton<IKindJob, ResearchChatJob>();
        services.AddSingleton<IKindJob, ResearchLookJob>();
        if (services.Any(s => s.ServiceType == typeof(IJobQueries)))
        {
            services.AddSingleton<VaultGraphReader>();
            services.AddSingleton<IKindJob, VaultSyncJob>();
            services.AddHostedService<VaultSyncSchedule>();
        }

        services.AddHostedService<ResearchLookCheck>();
        services.AddHostedService<KnowledgeMoveStarter>();
        services.AddHostedService<OwnerBackfillStarter>();
        services.AddHostedService<ReadingBackfillStarter>();
        // D122: before the worker loop, so the first job already runs with the stored token.
        if (config.TryGetStoredValue("CLAUDE_CODE_OAUTH_TOKEN", out var storedToken))
        {
            var tokenFile = config["Claude:TokenFile"] is { Length: > 0 } path ? path : ClaudeTokenFile.DefaultPath;
            services.AddHostedService(sp => new ClaudeTokenFile(tokenFile, storedToken, sp.GetRequiredService<ICaptureStore>(),
                sp.GetRequiredService<IStepStore>(), sp.GetRequiredService<IProcessingQueue>(), sp.GetRequiredService<ILogger<ClaudeTokenFile>>()));
        }

        services.AddSingleton<PipelineWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<PipelineWorker>());
        services.AddSingleton(sp => new ServerSettingsReport(
            config, ChildUser.Claude, ChildUser.ClaudeRunner, sp.GetRequiredService<ILogger<ServerSettingsReport>>()));
        services.AddHostedService<HeartbeatWriter>();
    }

    internal static IReadOnlyList<ThingKind> LoadThingKinds() => ThingKind.LoadAll(ThingKind.FinderNames);

    internal static BookFinder CreateBookFinder(HttpMessageHandler? web, string? googleBooksApiKey)
    {
        var options = new BookOptions { GoogleBooksApiKey = googleBooksApiKey };
        var http = new HttpClient(web ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        return new BookFinder(new CatalogueHttp(http, options), options);
    }

    internal static IGitHubClient CreateGitHubClient(HttpMessageHandler? web, GitHubOptions options, TimeProvider time) =>
        new GitHubClient(CreateGitHubHttp(web), options, time);

    internal static ThingsStep CreateThings(IClaudeCli cli, IGitHubClient github, BookFinder books, ArticleFind articles, IReadOnlyList<ThingKind> kinds, IKnowledgeStore knowledge,
        IStepStore steps, IContentStore content, FallbackOwner owner, ClaudeOptions claude, TimeProvider time,
        ScreenReader? screen = null, PostMediaFolder? media = null)
    {
        List<IPostReader> readers = [new CaptionReader(content), new CommentsReader(content), new SpeechReader(content)];
        if (screen is not null)
        {
            readers.Add(screen);
        }

        return new(cli, readers, kinds, [new GitHubFinder(github), books, articles], knowledge, steps, content, owner, claude, time, media);
    }

    internal static ArticleFind CreateArticleFind(IClaudeCli cli, GenericHttpFetch pages, Func<HttpMessageHandler> web, FetchOptions fetch, IContentStore content,
        ClaudeOptions claude, TimeProvider time, ILoggerFactory loggers) =>
        new(cli, pages, new PodcastHttp(new HttpClient(web()) { Timeout = Timeout.InfiniteTimeSpan }, fetch),
            new HackerNewsSearch(new HttpClient(web()) { Timeout = Timeout.InfiniteTimeSpan }, time,
                loggers.CreateLogger<HackerNewsSearch>(), newestFirst: true),
            content, claude, time, loggers.CreateLogger<ArticleFind>());

    /// <summary>The <c>YouTube:*</c> keys that are now <c>Media:*</c> keys and are set in the configuration.</summary>
    private static List<string> LegacyMediaKeys(IConfiguration config)
    {
        var section = config.GetSection("YouTube");
        return typeof(MediaOptions).GetProperties().Select(p => p.Name).Where(n => section[n] is not null).Select(n => "YouTube:" + n).ToList();
    }

    /// <summary>
    /// D85: <c>whisper</c> (default) or <c>azure-speech</c>. A missing endpoint or key, or an unknown value, fails at start (no silent fallback).
    /// The Azure call uses a plain client: the endpoint is the owner's own configured service, like api.github.com, not a fetched URL.
    /// </summary>
    public static ITranscriber CreateTranscriber(MediaOptions media)
    {
        switch (media.Transcriber)
        {
            case "whisper":
                return new WhisperCppTranscriber(media.WhisperPath, media.WhisperModelPath, media.WhisperLanguage);
            case "azure-speech":
                AzureSpeechTranscriber.Validate(media.AzureSpeech);
                return new AzureSpeechTranscriber(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, media.AzureSpeech);
            default:
                throw new InvalidOperationException($"Media:Transcriber '{media.Transcriber}' is not known. Use whisper or azure-speech.");
        }
    }

    private static HttpClient CreateGitHubHttp(HttpMessageHandler? handler)
    {
        var http = new HttpClient(handler ?? new HttpClientHandler()) { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(GenericHttpFetch.UserAgent);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }
}

/// <summary>
/// Writes the worker heartbeat every <see cref="WorkerHeartbeat.Interval"/> (D37, BUG-8), also while a long job runs. The web host's /health reads it.
/// A failed write is logged and tried again at the next interval.
/// </summary>
public sealed class HeartbeatWriter(IHeartbeatStore heartbeats, WorkerMedia media, ServerSettingsReport report, TimeProvider time,
    ILogger<HeartbeatWriter> logger, BackfillProgress? backfill = null, BackfillBudget? budget = null) : BackgroundService
{
    /// <summary>How long a server settings report is repeated: the Claude launcher reads claude.env at every run, so it can change while the worker runs.</summary>
    public static readonly TimeSpan ReportInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ServerSettings? server = null;
        var readAt = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(WorkerHeartbeat.Interval, time);
        do
        {
            try
            {
                if (server is null || time.GetUtcNow() - readAt >= ReportInterval)
                {
                    server = await report.ReadAsync(stoppingToken);
                    readAt = time.GetUtcNow();
                }

                await heartbeats.BeatAsync(WorkerHeartbeat.Pipeline, new Heartbeat(time.GetUtcNow(), media.Status(), server, backfill?.Left, budget?.Wait), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Heartbeat write failed; trying again in {Interval}.", WorkerHeartbeat.Interval);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>
/// The worker loop: claim a job and process it; when the queue is empty, wait PollInterval. Every SweepInterval, run the sweep (D19).
/// One job at a time. An unexpected error is logged and the loop goes on after PollInterval. <see cref="DrainAsync"/> ends the loop between jobs.
/// </summary>
public sealed class PipelineWorker(JobProcessor processor, Sweeper sweeper, WorkerOptions options, ClaudeOptions claude, TimeProvider time, ILogger<PipelineWorker> logger)
    : BackgroundService
{
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool draining;

    /// <summary>Claims no new job. The task ends when the job that runs now is done.</summary>
    public Task DrainAsync()
    {
        draining = true;
        return drained.Task;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Worker started. User agent: {UserAgent}. Claude Code: {Path}, model {Model}.",
            GenericHttpFetch.UserAgent, claude.Path, claude.Model.Length > 0 ? claude.Model : "(CLI default)");
        var nextSweep = time.GetUtcNow() + options.SweepInterval;
        while (!stoppingToken.IsCancellationRequested && !draining)
        {
            try
            {
                if (time.GetUtcNow() >= nextSweep)
                {
                    await sweeper.SweepAsync(stoppingToken);
                    nextSweep = time.GetUtcNow() + options.SweepInterval;
                }

                if (!await processor.ProcessNextAsync(stoppingToken))
                {
                    await Task.Delay(options.PollInterval, time, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Worker loop error. The next try is in {Delay}.", options.PollInterval);
                try
                {
                    await Task.Delay(options.PollInterval, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        drained.TrySetResult();
    }
}

/// <summary>Logs one line at start when a deprecated <c>YouTube:*</c> media key is set (D84).</summary>
public sealed class LegacyMediaKeysNotice(IReadOnlyList<string> keys, ILogger<LegacyMediaKeysNotice> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogWarning("Deprecated settings {Keys}: rename them to Media:*. The YouTube:* names stop working in a later release (D84).", string.Join(", ", keys));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Moves the knowledge rows of every item to the graph of its owner once at start (#567, docs/pipeline-contract.md "Knowledge owner"):
/// rows that the previous release wrote after the migration, or that a failed move left behind. The move is idempotent. A failure is logged
/// and the worker starts anyway; the next start tries again.
/// </summary>
public sealed class KnowledgeMoveStarter(IKnowledgeStore knowledge, ILogger<KnowledgeMoveStarter> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await knowledge.MoveToItemOwnersAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Moving the knowledge rows to their item owners failed; some rows may be in another user's graph. The next worker start tries again.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Queues one <c>reading-backfill</c> job at start while a saved item has a page and no reading version of this format. The check runs in the background: it reads
/// the artifacts of the items one by one. A failed check is logged.
/// </summary>
public sealed class ReadingBackfillStarter(ICaptureStore store, IContentStore content, ReadabilityExtract extract, IProcessingQueue queue, WorkerOptions options,
    ILogger<ReadingBackfillStarter> logger, ILogger<ReadingBackfillJob> jobLogger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (!QueueLanes.Parse(options.Lanes).Contains(null))
        {
            return;
        }

        try
        {
            if (await new ReadingBackfillJob(store, content, extract, jobLogger).HasWorkAsync(cancellationToken))
            {
                await queue.EnqueueAsync(new ProcessingMessage(JobKinds.ReadingBackfill, ProcessingReason.Sweep, Kind: JobKinds.ReadingBackfill), cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The reading-backfill job could not be queued at start; the next start tries again.");
        }
    }
}

/// <summary>
/// Queues one owner-backfill job at start when the instance owner is set, the worker serves the default lane and items with no owner exist
/// (docs/pipeline-contract.md "Owner backfill"). The queue port cannot return or look up a job (D50), so a restart before the job runs can queue
/// a second one; the job is idempotent and every job queues at most one successor, so duplicates stay bounded. A failed check or enqueue is logged
/// and the worker starts anyway: the read-time rule (D98) covers the unowned items until the job runs.
/// </summary>
public sealed class OwnerBackfillStarter(ICaptureStore store, OwnerPolicy policy, IProcessingQueue queue, WorkerOptions options, ILogger<OwnerBackfillStarter> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (policy.InstanceOwner is not { } owner || !QueueLanes.Parse(options.Lanes).Contains(null))
        {
            return;
        }

        try
        {
            if (!await HasUnownedAsync(owner, cancellationToken))
            {
                return;
            }

            await queue.EnqueueAsync(new ProcessingMessage(JobKinds.OwnerBackfill, ProcessingReason.Sweep, Kind: JobKinds.OwnerBackfill), cancellationToken);
            logger.LogInformation("Items stored before ownership have no owner; queued one owner-backfill job.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The owner-backfill job could not be queued at start; the read-time rule (D98) covers the items without an owner until it runs.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// True when at least one item has no owner. The store port has no count of the unowned rows: the instance owner's scope counts its own items
    /// and, with <see cref="OwnerScope.IncludeUnowned"/>, also the unowned ones (D98). The difference of the two counts, one query each, is the number
    /// of unowned rows.
    /// </summary>
    private async Task<bool> HasUnownedAsync(ItemOwner owner, CancellationToken cancellationToken)
    {
        var query = new CaptureQuery([], [], null, CaptureQuery.DefaultPageSize) { Archived = ArchivedFilter.All };
        var scope = new OwnerScope(owner, IncludeUnowned: true);
        var withUnowned = await store.CountAsync(scope, query, cancellationToken);
        var owned = await store.CountAsync(scope with { IncludeUnowned = false }, query, cancellationToken);
        return withUnowned.Total > owned.Total;
    }
}
