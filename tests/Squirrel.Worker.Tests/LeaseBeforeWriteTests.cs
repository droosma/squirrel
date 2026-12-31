using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>
/// A run whose lease went to another run writes nothing into the stores of its handler (docs/pipeline-contract.md "Worker rules").
/// </summary>
public sealed class LeaseBeforeWriteTests : IDisposable
{
    private const string Caption = "Put rules in code https://github.com/acme/alpha https://github.com/acme/beta";
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly ServiceProvider provider;
    private readonly ManualTime time = new(new DateTimeOffset(2026, 12, 31, 10, 0, 0, TimeSpan.Zero));
    private readonly WorkerOptions options = new() { Lanes = QueueLanes.Knowledge };
    private readonly InMemoryProcessingQueue queue;
    private readonly ICaptureStore items;
    private readonly IStepStore steps;
    private readonly IContentStore content;
    private readonly IKnowledgeStore knowledge;
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("lease-");
    private readonly List<string> writes = [];
    private string? stealAt;
    private int callsBeforeSteal;
    private Action? steal;
    private bool stolen;

    public LeaseBeforeWriteTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory" }).Build();
        var services = new ServiceCollection();
        services.AddSquirrelStorage(config);
        provider = services.BuildServiceProvider();
        queue = new InMemoryProcessingQueue(time);
        items = provider.GetRequiredService<ICaptureStore>();
        steps = provider.GetRequiredService<IStepStore>();
        content = provider.GetRequiredService<IContentStore>();
        knowledge = provider.GetRequiredService<IKnowledgeStore>();
        steal = () =>
        {
            time.Now += options.Lease + TimeSpan.FromSeconds(1);
            Assert.NotNull(queue.ClaimAsync(options.Lease, QueueLanes.Knowledge, Ct).GetAwaiter().GetResult());
        };
    }

    public void Dispose()
    {
        provider.Dispose();
        temp.Delete(recursive: true);
    }

    private void Steal()
    {
        if (Interlocked.Exchange(ref steal, null) is { } run)
        {
            run();
            stolen = true;
        }
    }

    private T Tap<T>() where T : class => Tap(provider.GetRequiredService<T>());

    /// <summary>The store as the handler sees it: it records each write after the lease is gone.</summary>
    private T Tap<T>(T inner) where T : class => Recorder<T>.Wrap(inner, method =>
    {
        if (method == stealAt && callsBeforeSteal-- == 0)
        {
            Steal();
        }

        string[] reads = ["Get", "List", "Find", "Read", "Latest", "Candidates", "Hold"];
        if (stolen && !reads.Any(method.StartsWith))
        {
            writes.Add($"{typeof(T).Name}.{method}");
        }
    });

    private async Task SaveAsync(string url = "https://www.instagram.com/reel/abc/")
    {
        await items.CreateIfAbsentAsync(Items.New("a", url: url) with { Summary = "A summary.", Owner = new ItemOwner("github", "1") }, Ct);
        await content.SaveAsync("a", Artifacts.Text, Caption, Ct);
    }

    private JobProcessor Processor(IHandler? handler, params IKindJob[] jobs)
    {
        var fetch = new FakeHandler(PipelineSteps.Fetch, "fetch", context =>
        {
            context.Text = Caption;
            context.Title = "A title";
            return StepOutcome.Done(new());
        });
        IHandler[] handlers = handler is null ? [fetch] : [fetch, handler];
        var runner = new PipelineRunner(new HandlerRegistry(handlers, handlers.Select(h => h.Step).ToList()), items, content, steps, time,
            NullLogger<PipelineRunner>.Instance);
        return new JobProcessor(queue, items, steps, runner, options, time, NullLogger<JobProcessor>.Instance, jobs);
    }

    private Task EnqueueAsync(string? kind = null) =>
        queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Captured, Lane: QueueLanes.Knowledge, Kind: kind), Ct);

    /// <summary>The first run loses its lease and writes nothing. The run that has the lease then ends well.</summary>
    private async Task AssertLostThenEndsAsync(IHandler handler)
    {
        var processor = Processor(handler);
        await EnqueueAsync();

        Assert.True(await processor.ProcessNextAsync(Ct));

        Assert.True(stolen);
        Assert.Empty(writes);
        time.Now += options.Lease + TimeSpan.FromSeconds(1);
        Assert.True(await processor.ProcessNextAsync(Ct));
        Assert.NotEmpty(writes);
        Assert.Equal(CaptureStatus.Processed, (await items.GetAsync("a", Ct))!.Status);
        Assert.True(await queue.IsEmptyAsync([QueueLanes.Knowledge], Ct));
    }

    private static ClaudeCliResult Answer(object output) => QueueClaude.Structured(output);

    [Fact]
    public async Task Distil_writes_no_knowledge()
    {
        await SaveAsync();
        stealAt = nameof(IKnowledgeStore.HoldItemAsync);
        var cli = new FakeClaudeCli(() => Answer(new
        {
            topics = new[] { new { name = "rust", fromNote = false } },
            entities = new[] { new { name = "Ada", type = "person" } },
            claims = new[] { new { text = "Ada wrote it.", quote = "", entity = "Ada" } },
            questions = Array.Empty<string>(),
        }));

        await AssertLostThenEndsAsync(new KnowledgeDistil(cli, Tap<IKnowledgeStore>(), Me, new ClaudeOptions(), Tap<IResearchStore>(),
            Tap<IProcessingQueue>(queue), NullLogger<KnowledgeDistil>.Instance));
    }

    [Fact]
    public async Task Learnings_writes_no_learning_and_no_creator()
    {
        await SaveAsync("https://example.com/article");
        stealAt = nameof(IKnowledgeStore.HoldItemAsync);
        var cli = new LearningCli();
        cli.Page(Caption, ("Put rules in code", "gates"));

        await AssertLostThenEndsAsync(new ItemLearnings(cli, Tap<ILearningStore>(), Tap<IKnowledgeStore>(), content, steps, Me, new ClaudeOptions(),
            Tap<IExtractStore>(), Warnings.WithoutCall, NullLogger<ItemLearnings>.Instance));
    }

    [Fact]
    public async Task Extracts_writes_no_entry()
    {
        await SaveAsync("https://example.com/article");
        var cli = new FakeClaudeCli(() =>
        {
            Steal();
            return Answer(new { entries = Array.Empty<object>() });
        });

        var prompts = PromptFileTests.Contents();
        prompts[Warnings.Step] = Warnings.Prompt();

        await AssertLostThenEndsAsync(new ItemExtracts(cli, Tap<IExtractStore>(), Warnings.Kinds(), PromptFile.Read(prompts), new ClaudeOptions(),
            NullLogger<ItemExtracts>.Instance));
    }

    [Fact]
    public async Task Confirm_writes_no_check_for_the_entity_whose_request_lost_the_lease()
    {
        ItemLink Link(string name) => new($"https://github.com/acme/{name}", LinkStatus.Confirmed, $"acme/{name}");
        await items.CreateIfAbsentAsync(Items.New("a") with { Owner = new ItemOwner("github", "1"), Links = [Link("alpha"), Link("beta")] }, Ct);
        var ids = new List<string>();
        foreach (var name in new[] { "alpha", "beta" })
        {
            var entity = await knowledge.UpsertEntityAsync(Me, "project", name, [], Ct);
            Assert.True(await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", entity.Id, "model", "a"), Ct));
            ids.Add(entity.Id);
        }

        async Task<(string?, string?)> UrlsAsync() => ((await knowledge.GetEntityAsync(Me, ids[0], Ct))!.Url, (await knowledge.GetEntityAsync(Me, ids[1], Ct))!.Url);

        var github = new Repositories(name =>
        {
            if (name == "beta")
            {
                Steal();
            }
        });
        var processor = Processor(new EntityConfirm(Tap<IKnowledgeStore>(), github, new ConfirmOptions(Me)));
        await EnqueueAsync();

        Assert.True(await processor.ProcessNextAsync(Ct));

        Assert.True(stolen);
        Assert.Empty(writes);
        Assert.Equal(("https://github.com/acme/alpha", null), await UrlsAsync());
        time.Now += options.Lease + TimeSpan.FromSeconds(1);
        Assert.True(await processor.ProcessNextAsync(Ct));
        Assert.Equal(("https://github.com/acme/alpha", "https://github.com/acme/beta"), await UrlsAsync());
        Assert.Equal(CaptureStatus.Processed, (await items.GetAsync("a", Ct))!.Status);
        Assert.True(await queue.IsEmptyAsync([QueueLanes.Knowledge], Ct));
    }

    private sealed class Repositories(Action<string> asked) : IGitHubClient
    {
        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken)
        {
            asked(name);
            return Task.FromResult<GitHubRepo?>(new GitHubRepo($"{owner}/{name}", $"https://github.com/{owner}/{name}"));
        }

        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static readonly IReadOnlyList<ThingKind> Tools =
        [ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]).Single(k => k.Name == ThingKind.Tool)];

    private ThingsStep Things(IPostReader reader, PostMediaFolder? media = null) =>
        new(new FakeClaudeCli(() => Answer(new { things = Array.Empty<object>() })), [reader], Tools, [], Tap<IKnowledgeStore>(), Tap<IStepStore>(),
            Tap<IContentStore>(), Me, new ClaudeOptions(), TimeProvider.System, media);

    [Fact]
    public async Task Things_writes_no_thing()
    {
        await SaveAsync();
        stealAt = nameof(IKnowledgeStore.HoldItemAsync);

        await AssertLostThenEndsAsync(Things(new CaptionReader(content)));
    }

    [Fact]
    public async Task Things_stores_no_screen_text_after_the_call_of_the_reader()
    {
        await SaveAsync();
        var media = new PostMediaFolder(new Download(), new MediaOptions { TempRoot = temp.FullName });

        await AssertLostThenEndsAsync(Things(new Screen(Steal), media));
    }

    private FoundItems Found() => new(Tap<ICaptureStore>(), Tap<IStepStore>(), Tap<IContentStore>(), Tap<IProcessingQueue>(queue), Tap<IKnowledgeStore>(), Me,
        new FoundOptions(), time, NullLogger<FoundItems>.Instance, TestKinds.All);

    [Fact]
    public async Task Found_makes_no_item()
    {
        await SaveAsync();
        stealAt = nameof(IKnowledgeStore.HoldItemAsync);
        var handler = Found();
        var processor = Processor(handler);
        await EnqueueAsync();

        await processor.ProcessNextAsync(Ct);

        Assert.True(stolen);
        Assert.Empty(writes);
        time.Now += options.Lease + TimeSpan.FromSeconds(1);
        await processor.ProcessNextAsync(Ct);
        Assert.Equal(CaptureStatus.Processed, (await items.GetAsync("a", Ct))!.Status);
        Assert.Equal(2, (await knowledge.ListItemEdgesAsync(Me, ["a"], Ct)).Count);
    }

    [Fact]
    public async Task Found_stores_no_progress_when_the_lease_goes_between_two_items()
    {
        await SaveAsync();
        (stealAt, callsBeforeSteal) = (nameof(IKnowledgeStore.HoldItemAsync), 1);
        await EnqueueAsync();

        await Processor(Found()).ProcessNextAsync(Ct);

        Assert.True(stolen);
        Assert.Empty(writes);
        Assert.Single(await knowledge.ListItemEdgesAsync(Me, ["a"], Ct));
        Assert.DoesNotContain(await steps.ListAsync("a", Ct), s => s.Step == PipelineSteps.Found);
    }

    [Fact]
    public async Task Found_stores_its_progress_at_a_shutdown()
    {
        await SaveAsync();
        using var stop = new CancellationTokenSource();
        steal = stop.Cancel;
        (stealAt, callsBeforeSteal) = (nameof(IKnowledgeStore.HoldItemAsync), 1);
        await EnqueueAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Processor(Found()).ProcessNextAsync(stop.Token));

        Assert.Equal(StepStatus.Failed, (await steps.ListAsync("a", Ct)).Single(s => s.Step == PipelineSteps.Found).Status);
    }

    private Task StoreToolAsync() => steps.AddAsync("a", new CaptureStep(PipelineSteps.Repos, "Things", "1", StepStatus.Done, null, null,
        JsonSerializer.SerializeToElement(new { tools = new[] { new { name = "alpha", status = "none" } } }), null), Ct);

    [Fact]
    public async Task Found_applies_no_tags()
    {
        await SaveAsync("https://www.youtube.com/watch?v=dQw4w9WgXcQ");
        await StoreToolAsync();
        await steps.AddAsync("a", new CaptureStep(PipelineSteps.Summarise, "s", "1", StepStatus.Done, null, null, null, null), Ct);
        stealAt = nameof(IStepStore.ListAsync);

        await AssertLostThenEndsAsync(Found());

        Assert.Equal(["alpha"], (await items.GetAsync("a", Ct))!.Tags);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_answer_job_writes_nothing(bool tagsApplied)
    {
        await SaveAsync();
        if (tagsApplied)
        {
            // The step has nothing to write then: only the job stores its result.
            await content.SaveAsync("a", Artifacts.Text, "No address.", Ct);
            await steps.AddAsync("a", new CaptureStep(PipelineSteps.Found, "FoundItems", "1", StepStatus.Done, null, null,
                JsonSerializer.SerializeToElement(new { found = Array.Empty<object>(), tagsApplied = true }), null), Ct);
            stealAt = nameof(IStepStore.ListAsync);
        }
        else
        {
            stealAt = nameof(IKnowledgeStore.HoldItemAsync);
        }

        var job = new ThingAnswerJob(items, Tap<IStepStore>(), content, Found(), time);
        await EnqueueAsync(JobKinds.ThingAnswer);

        await Processor(null, job).ProcessNextAsync(Ct);

        Assert.True(stolen);
        Assert.Empty(writes);
    }

    [Fact]
    public async Task The_answer_job_runs_without_a_worker()
    {
        await SaveAsync();
        IKindJob job = new ThingAnswerJob(items, steps, content, Found(), time);

        await job.RunAsync(new ProcessingMessage("a", ProcessingReason.Captured, Kind: JobKinds.ThingAnswer), false, Ct);

        Assert.Single(await steps.ListAsync("a", Ct), s => s.Step == PipelineSteps.Found);
    }

    /// <summary>Every handler that writes into a store of its own calls <see cref="PipelineContext.ConfirmLeaseAsync"/>.</summary>
    [Fact]
    public void Each_handler_with_writes_of_its_own_calls_the_check()
    {
        var handlers = new[] { typeof(IHandler).Assembly, typeof(FoundItems).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsInterface && typeof(IHandler).IsAssignableFrom(t))
            .Select(t => (t.Name, Calls: Calls(t).ToList()))
            .ToList();

        var writers = handlers.Where(h => h.Calls.Any(IsStoreWrite)).ToList();
        var unchecked_ = writers.Where(h => h.Calls.All(m => m.Name != nameof(PipelineContext.ConfirmLeaseAsync))).Select(h => h.Name);

        Assert.Empty(unchecked_);
        Assert.Equal(["EntityConfirm", "FoundItems", "ItemExtracts", "ItemLearnings", "KnowledgeDistil", "ThingsStep"], writers.Select(w => w.Name).Order(StringComparer.Ordinal));
    }

    private static bool IsStoreWrite(MethodBase method) =>
        method.DeclaringType is { IsInterface: true } type && (type.Name.EndsWith("Store", StringComparison.Ordinal) || type.Name.EndsWith("Queue", StringComparison.Ordinal))
        && !new[] { "Get", "List", "Find", "Read", "Latest", "Candidates", "Hold" }.Any(method.Name.StartsWith);

    /// <summary>The methods that the type and its compiler-made nested types (async methods, lambdas) call.</summary>
    private static IEnumerable<MethodBase> Calls(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var codes = typeof(OpCodes).GetFields().Select(f => (OpCode)f.GetValue(null)!).ToDictionary(c => c.Value);
        foreach (var method in type.GetMethods(all))
        {
            var il = method.GetMethodBody()?.GetILAsByteArray() ?? [];
            for (var at = 0; at < il.Length;)
            {
                var code = codes[il[at] == 0xFE ? unchecked((short)(0xFE00 | il[at + 1])) : il[at]];
                at += code.Size;
                if (code.OperandType == OperandType.InlineMethod)
                {
                    yield return method.Module.ResolveMethod(BitConverter.ToInt32(il, at), method.DeclaringType!.GetGenericArguments(), method.GetGenericArguments())!;
                }

                at += code.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                    _ => 4,
                };
            }
        }

        foreach (var call in type.GetNestedTypes(all).SelectMany(Calls))
        {
            yield return call;
        }
    }

    private sealed class Screen(Action read) : IPostReader
    {
        public string Source => PostSources.Screen;

        public bool CanRead(CaptureItem item) => true;

        public async Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct)
        {
            await source.Media(ct);
            read();
            return [new PostBlock(Source, "Dune")];
        }
    }

    private sealed class Download : IPostMediaDownload
    {
        public Task<PostMedia?> DownloadAsync(CaptureItem item, string folder, CancellationToken cancellationToken) =>
            Task.FromResult<PostMedia?>(new PostMedia(Path.Combine(folder, "media.mp4"), []));
    }

    public class Recorder<T> : DispatchProxy where T : class
    {
        private T inner = null!;
        private Action<string> called = null!;

        public static T Wrap(T inner, Action<string> called)
        {
            var proxy = Create<T, Recorder<T>>();
            var self = (Recorder<T>)(object)proxy;
            (self.inner, self.called) = (inner, called);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            called(targetMethod!.Name);
            return targetMethod.Invoke(inner, args);
        }
    }
}
