using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Adapters.Tests;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>
/// A new version of every step with a prompt keeps each choice of the user: the real web host and worker on one Postgres database, version 1 of
/// the answers, the choice, then a run from <c>summarise</c>, and from each step that the backfill goes back to, with other answers. Claude Code, the page fetch and the network steps are fakes.
/// </summary>
[Trait("Backend", "Postgres")]
[Collection("Rerun")]
public partial class RerunTests : IAsyncLifetime, IDisposable
{
    private readonly TempFolder keys = new("rerun");
    /// <summary>The step that version 2 runs from.</summary>
    protected virtual string FromStep => PipelineSteps.Summarise;

    protected virtual void Configure(IServiceCollection services)
    {
    }

    /// <summary>True when the run from <see cref="FromStep"/> reaches <c>distil</c>, which also renews research and applies the automatic tags.</summary>
    private bool ReachesDistil => FromStep is PipelineSteps.Summarise or PipelineSteps.Distil;

    private bool RunsLearnings => FromStep != PipelineSteps.Extracts;

    private string CountedStep => FromStep == PipelineSteps.Extracts ? PipelineSteps.Extracts : PipelineSteps.Learnings;

    private const string Me = "github:42";
    private const string ReelOne = "https://www.instagram.com/reel/one1/";
    private const string ReelTwo = "https://www.instagram.com/reel/two2/";
    private const string ArticleUrl = "https://example.com/gates";
    private const string Rules = "Put rules in code";
    private const string Reviews = "Let a fresh reader review each change";
    private static readonly KnowledgeOwner Owner = new("github", "42");
    private static readonly TimeSpan Limit = TestWait.Hang;

    private readonly FakeClaude claude = new();
    private readonly FakeMicrosoft cloud = new();
    private string connectionString = null!;
    private WebHostFactory factory = null!;
    private HttpClient client = null!;
    private IHost worker = null!;

    public async Task InitializeAsync()
    {
        connectionString = await TestServers.NewPostgresDatabaseAsync();
        await using (var db = await TestServers.Contexts(connectionString).CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        factory = new WebHostFactory("Development", true,
            ("Store:Provider", "Postgres"), ("Queue:Provider", "Postgres"), ("Postgres:ConnectionString", connectionString), ("Auth:AllowedUsers", Me));
        client = factory.Client();
        worker = await StartWorkerAsync();
    }

    // xUnit calls this also when InitializeAsync fails, and then does not call DisposeAsync (#1283).
    public void Dispose() => keys.Dispose();

    public async Task DisposeAsync()
    {
        await worker.StopAsync();
        worker.Dispose();
        factory.Dispose();
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        Npgsql.NpgsqlConnection.ClearPool(connection);
    }

    private sealed partial class FakeClaude : IClaudeCli
    {
        public string Summary { get; set; } = "Summary of version 1.";

        public string Title { get; set; } = "Gates";

        public string[] Tags { get; set; } = ["ai"];

        public string[] Topics { get; set; } = [];

        public string[] Tools { get; set; } = [];

        public string[] Articles { get; set; } = [];

        public string Finding { get; set; } = "Finding of version 1";

        public string ModelQuestion { get; set; } = "Question of version 1?";

        public ConcurrentDictionary<string, string[]> Learnings { get; } = new();

        public ConcurrentDictionary<string, string> Same { get; } = new();

        public Func<Task>? DuringRun { get; set; }

        public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (DuringRun is { } during)
            {
                DuringRun = null;
                await during();
            }

            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            var ids = SourceId().Matches(stdin).Select(m => m.Groups[1].Value).ToArray();
            object output;
            if (schema.Contains("\"openQuestions\""))
            {
                output = new
                {
                    answer = "Gates work [1].",
                    citations = ids.Take(1),
                    findings = new[] { new { text = $"{Finding} [1].", citations = ids.Take(1), kind = "one-source" } },
                    openQuestions = new[] { ModelQuestion },
                    answeredQuestions = Array.Empty<string>(),
                };
            }
            else if (schema.Contains("\"answered\""))
            {
                output = new { answer = "Keep the gate small [1].", citations = ids.Take(1), answered = true, kind = "one-source" };
            }
            else if (schema.Contains("\"pairs\""))
            {
                var lists = stdin.Split('\n').Where(l => l.StartsWith('[')).Select(l => JsonSerializer.Deserialize<List<ComparedLearning>>(l, SquirrelJson.Options)!).ToList();
                output = new
                {
                    pairs = lists[0].Select(n =>
                    {
                        var known = lists[1].FirstOrDefault(k => k.Text == Same.GetValueOrDefault(n.Text, n.Text));
                        return new Dictionary<string, object?> { ["new"] = n.Id, ["known"] = known?.Id, ["verdict"] = known is null ? "none" : "same", ["doubt"] = false, ["reason"] = "" };
                    }),
                };
            }
            else if (schema.Contains("\"learnings\""))
            {
                var found = Learnings.FirstOrDefault(p => stdin.Contains(p.Key, StringComparison.Ordinal)).Value ?? [];
                output = new { learnings = found.Select(text => new { text, why = "Because.", how = "", quote = "" }), facts = Array.Empty<object>() };
            }
            else if (schema.Contains("\"resolutions\""))
            {
                output = new { resolutions = Array.Empty<object>() };
            }
            else if (schema.Contains("\"topics\""))
            {
                output = new
                {
                    topics = Topics.Select(name => new { name, fromNote = false }),
                    entities = Array.Empty<object>(),
                    tools = Tools.Select(name => new { name, hint = (string?)null }),
                    claims = Array.Empty<object>(),
                    questions = Array.Empty<string>(),
                };
            }
            else if (schema.Contains("\"entries\""))
            {
                output = new { entries = new[] { new { text = "Take care.", detail = "", quote = "" } } };
            }
            else if (schema.Contains("\"searches\""))
            {
                output = new { searches = Array.Empty<string>() };
            }
            else
            {
                output = new { summary = Summary, title = Title, tags = Tags };
            }

            return LearningCli.Success(output);
        }

        [GeneratedRegex("\\{\"id\":\"([^\"]+)\",\"title\":")]
        private static partial Regex SourceId();
    }

