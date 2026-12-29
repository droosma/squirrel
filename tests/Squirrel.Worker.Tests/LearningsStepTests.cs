using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;
using Xunit.Abstractions;

namespace Squirrel.Tests;

/// <summary>Claude Code for the step learnings: an extract answer per page marker; two learnings are the same when their <c>why</c> is.</summary>
public sealed class LearningCli : IClaudeCli
{
    private readonly Dictionary<string, (string Text, string Why)[]> pages = [];

    public List<string> Stdins { get; } = [];

    public Func<string, ClaudeCliResult?> Override { get; set; } = _ => null;

    public bool Doubt { get; set; }

    public string SecondVerdict { get; set; } = "same";

    public const string Reason = "One is about rules, the other about undo.";

    public List<string> Schemas { get; } = [];

    public List<object> Facts { get; } = [];

    /// <summary>The answer of a call of an extract kind, by its system prompt.</summary>
    public Func<string, ClaudeCliResult> Kind { get; set; } = _ => Success(new { entries = Array.Empty<object>() });

    public List<string> Systems { get; } = [];

    public TimeSpan Delay { get; set; }

    public void Page(string marker, params (string Text, string Why)[] learnings) => pages[marker] = learnings;

    public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var compare = stdin.StartsWith("<<<NEW-", StringComparison.Ordinal);
        var second = compare && Stdins.LastOrDefault()?.StartsWith("<<<NEW-", StringComparison.Ordinal) == true;
        Stdins.Add(stdin);
        Schemas.Add(arguments[arguments.ToList().IndexOf("--json-schema") + 1]);
        Systems.Add(arguments[arguments.ToList().IndexOf("--system-prompt") + 1]);
        await Task.Delay(Delay, cancellationToken);
        if (Schemas[^1].Contains("\"entries\"", StringComparison.Ordinal))
        {
            return Kind(Systems[^1]);
        }

        if (Override(stdin) is { } result)
        {
            return result;
        }

        if (!compare)
        {
            var found = pages.FirstOrDefault(p => stdin.Contains(p.Key, StringComparison.Ordinal)).Value ?? [];
            return Success(new { learnings = found.Select(l => new { text = l.Text, why = l.Why, how = "", quote = "" }), facts = Facts });
        }

        var lists = stdin.Split('\n').Where(l => l.StartsWith('[')).Select(l => JsonSerializer.Deserialize<List<ComparedLearning>>(l, SquirrelJson.Options)!).ToList();
        return Success(new
        {
            pairs = lists[0].Select(n =>
            {
                var same = lists[1].FirstOrDefault(k => k.Why == n.Why);
                var verdict = same is null ? "none" : second ? SecondVerdict : "same";
                return new Dictionary<string, object?> { ["new"] = n.Id, ["known"] = same?.Id, ["verdict"] = verdict, ["doubt"] = same is not null && Doubt, ["reason"] = second && verdict != "same" ? Reason : "" };
            }),
        });
    }

    public static ClaudeCliResult Success(object output) =>
        new(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = output }), "");

    public static ClaudeCliResult Failure(string message, int status) =>
        new(1, JsonSerializer.Serialize(new { type = "result", is_error = true, api_error_status = status, result = message }), "");
}

public partial class LearningsStepTests(ITestOutputHelper log)
{
    private const string ArticleUrl = "https://example.com/gates";
    private const string ReelUrl = "https://www.instagram.com/reel/abc/";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly KnowledgeOwner Me = new("github", "1");

    private sealed class Rig : IDisposable
    {
        private readonly IHost host;

        public Rig(Dictionary<string, string?>? extra = null, Action<IServiceCollection>? services = null)
        {
            var settings = new Dictionary<string, string?> { ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory", ["Knowledge:Owner"] = "github:1" };
            foreach (var (key, value) in extra ?? [])
            {
                settings[key] = value;
            }

            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddSingleton<TimeProvider>(Time);
            builder.Services.AddSquirrelStorage(builder.Configuration);
            builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
            builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(Cli));
            builder.Services.Replace(ServiceDescriptor.Singleton(Warnings.WithoutCall));
            services?.Invoke(builder.Services);
            host = builder.Build();
            Cli.Page("ARTICLE", ("Put rules in code", "gates"));
            Cli.Page("REEL", ("Turn your rules into hard gates", "gates"));
        }

        public ManualTime Time { get; } = new(new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero));

        public LearningCli Cli { get; } = new();

        public T Get<T>() where T : notnull => host.Services.GetRequiredService<T>();