    private static FetchedPage Page(CaptureItem item)
    {
        var html = item.Url switch
        {
            ReelOne => Reel("sam_tools", "REEL-ONE: important rules should be hard gates in the code of each project that you keep."),
            ReelTwo => Reel("kim_codes", "REEL-TWO: never trust a prompt with a rule, let the code of your project enforce it for you."),
            _ => ReadabilityExtractTests.Article(ReadabilityExtractTests.ArticleText),
        };
        return new FetchedPage(new Uri(item.Url), "text/html", html);
    }

    private static string Reel(string account, string caption) =>
        $"<html><head><meta property=\"og:title\" content=\"{account} on Instagram: &quot;{caption}&quot;\"></head><body></body></html>";

    private static string Repository(string tool) => $"https://github.com/acme/{tool.ToLowerInvariant()}";

    private async Task<IHost> StartWorkerAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        var settingsKey = keys.At("settings.key");
        await File.WriteAllBytesAsync(settingsKey, new byte[32]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "Postgres",
            ["Queue:Provider"] = "Postgres",
            ["Postgres:ConnectionString"] = connectionString,
            ["Worker:PollInterval"] = "00:00:00.050",
            ["Media:Enabled"] = "false",
            ["Auth:Owner"] = Me,
            ["Knowledge:Owner"] = Me,
            ["Settings:KeyFile"] = settingsKey,
            ["OneDrive:ClientId"] = "client",
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(claude));
        builder.Services.AddKeyedSingleton<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey, cloud);
        var fakes = new[]
        {
            Fake(PipelineSteps.Fetch, c =>
            {
                c.Page = Page(c.Item);
                return StepOutcome.Done([]);
            }),
            ServiceDescriptor.Singleton<IHandler>(sp => sp.GetRequiredService<InstagramCaptionExtract>()),
            Fake(PipelineSteps.Links, _ => StepOutcome.Done([])),
            Fake(PipelineSteps.Follow, _ => StepOutcome.Done([])),
            ServiceDescriptor.Singleton<IHandler>(sp => new FakeThings(sp.GetRequiredService<IStepStore>(), claude)),
            Fake(PipelineSteps.Confirm, _ => StepOutcome.Done([])),
        };
        foreach (var fake in fakes.Reverse())
        {
            builder.Services.Insert(0, fake);
        }

        Configure(builder.Services);
        var host = builder.Build();
        await host.StartAsync();
        return host;

        static ServiceDescriptor Fake(string step, Func<PipelineContext, StepOutcome> run) =>
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(step, "Fake" + step, run));
    }

    private sealed class FakeThings(IStepStore steps, FakeClaude claude) : IHandler
    {
        public string Step => PipelineSteps.Things;

        public string Name => "FakeThings";

        public string Version => "1";

        public bool CanHandle(CaptureItem item) => true;

        public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
        {
            var result = new JsonObject
            {
                ["tools"] = new JsonArray([.. (context.Item.SourceType == SourceTypes.Instagram ? claude.Tools : [])
                    .Select(t => new JsonObject { ["name"] = t, ["status"] = ToolStatus.Confirmed, ["url"] = Repository(t) })]),
            };
            await steps.AddAsync(context.Item.Id,
                new CaptureStep(PipelineSteps.Repos, Name, Version, StepStatus.Done, null, null, JsonSerializer.SerializeToElement(result), null), cancellationToken);
            var tools = (context.Item.SourceType == SourceTypes.Instagram ? claude.Tools : [])
                .Select(t => new JsonObject { ["kind"] = "tool", ["name"] = t, ["status"] = ToolStatus.Confirmed, ["url"] = Repository(t) });
            var articles = claude.Articles
                .Select(url => new JsonObject { ["kind"] = "article", ["name"] = "An article", ["status"] = ToolStatus.Confirmed, ["url"] = url });
            return StepOutcome.Done(new JsonObject { ["things"] = new JsonArray([.. tools.Concat(articles)]) });
        }
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(WebHostFactory.TestUserHeader, Me);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private async Task<JsonElement> ChangeAsync(HttpMethod method, string path, object? body = null)
    {
        var (status, answer) = await SendAsync(method, path, body);
        Assert.True((int)status < 300, $"{method} {path}: {status} {answer}");
        return answer;
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private async Task<JsonElement> UntilAsync(string path, Func<JsonElement, bool> done)
    {
        var end = DateTime.UtcNow + Limit;
        while (true)
        {
            var body = await GetAsync(path);
            if (done(body))
            {
                return body;
            }

            Assert.True(DateTime.UtcNow < end, $"{path} did not reach the expected state: {body}");
            await Task.Delay(50);
        }
    }

    private static string? Text(JsonElement value, string name) => value.GetProperty(name).GetString();

    private static int Number(JsonElement value, string name) => value.GetProperty(name).GetInt32();

    private static JsonElement[] All(JsonElement value, string name) => [.. value.GetProperty(name).EnumerateArray()];

    private static string[] Strings(JsonElement value, string name) => [.. All(value, name).Select(v => v.GetString()!)];

    private async Task<int> LearningRunsAsync(string itemId) =>
        (await worker.Services.GetRequiredService<IStepStore>().ListAsync(itemId, CancellationToken.None))
            .Count(s => s.Step == CountedStep && s.Status == StepStatus.Done);

    private async Task UntilRunAsync(string itemId, int runs)
    {
        var queue = worker.Services.GetRequiredService<IProcessingQueue>();
        var end = DateTime.UtcNow + Limit;
        while (await LearningRunsAsync(itemId) < runs || !await queue.IsEmptyAsync([null, QueueLanes.Media, QueueLanes.Knowledge], CancellationToken.None))
        {
            Assert.True(DateTime.UtcNow < end, $"{itemId} did not finish run {runs}.");
            await Task.Delay(50);
        }
    }

    private async Task<string> SaveAsync(string url)
    {
        var id = Guid.NewGuid().ToString();
        await ChangeAsync(HttpMethod.Post, "/api/captures", new { schemaVersion = 2, id, url, capturedAt = "2026-12-20T10:00:00.000Z", client = "test/1" });
        await UntilRunAsync(id, 1);
        return id;
    }

    private async Task RunVersionTwoAsync(params string[] itemIds)
    {
        claude.Summary = "Summary of version 2.";
        foreach (var id in itemIds)
        {
            var runs = await LearningRunsAsync(id);
            if (FromStep == PipelineSteps.Extracts)
            {
                // The API takes no `extracts`: only the backfill starts a run there, with this message.
                await worker.Services.GetRequiredService<IProcessingQueue>().EnqueueAsync(
                    new ProcessingMessage(id, ProcessingReason.Reprocess, FromStep, Lane: QueueLanes.Knowledge), CancellationToken.None);
            }
            else
            {
                await ChangeAsync(HttpMethod.Post, $"/api/captures/{id}/reprocess", new { fromStep = FromStep });
            }

            await UntilRunAsync(id, runs + 1);
            Assert.Equal(FromStep == PipelineSteps.Summarise ? "Summary of version 2." : "Summary of version 1.",
                Text(await GetAsync($"/api/captures/{id}"), "summary"));
        }
    }

    private async Task<JsonElement[]> LearningsAsync() => All(await GetAsync("/api/learnings"), "learnings");

    private async Task<string> LearningIdAsync(string text) => Text(Assert.Single(await LearningsAsync(), l => Text(l, "text") == text), "id")!;

    private async Task<string[]> SourcesAsync(string learningId) =>
        [.. All(await GetAsync($"/api/learnings/{learningId}"), "sources").Select(s => Text(s, "itemId")!).Order()];

    private async Task<string[]> ItemLearningIdsAsync(string itemId) =>
        [.. All(await GetAsync($"/api/captures/{itemId}"), "learnings").Select(l => Text(l, "id")!)];

    private async Task<JsonElement[]> ItemsAsync(string query = "") => All(await GetAsync($"/api/captures{query}"), "items");

    private async Task<string> FoundAsync(string url) => Text(Assert.Single(await ItemsAsync(), i => Text(i, "url") == url), "id")!;

    [Fact]
    public async Task A_tick_stays_on_a_learning_that_version_2_words_in_another_way()
    {
        claude.Learnings["REEL-ONE"] = [Rules];
        var reel = await SaveAsync(ReelOne);
        var id = await LearningIdAsync(Rules);
        await ChangeAsync(HttpMethod.Patch, $"/api/learnings/{id}", new { done = true });

        claude.Learnings["REEL-ONE"] = ["Let code enforce the rules"];
        claude.Same["Let code enforce the rules"] = Rules;
        await RunVersionTwoAsync(reel);

        var learning = Assert.Single(await LearningsAsync());
        Assert.Equal((id, RunsLearnings ? "Let code enforce the rules" : Rules, true), (Text(learning, "id"), Text(learning, "text"), learning.GetProperty("done").GetBoolean()));
    }

    [Fact]
    public async Task Version_2_that_gives_nothing_takes_the_open_learnings_and_keeps_the_ticked_one_without_a_link()
    {
        claude.Learnings["REEL-ONE"] = [Rules, Reviews];
        var reel = await SaveAsync(ReelOne);
        var id = await LearningIdAsync(Rules);
        await ChangeAsync(HttpMethod.Patch, $"/api/learnings/{id}", new { done = true });

        claude.Learnings["REEL-ONE"] = [];
        await RunVersionTwoAsync(reel);

        if (!RunsLearnings)
        {
            Assert.Equal(2, (await LearningsAsync()).Length);
            Assert.Equal([reel], await SourcesAsync(id));
            return;
        }

        var learning = Assert.Single(await LearningsAsync());
        Assert.Equal((id, Rules, true, 0, 0),
            (Text(learning, "id"), Text(learning, "text"), learning.GetProperty("done").GetBoolean(), Number(learning, "links"), Number(learning, "sources")));
        Assert.Empty(await SourcesAsync(id));
        Assert.Empty(await ItemLearningIdsAsync(reel));
    }

    [Fact]
    public async Task A_split_stays_split_when_version_2_says_that_the_two_are_the_same()
    {
        claude.Learnings["REEL-ONE"] = [Rules];
        claude.Learnings["REEL-TWO"] = ["Put your rules in code"];
        claude.Same["Put your rules in code"] = Rules;
        var one = await SaveAsync(ReelOne);
        var two = await SaveAsync(ReelTwo);
        var id = await LearningIdAsync(Rules);
        Assert.Equal(new[] { one, two }.Order(), await SourcesAsync(id));
        var apart = Text(await ChangeAsync(HttpMethod.Post, $"/api/learnings/{id}/split", new { itemId = two }), "id")!;

        claude.Learnings["REEL-TWO"] = ["Rules belong in code"];
        claude.Same["Rules belong in code"] = Rules;
        await RunVersionTwoAsync(one, two);

        Assert.Equal([one], await SourcesAsync(id));
        Assert.Equal([two], await SourcesAsync(apart));
    }

    [Fact]
    public async Task A_different_pair_stays_apart_when_version_2_says_that_the_two_are_the_same()
    {
        claude.Learnings["REEL-ONE"] = [Rules];
        claude.Learnings["REEL-TWO"] = [Reviews];
        var one = await SaveAsync(ReelOne);
        var two = await SaveAsync(ReelTwo);
        var rules = await LearningIdAsync(Rules);
        var reviews = await LearningIdAsync(Reviews);
        await ChangeAsync(HttpMethod.Post, $"/api/learnings/{rules}/answer", new { otherId = reviews, same = false });

        claude.Learnings["REEL-TWO"] = ["Enforce rules with code"];
        claude.Same["Enforce rules with code"] = Rules;
        await RunVersionTwoAsync(two);

        Assert.Equal([one], await SourcesAsync(rules));
        Assert.Equal([two], await SourcesAsync(reviews));
    }

    [Fact]
    public async Task Own_tags_stay_when_version_2_is_the_first_to_add_tags()
    {
        claude.Tags = [];
        var reel = await SaveAsync(ReelOne);
        Assert.Empty(Strings(await GetAsync($"/api/captures/{reel}"), "tags"));
        await ChangeAsync(HttpMethod.Patch, $"/api/captures/{reel}", new { tags = new[] { "mine" } });

        claude.Tags = ["ai"];
        claude.Tools = ["Gatekeeper"];
        await RunVersionTwoAsync(reel);

        // Only a new summary brings new subject tags; the tool tags come from a run that reaches found.
        string[] expected = FromStep switch
        {
            PipelineSteps.Summarise => ["mine", "gatekeeper", "ai"],
            PipelineSteps.Distil => ["mine", "gatekeeper"],
            _ => ["mine"],
        };
        Assert.Equal(expected, Strings(await GetAsync($"/api/captures/{reel}"), "tags"));
    }

    [Fact]
    public async Task A_removed_tag_stays_removed()
    {
        claude.Tools = ["Gatekeeper"];
        var reel = await SaveAsync(ReelOne);
        Assert.Equal(["gatekeeper", "ai"], Strings(await GetAsync($"/api/captures/{reel}"), "tags"));
        await ChangeAsync(HttpMethod.Patch, $"/api/captures/{reel}", new { tags = new[] { "ai" } });

        claude.Tags = ["ai", "gates"];
        await RunVersionTwoAsync(reel);

        Assert.Equal(["ai"], Strings(await GetAsync($"/api/captures/{reel}"), "tags"));
    }

    [Fact]
    public async Task A_note_that_the_user_writes_while_version_2_runs_stays()
    {
        var reel = await SaveAsync(ReelOne);
        await ChangeAsync(HttpMethod.Patch, $"/api/captures/{reel}", new { note = "Before the run." });

        claude.DuringRun = () => ChangeAsync(HttpMethod.Patch, $"/api/captures/{reel}", new { note = "Written during the run." });
        await RunVersionTwoAsync(reel);

        Assert.Equal("Written during the run.", Text(await GetAsync($"/api/captures/{reel}"), "note"));
    }

    [Fact]
    public async Task A_deleted_found_item_is_not_made_again()
    {
        claude.Tools = ["Gatekeeper"];
        claude.Articles = [ArticleUrl];
        var reel = await SaveAsync(ReelOne);
        foreach (var url in new[] { Repository("Gatekeeper"), ArticleUrl })
        {
            await ChangeAsync(HttpMethod.Delete, $"/api/captures/{await FoundAsync(url)}");
        }

        await RunVersionTwoAsync(reel);

        Assert.Equal([reel], (await ItemsAsync()).Select(i => Text(i, "id")));
    }

    [Fact]
    public async Task Archived_items_stay_archived_and_version_2_makes_no_second_one()
    {
        var reel = await SaveAsync(ReelOne);
        var article = await SaveAsync(ArticleUrl);
        foreach (var id in new[] { reel, article })
        {
            await ChangeAsync(HttpMethod.Patch, $"/api/captures/{id}", new { archived = true });
        }

        claude.Articles = [ArticleUrl];
        await RunVersionTwoAsync(reel, article);

        Assert.Empty(await ItemsAsync());
        Assert.Equal(new[] { reel, article }.Order(), (await ItemsAsync("?archived=true")).Select(i => Text(i, "id")!).Order());
    }

    [Fact]
    public async Task The_reading_queue_keeps_what_is_queued_and_what_is_done()
    {
        claude.Tools = ["Gatekeeper"];
        var done = await SaveAsync(ReelOne);
        var queued = await SaveAsync(ReelTwo);
        await ChangeAsync(HttpMethod.Post, $"/api/captures/{done}/done");

        claude.Articles = [ArticleUrl];
        await RunVersionTwoAsync(done, queued);

        Assert.Equal([queued], All(await GetAsync("/api/queue"), "items").Select(i => Text(i, "id")));
    }

    [Fact]
    public async Task Active_and_archived_topics_stay_as_they_are()
    {
        claude.Topics = ["agent gate", "release"];
        var reel = await SaveAsync(ReelOne);
        var knowledge = worker.Services.GetRequiredService<IKnowledgeStore>();
        var topics = await knowledge.ListTopicsAsync(Owner, null, CancellationToken.None);
        await knowledge.SetTopicStateAsync(Owner, topics.Single(t => t.Topic.Name == "agent-gate").Topic.Id, "active", CancellationToken.None);
        await knowledge.SetTopicStateAsync(Owner, topics.Single(t => t.Topic.Name == "release").Topic.Id, "archived", CancellationToken.None);

        claude.Topics = ["Agent Gates", "Releases"];
        await RunVersionTwoAsync(reel);

        var after = await knowledge.ListTopicsAsync(Owner, null, CancellationToken.None);
        Assert.Equal([("agent-gate", "active"), ("release", "archived")], after.Select(t => (t.Topic.Name, t.Topic.State)));
    }

    private async Task<Dictionary<string, (string Name, string Id, string Text)>> NotesAsync()
    {
        var owner = new ItemOwner(Owner.Provider, Owner.UserId);
        var vault = worker.Services.GetRequiredService<IVaultStore>();
        var queue = worker.Services.GetRequiredService<IProcessingQueue>();
        await queue.EnqueueAsync(JobKinds.VaultSyncMessage(owner), CancellationToken.None);
        var end = DateTime.UtcNow + Limit;
        while (!await queue.IsEmptyAsync([QueueLanes.Knowledge], CancellationToken.None))
        {
            Assert.True(DateTime.UtcNow < end, "The notes were not written.");
            await Task.Delay(50);
        }

        var connection = (await vault.GetConnectionAsync(owner, CancellationToken.None))!;
        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        var rows = await vault.ListNotesAsync(owner, connection.AccountId, CancellationToken.None);
        return rows.Where(r => r.Node.Type is VaultNodes.Link or VaultNodes.Learning or VaultNodes.Topic)
            .ToDictionary(r => r.Node.Type, r =>
            {
                var file = Assert.Single(cloud.Entries, e => e.Id == r.ItemId);
                Assert.Equal($"{r.Name}.md", file.Name);
                return (r.Name, file.Id, Encoding.UTF8.GetString(file.Content));
            });
    }

    [Fact]
    public async Task Notes_keep_their_name_and_id_when_version_2_words_the_title_the_learning_and_the_topic_in_another_way()
    {
        const string NewRules = "Let code enforce the rules";
        Assert.True(await worker.Services.GetRequiredService<IVaultStore>().SignInAsync(new ItemOwner(Owner.Provider, Owner.UserId),
            "tenant:42", "name", cloud.NewRefreshToken(), DateTimeOffset.UtcNow, CancellationToken.None));
        claude.Learnings["REEL-ONE"] = [Rules];
        claude.Topics = ["agent gate"];
        await SaveAsync(ReelOne);
        var before = await NotesAsync();
        Assert.Equal(("Gates", Rules, "agent-gate"),
            (before[VaultNodes.Link].Name, before[VaultNodes.Learning].Name, before[VaultNodes.Topic].Name));

        claude.Title = "Code holds the gate";
        claude.Learnings["REEL-ONE"] = [NewRules];
        claude.Same[NewRules] = Rules;
        claude.Topics = ["Agent Gates"];
        await RunVersionTwoAsync((await ItemsAsync()).Select(i => Text(i, "id")!).ToArray());
        var after = await NotesAsync();

        Assert.Equal(before.ToDictionary(n => n.Key, n => (n.Value.Name, n.Value.Id)), after.ToDictionary(n => n.Key, n => (n.Value.Name, n.Value.Id)));
        Assert.Contains($"[[{Rules}]]", after[VaultNodes.Link].Text);
        // Only a new summary words the title in another way, and only a run that reaches learnings words the learning.
        Assert.Contains(FromStep == PipelineSteps.Summarise ? "\naliases: [\"Code holds the gate\"]\n" : "\naliases: []\n", after[VaultNodes.Link].Text);
        Assert.Contains(RunsLearnings ? $"\naliases: [\"{NewRules}\"]\n" : "\naliases: []\n", after[VaultNodes.Learning].Text);
        Assert.Contains("\naliases: []\n", after[VaultNodes.Topic].Text);
    }

    private async Task<(string Reel, string Path)> ResearchAsync()
    {
        claude.Topics = ["gates"];
        var reel = await SaveAsync(ReelOne);
        var topic = Text(Assert.Single(All(await GetAsync("/api/topics"), "topics")), "id");
        var created = await ChangeAsync(HttpMethod.Post, "/api/research", new { question = "How do gates work?", topicId = topic });
        var path = $"/api/research/{Text(created, "id")}";
        await UntilAsync(path, b => Text(b, "status") == "ready");
        return (reel, path);
    }

    private async Task<JsonElement> RenewedAsync(string reel, string path)
    {
        claude.Finding = "Finding of version 2";
        claude.ModelQuestion = "Question of version 2?";
        await RunVersionTwoAsync(reel);
        if (!ReachesDistil)
        {
            return await GetAsync(path);
        }

        return await UntilAsync(path, b => All(b, "findings").Any(f => Text(f, "text")!.StartsWith("Finding of version 2", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_kept_finding_stays_when_the_research_runs_again()
    {
        var (reel, path) = await ResearchAsync();
        await ChangeAsync(HttpMethod.Post, $"{path}/messages", new { question = "What do I do first?" });
        var messages = await UntilAsync($"{path}/messages", b => All(b, "messages").Any(m => Text(m, "status") == "answered"));
        await ChangeAsync(HttpMethod.Post, $"{path}/messages/{Text(Assert.Single(All(messages, "messages")), "id")}/keep");

        var research = await RenewedAsync(reel, path);

        var findings = All(research, "findings").Select(f => Text(f, "text")!).ToArray();
        Assert.Contains(findings, f => f.StartsWith("Keep the gate small", StringComparison.Ordinal));
        Assert.Equal(ReachesDistil, !findings.Any(f => f.StartsWith("Finding of version 1", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_question_of_the_user_stays_when_the_research_runs_again()
    {
        var (reel, path) = await ResearchAsync();
        await ChangeAsync(HttpMethod.Post, $"{path}/questions", new { text = "Does it work for a small team?" });

        var research = await RenewedAsync(reel, path);

        Assert.Equal(["Does it work for a small team?", ReachesDistil ? "Question of version 2?" : "Question of version 1?"],
            All(research, "questions").Select(q => Text(q, "text")).Order());
    }
}

/// <summary>The same choices stay when the backfill runs an item from <c>distil</c>.</summary>
[Trait("Backend", "Postgres")]
[Collection("Rerun")]
public sealed class RerunFromDistilTests : RerunTests
{
    protected override string FromStep => PipelineSteps.Distil;
}

/// <summary>The same choices stay when the backfill runs an item from <c>learnings</c>.</summary>
[Trait("Backend", "Postgres")]
[Collection("Rerun")]
public sealed class RerunFromLearningsTests : RerunTests
{
    protected override string FromStep => PipelineSteps.Learnings;
}

/// <summary>The same choices stay when the backfill runs an item from <c>extracts</c>, which a kind with its own prompt file has.</summary>
[Trait("Backend", "Postgres")]
[Collection("Rerun")]
public sealed class RerunFromExtractsTests : RerunTests
{
    protected override string FromStep => PipelineSteps.Extracts;

    protected override void Configure(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton(Warnings.Kinds()));
        services.Replace(ServiceDescriptor.Singleton(Warnings.Prompts()));
    }
}