        public ItemLearnings Step => host.Services.GetServices<IHandler>().OfType<ItemLearnings>().Single();

        public ICaptureStore Items => Get<ICaptureStore>();

        public ILearningStore Learnings => Get<ILearningStore>();

        public IKnowledgeStore Knowledge => Get<IKnowledgeStore>();

        public async Task<CaptureItem> SaveAsync(string id, string url, string text, string summary = "A summary.")
        {
            var item = Tests.Items.New(id, url: url) with { Summary = summary, Status = CaptureStatus.Summarised };
            await Items.CreateIfAbsentAsync(item, Ct);
            await Get<IContentStore>().SaveAsync(id, Artifacts.Text, text, Ct);
            await Get<IContentStore>().SaveAsync(id, Artifacts.Title, "A title", Ct);
            return (await Items.GetAsync(id, Ct))!;
        }

        /// <summary>Reprocesses the item from learnings, through the queue, the job processor and the runner.</summary>
        public async Task LearnAsync(string id)
        {
            await Get<IProcessingQueue>().EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Reprocess, PipelineSteps.Learnings, Lane: QueueLanes.Knowledge), Ct);
            Assert.True(await Get<JobProcessor>().ProcessNextAsync(Ct));
        }

        public async Task<CaptureStep> ResultAsync(string id) =>
            (await Get<IStepStore>().LatestStepsAsync([id], PipelineSteps.Learnings, Ct))[id];

        public async Task<IReadOnlyList<Learning>> AllAsync() =>
            (await Learnings.ListAsync(Me, new LearningQuery(LearningSorts.Newest, false, null, null), Ct)).Learnings;

        public async Task<IReadOnlyList<LearningAsk>> AsksAsync(string id) => (await Learnings.GetAsync(Me, id, Ct))!.Asks;

        public void Dispose() => host.Dispose();
    }

    private static int Number(CaptureStep step, string name) => step.Result!.Value.GetProperty(name).GetInt32();

    [Fact]
    public async Task An_article_and_then_a_reel_with_the_same_idea_are_behind_one_learning()
    {
        using var rig = new Rig();
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.SaveAsync("reel", ReelUrl, "REEL");

        await rig.LearnAsync("article");
        await rig.LearnAsync("reel");

        var learning = Assert.Single(await rig.AllAsync());
        Assert.Equal((2, "Put rules in code"), (learning.Links, learning.Text));
        var first = await rig.ResultAsync("article");
        Assert.Equal((1, 0, 0, 1), (Number(first, "learnings"), Number(first, "joined"), Number(first, "asked"), Number(first, "calls")));
        var second = await rig.ResultAsync("reel");
        Assert.Equal((1, 1, 0, 2), (Number(second, "learnings"), Number(second, "joined"), Number(second, "asked"), Number(second, "calls")));
        Assert.True(Number(second, "charsIn") > rig.Cli.Stdins.TakeLast(2).Sum(s => s.Length));
        Assert.True(Number(second, "charsOut") > 0);
        Assert.Equal(CaptureStatus.Summarised, (await rig.Items.GetAsync("reel", Ct))!.Status);
    }

    [Fact]
    public async Task A_second_run_of_an_item_changes_no_id_tick_or_split()
    {
        using var rig = new Rig();
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.SaveAsync("reel", ReelUrl, "REEL");
        await rig.LearnAsync("article");
        await rig.LearnAsync("reel");
        var id = Assert.Single(await rig.AllAsync()).Id;
        await rig.Learnings.SetDoneAsync(Me, id, true, Ct);

        await rig.LearnAsync("reel");
        var again = Assert.Single(await rig.AllAsync());
        Assert.Equal((id, true, 2), (again.Id, again.Done, again.Links));

        var split = (await rig.Learnings.SplitAsync(Me, id, "reel", Ct)).Id!;
        await rig.LearnAsync("reel");
        await rig.LearnAsync("article");

        var after = (await rig.AllAsync()).OrderBy(l => l.Done).ToList();
        Assert.Equal([(split, false, 1), (id, true, 1)], after.Select(l => (l.Id, l.Done, l.Links)));
    }

    [Fact]
    public async Task A_paper_gets_learnings()
    {
        using var rig = new Rig();
        await rig.SaveAsync("paper", "https://arxiv.org/abs/2401.00001", "ARTICLE");

        await rig.LearnAsync("paper");

        Assert.Equal("Put rules in code", Assert.Single(await rig.AllAsync()).Text);
        Assert.Equal(1, Number(await rig.ResultAsync("paper"), "learnings"));
    }

    [Theory]
    [InlineData("same", 1, 0)]
    [InlineData("related", 2, 1)]
    public async Task A_doubtful_pair_gets_a_second_compare_call(string secondVerdict, int learnings, int asked)
    {
        using var rig = new Rig();
        rig.Cli.Doubt = true;
        rig.Cli.SecondVerdict = secondVerdict;
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.SaveAsync("reel", ReelUrl, "REEL");

        await rig.LearnAsync("article");
        await rig.LearnAsync("reel");

        var result = await rig.ResultAsync("reel");
        Assert.Equal((3, asked), (Number(result, "calls"), Number(result, "asked")));
        Assert.Equal(learnings, (await rig.AllAsync()).Count);
        Assert.Equal([LearningPrompt.Compare.Schema, LearningPrompt.Confirm.Schema], rig.Cli.Schemas.TakeLast(2));
        var asks = new List<LearningAsk>();
        foreach (var learning in await rig.AllAsync())
        {
            asks.AddRange(await rig.AsksAsync(learning.Id));
        }

        Assert.Equal(Enumerable.Repeat(LearningCli.Reason, asked * 2), asks.Select(a => a.Differs));
    }

    [Fact]
    public async Task A_found_article_that_arrives_after_its_reel_gives_the_learning_its_words()
    {
        using var rig = new Rig();
        await rig.SaveAsync("reel", ReelUrl, "REEL");
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.LearnAsync("reel");

        await rig.LearnAsync("article");

        Assert.Equal("Put rules in code", Assert.Single(await rig.AllAsync()).Text);
    }

    [Fact]
    public async Task A_repository_gets_no_learnings_and_no_call_and_a_long_text_is_cut()
    {
        using var rig = new Rig();
        var repository = Items.New("repo", url: "https://github.com/acme/tool");
        Assert.DoesNotContain(new HandlerRegistry([rig.Step]).Plan(repository), p => p.Step == PipelineSteps.Learnings);
        await rig.SaveAsync("long", ArticleUrl, new string('x', 200_000));

        await rig.LearnAsync("long");

        var input = Assert.Single(rig.Cli.Stdins);
        Assert.Equal(LearningPrompt.MaxTextChars, input.Count(c => c == 'x'));
        Assert.Empty(await rig.AllAsync());
        Assert.Equal((0, 1), (Number(await rig.ResultAsync("long"), "learnings"), Number(await rig.ResultAsync("long"), "calls")));
    }

    [Theory]
    [InlineData("Claude AI usage limit reached", 429, StepStatus.BlockedQuota)]
    [InlineData("Invalid API key · Please run /login", 401, StepStatus.BlockedAuth)]
    public async Task A_usage_limit_or_login_failure_stores_nothing(string message, int status, string expected)
    {
        using var rig = new Rig();
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.SaveAsync("reel", ReelUrl, "REEL");
        await rig.LearnAsync("article");
        rig.Cli.Override = stdin => stdin.StartsWith("<<<NEW-", StringComparison.Ordinal) ? LearningCli.Failure(message, status) : null;

        await rig.LearnAsync("reel");

        Assert.Equal(expected, (await rig.ResultAsync("reel")).Status);
        Assert.Equal(expected, (await rig.Items.GetAsync("reel", Ct))!.Status);
        Assert.Equal(1, Assert.Single(await rig.AllAsync()).Links);
        if (expected != StepStatus.BlockedQuota)
        {
            return;
        }

        rig.Cli.Override = _ => null;
        rig.Time.Now += TimeSpan.FromHours(2);
        Assert.True(await rig.Get<JobProcessor>().ProcessNextAsync(Ct));

        Assert.Equal(2, Assert.Single(await rig.AllAsync()).Links);
        Assert.Equal(CaptureStatus.Summarised, (await rig.Items.GetAsync("reel", Ct))!.Status);
    }

    [Fact]
    public async Task Another_error_ends_the_step_done_and_keeps_the_earlier_learnings_status_and_summary()
    {
        using var rig = new Rig();
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.LearnAsync("article");
        rig.Cli.Override = _ => LearningCli.Success(new { wrong = 1 });

        await rig.LearnAsync("article");

        var result = await rig.ResultAsync("article");
        Assert.Equal(StepStatus.Done, result.Status);
        Assert.NotEmpty(result.Result!.Value.GetProperty("error").GetString()!);
        Assert.Single(await rig.AllAsync());
        var item = (await rig.Items.GetAsync("article", Ct))!;
        Assert.Equal((CaptureStatus.Summarised, "A summary."), (item.Status, item.Summary));
    }

    [Fact]
    public async Task Two_links_that_arrive_together_see_each_other()
    {
        using var rig = new Rig();
        rig.Cli.Delay = TimeSpan.FromMilliseconds(50);
        var article = await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        var reel = await rig.SaveAsync("reel", ReelUrl, "REEL");
        var step = rig.Step;

        await Task.WhenAll(
            step.RunAsync(new PipelineContext(article) { Text = "ARTICLE" }, Ct),
            step.RunAsync(new PipelineContext(reel) { Text = "REEL" }, Ct));

        Assert.Equal(2, Assert.Single(await rig.AllAsync()).Links);
    }

    [Fact]
    public async Task An_item_deleted_before_the_writes_gets_no_learning_and_no_creator()
    {
        using var rig = new Rig();
        var video = await rig.SaveAsync("video", "https://www.youtube.com/watch?v=dQw4w9WgXcQ", "REEL");
        await rig.Get<IContentStore>().SaveAsync("video", Artifacts.VideoJson, """{"uploader":"Sam Gates"}""", Ct);
        var content = new DeletesAfterRead(rig.Get<IContentStore>(),
            () => rig.Items.DeleteAsync(new OwnerScope(new ItemOwner("github", "1"), IncludeUnowned: true), "video", Ct));
        var step = new ItemLearnings(rig.Cli, rig.Learnings, rig.Knowledge, content, rig.Get<IStepStore>(), Me, new ClaudeOptions(),
            rig.Get<IExtractStore>(), rig.Get<ExtractKinds>(),
            NullLogger<ItemLearnings>.Instance);

        await step.RunAsync(new PipelineContext(video) { Text = "REEL" }, Ct);

        Assert.Empty(await rig.AllAsync());
        Assert.Empty(await rig.Knowledge.FindEntityCandidatesAsync(Me, "Sam", 5, Ct));
    }

    [Fact]
    public async Task A_run_for_an_item_of_a_merged_user_writes_for_the_user_that_it_went_to()
    {
        using var rig = new Rig();
        var from = new ItemOwner("github", "1");
        var into = new ItemOwner("github", "2");
        var article = Tests.Items.New("article", url: ArticleUrl) with { Summary = "A summary.", Status = CaptureStatus.Summarised, Owner = from };
        await rig.Items.CreateIfAbsentAsync(article, Ct);
        foreach (var user in new[] { from, into })
        {
            await rig.Get<IUserStore>().AddAsync(new AppUser(user.Provider, user.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow), Ct);
        }

        Assert.True(await rig.Get<IUserDataStore>().MergeAsync(from, into, Ct));

        await rig.Step.RunAsync(new PipelineContext(article) { Text = "ARTICLE" }, Ct);

        Assert.Single(await rig.Learnings.ListForItemAsync(new KnowledgeOwner("github", "2"), "article", Ct));
    }

    [Fact]
    public async Task A_run_for_an_item_without_an_owner_writes_for_the_user_that_the_instance_owner_went_to()
    {
        using var rig = new Rig();
        var from = new ItemOwner("github", "1");
        var into = new ItemOwner("github", "2");
        var users = rig.Get<IUserStore>();
        foreach (var user in new[] { from, into })
        {
            await users.AddAsync(new AppUser(user.Provider, user.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow), Ct);
        }

        var article = Tests.Items.New("article", url: ArticleUrl) with { Summary = "A summary.", Status = CaptureStatus.Summarised };
        await rig.Items.CreateIfAbsentAsync(article, Ct);
        await rig.Get<IUserDataStore>().MergeAsync(from, into, Ct);
        var step = new ItemLearnings(rig.Cli, rig.Learnings, rig.Knowledge, rig.Get<IContentStore>(), rig.Get<IStepStore>(),
            new FallbackOwner(new OwnerPolicy(from), (IUserLogins)users), new ClaudeOptions(), rig.Get<IExtractStore>(), rig.Get<ExtractKinds>(),
            NullLogger<ItemLearnings>.Instance);

        await step.RunAsync(new PipelineContext(article) { Text = "ARTICLE" }, Ct);

        Assert.Single(await rig.Learnings.ListForItemAsync(new KnowledgeOwner("github", "2"), "article", Ct));
    }

    private sealed class DeletesAfterRead(IContentStore inner, Func<Task> delete) : IContentStore
    {
        public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken) =>
            inner.SaveAsync(itemId, name, text, cancellationToken);

        public async Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken)
        {
            var value = await inner.ReadAsync(itemId, name, cancellationToken);
            await delete();
            return value;
        }
    }

    [Fact]
    public async Task The_creators_are_persons_with_a_created_by_link()
    {
        using var rig = new Rig();
        await rig.SaveAsync("reel1", ReelUrl, "REEL");
        await rig.SaveAsync("reel2", "https://www.instagram.com/reel/def/", "REEL");
        await rig.SaveAsync("video", "https://www.youtube.com/watch?v=dQw4w9WgXcQ", "REEL");
        await rig.SaveAsync("episode", "https://pca.st/episode/abc", "REEL");
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        foreach (var reel in new[] { "reel1", "reel2" })
        {
            await AuthorAsync(rig, reel, "Sam Gates");
        }

        await rig.Get<IContentStore>().SaveAsync("video", Artifacts.VideoJson, """{"uploader":"sam gates"}""", Ct);
        await rig.Get<IContentStore>().SaveAsync("episode", Artifacts.EpisodeJson, """{"show":"The Gate Show"}""", Ct);

        foreach (var id in new[] { "reel1", "reel2", "video", "episode", "article" })
        {
            await rig.LearnAsync(id);
        }

        var sam = await CreatorAsync(rig, "reel1");
        Assert.Equal(("person", "Sam Gates"), (sam!.Type, sam.Name));
        Assert.Equal(sam.Id, (await CreatorAsync(rig, "reel2"))!.Id);
        Assert.Equal(sam.Id, (await CreatorAsync(rig, "video"))!.Id);
        Assert.Equal("The Gate Show", (await CreatorAsync(rig, "episode"))!.Name);
        Assert.Null(await CreatorAsync(rig, "article"));

        await AuthorAsync(rig, "reel1", "Kim Rules");
        await rig.LearnAsync("reel1");
        Assert.Equal("Kim Rules", (await CreatorAsync(rig, "reel1"))!.Name);

        await AuthorAsync(rig, "reel1", " ");
        await rig.LearnAsync("reel1");
        Assert.Equal("Kim Rules", (await CreatorAsync(rig, "reel1"))!.Name);
    }

    private static Task<bool> AuthorAsync(Rig rig, string itemId, string author) =>
        rig.Get<IStepStore>().AddAsync(itemId, new CaptureStep(PipelineSteps.Extract, "InstagramCaption", "2", StepStatus.Done, null, rig.Time.Now.ToString("O"),
            JsonSerializer.SerializeToElement(new { author }), null, Guid.NewGuid().ToString()), Ct);

    private static async Task<KnowledgeEntity?> CreatorAsync(Rig rig, string itemId)
    {
        var node = (await rig.Knowledge.NeighboursAsync(Me, KnowledgeModel.Item, itemId, 1, Ct)).SingleOrDefault(n => n.Type == KnowledgeModel.Entity);
        return node is null ? null : await rig.Knowledge.GetEntityAsync(Me, node.Id, Ct);
    }

    [Fact]
    [Trait("Backend", "Postgres")]
    public async Task An_article_and_a_reel_share_one_learning_in_the_database()
    {
        var connection = await TestServers.NewPostgresDatabaseAsync();
        await using (var db = await TestServers.Contexts(connection).CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        using var rig = new Rig(new() { ["Store:Provider"] = "Postgres", ["Queue:Provider"] = "Postgres", ["Postgres:ConnectionString"] = connection });
        await rig.SaveAsync("article", ArticleUrl, "ARTICLE");
        await rig.SaveAsync("reel", ReelUrl, "REEL");
        await AuthorAsync(rig, "reel", "Sam Gates");

        await rig.LearnAsync("article");
        await rig.LearnAsync("reel");
        var learning = Assert.Single(await rig.AllAsync());
        await rig.LearnAsync("reel");

        Assert.Equal((learning.Id, 2), (Assert.Single(await rig.AllAsync()).Id, learning.Links));
        Assert.Equal("Sam Gates", (await CreatorAsync(rig, "reel"))!.Name);
        foreach (var id in new[] { "article", "reel" })
        {
            var result = await rig.ResultAsync(id);
            log.WriteLine($"{id}: {result.Step} {result.Handler} v{result.Version} {result.Status} {result.Result}");
        }

        log.WriteLine($"learning: \"{learning.Text}\" links {learning.Links}");
    }
}
