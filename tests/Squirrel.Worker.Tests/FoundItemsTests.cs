using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class FoundItemsTests
{
    private const string Reel = "https://www.instagram.com/reel/abc/";
    private const string Repo = "https://github.com/RinDig/icm-architect";
    private const string Video = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly ItemOwner Mine = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly ManualTime time = new(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore items = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryProcessingQueue queue;
    private readonly FoundOptions options = new();
    private readonly InMemoryReadingQueueStore readingQueue;
    private readonly FoundItems step;
    private int runs;

    public FoundItemsTests()
    {
        knowledge = new InMemoryKnowledgeStore(items);
        queue = new InMemoryProcessingQueue(time);
        readingQueue = new InMemoryReadingQueueStore(items, knowledge, time);
        step = new FoundItems(items, items, items, queue, knowledge, Me, options, time, NullLogger<FoundItems>.Instance, TestKinds.All);
    }

    private sealed record Found(string Url, string? ItemId, string? Name, bool Created, string? Skipped);

    private async Task<CaptureItem> SaveAsync(string id, string url, ItemOwner? owner = null)
    {
        var item = Items.New(id, url: url) with { Owner = owner ?? Mine };
        await items.CreateIfAbsentAsync(item, Ct);
        return (await items.GetAsync(id, Ct))!;
    }

    private async Task StoreStepAsync(string itemId, string name, JsonObject result) =>
        await items.AddAsync(itemId, new CaptureStep(name, name, "1", StepStatus.Done, null, null, JsonSerializer.SerializeToElement(result), null, $"run{runs++}"), Ct);

    private Task ToolsAsync(string itemId, params (string Name, string Status, string? Url)[] tools) =>
        StoreStepAsync(itemId, PipelineSteps.Repos, new JsonObject
        {
            ["tools"] = new JsonArray([.. tools.Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["status"] = t.Status, ["url"] = t.Url })]),
        });

    /// <summary>Runs the step and stores its result, as the runner does.</summary>
    private async Task<List<Found>> RunAsync(CaptureItem item, string text = "A post.")
    {
        var outcome = await step.RunAsync(new PipelineContext(item) { Text = text }, Ct);
        Assert.Equal(StepStatus.Done, outcome.Status);
        await StoreStepAsync(item.Id, PipelineSteps.Found, outcome.Result!);
        return outcome.Result!["found"].Deserialize<List<Found>>(SquirrelJson.Options)!;
    }

    private async Task<List<ProcessingMessage>> JobsAsync()
    {
        var jobs = new List<ProcessingMessage>();
        foreach (var lane in new[] { null, QueueLanes.Media, QueueLanes.Knowledge })
        {
            while (await queue.ClaimAsync(TimeSpan.FromHours(1), lane, Ct) is { } job)
            {
                jobs.Add(job.Message);
            }
        }

        return jobs;
    }

    private async Task<IReadOnlyList<ItemEdge>> EdgesAsync(params string[] ids) => await knowledge.ListItemEdgesAsync(Me, ids, Ct);

    private async Task<int> CountAsync() => (await items.ListAsync(new CaptureQuery([], [], null, CaptureQuery.MaxPageSize), Ct)).Items.Count;

    /// <summary>Marking done is true only for an unread entry, so false for each id says that the queue has none.</summary>
    private async Task AssertNotInReadingQueueAsync(IEnumerable<Found> found)
    {
        foreach (var entry in found)
        {
            Assert.False(await readingQueue.MarkDoneAsync(Mine, entry.ItemId!, Ct));
        }
    }

    [Fact]
    public async Task A_reel_with_a_video_and_a_confirmed_repository_makes_two_items_edges_and_jobs_and_a_second_run_makes_nothing()
    {
        var reel = await SaveAsync("reel", Reel);
        await ToolsAsync("reel", ("icm", ToolStatus.Confirmed, Repo), ("other", ToolStatus.Guess, "https://github.com/a/guess"));

        var found = await RunAsync(reel, "Watch https://youtu.be/dQw4w9WgXcQ.");

        Assert.Equal([(Repo, "icm", true), (Video, null, true)], found.Select(f => (f.Url, f.Name, f.Created)));
        await AssertNotInReadingQueueAsync(found);
        var repo = (await items.GetAsync(found[0].ItemId!, Ct))!;
        Assert.Equal((Repo, FoundItems.Client, SourceTypes.GitHub, CaptureStatus.Captured, (string?)null, Mine),
            (repo.Url, repo.Client, repo.SourceType, repo.Status, repo.Note, repo.Owner!));
        Assert.Equal(found.Select(f => ("reel", f.ItemId!)), (await EdgesAsync("reel")).Select(e => (e.FromId, e.ToId)));
        Assert.Equal([(found[0].ItemId!, (string?)null), (found[1].ItemId!, QueueLanes.Media)], (await JobsAsync()).Select(j => (j.ItemId, j.Lane)));

        var again = await RunAsync(reel, "Watch https://youtu.be/dQw4w9WgXcQ.");

        Assert.Equal(found.Select(f => (f.ItemId, false, (string?)null)), again.Select(f => (f.ItemId, f.Created, f.Skipped)));
        await AssertNotInReadingQueueAsync(again);
        Assert.Equal(3, await CountAsync());
        Assert.Equal(2, (await EdgesAsync("reel")).Count);
        // The two jobs of the first run are still leased, so a claim returns only a new one.
        Assert.Empty(await JobsAsync());
    }

    [Fact]
    public async Task The_video_whose_description_names_the_same_repository_only_adds_an_edge()
    {
        var reel = await SaveAsync("reel", Reel);
        var made = await RunAsync(reel, $"{Video} and {Repo}");
        await JobsAsync();
        var video = (await items.GetAsync(made.Single(f => f.Url == Video).ItemId!, Ct))!;
        await items.SaveAsync(video.Id, Artifacts.VideoJson, JsonSerializer.Serialize(new { description = $"Code: {Repo}. More: https://youtu.be/aaaaaaaaaaa" }), Ct);

        var found = Assert.Single(await RunAsync(video, "Transcript that says github.com/not/described."));

        Assert.Equal((Repo, made.Single(f => f.Url == Repo).ItemId, false), (found.Url, found.ItemId, found.Created));
        Assert.Contains(await EdgesAsync(video.Id), e => e.FromId == video.Id && e.ToId == found.ItemId);
        Assert.Equal(3, await CountAsync());
        Assert.Empty(await JobsAsync());
    }

    [Fact]
    public async Task A_description_gives_repositories_only_also_when_a_video_URL_names_github()
    {
        var video = await SaveAsync("video", Video);
        await items.SaveAsync(video.Id, Artifacts.VideoJson, JsonSerializer.Serialize(new { description = "Next: https://youtu.be/aaaaaaaaaaa?ref=github.com" }), Ct);

        Assert.Empty(await RunAsync(video));
        Assert.Equal(1, await CountAsync());
        Assert.Empty(await JobsAsync());
    }

    /// <summary>D116: a delete of the user that starts while an item is written waits, and removes it too.</summary>
    [Fact]
    public async Task A_user_deleted_during_the_run_keeps_no_found_item()
    {
        var reel = await SaveAsync("reel", Reel);
        var users = new InMemoryUserDataStore(items, knowledge, readingQueue, new InMemoryAskStore(time), new InMemoryResearchStore(time),
            new InMemoryAccessTokenStore(), new InMemoryLearningStore(items, knowledge, time),
            new InMemoryVaultStore(_ => Task.FromResult<SettingsCipher?>(null)), queue);
        Task? delete = null;
        var store = DispatchProxy.Create<ICaptureStore, BeforeCreate>();
        ((BeforeCreate)store).Inner = items;
        ((BeforeCreate)store).Before = () => delete ??= users.DeleteAllAsync(Mine, Ct);
        var racing = new FoundItems(store, items, items, queue, knowledge, Me, options, time, NullLogger<FoundItems>.Instance, TestKinds.All);

        await racing.RunAsync(new PipelineContext(reel) { Text = Repo }, Ct);
        await delete!;

        Assert.Equal(0, await CountAsync());
        Assert.Empty(await JobsAsync());
    }

    [Fact]
    public async Task An_item_the_owner_saved_before_gets_only_an_edge_and_stays_as_it_is()
    {
        var saved = await SaveAsync("saved", "https://github.com/RinDig/icm-architect/");
        var reel = await SaveAsync("reel", Reel);

        var found = Assert.Single(await RunAsync(reel, "github.com/rindig/ICM-architect"));

        Assert.Equal(("saved", false), (found.ItemId, found.Created));
        Assert.Equal(saved.Url, (await items.GetAsync("saved", Ct))!.Url);
        Assert.Equal(saved.Client, (await items.GetAsync("saved", Ct))!.Client);
        Assert.Single(await EdgesAsync("reel"));
        Assert.Empty(await JobsAsync());
    }

    [Fact]
    public async Task A_found_item_that_the_user_deleted_is_not_made_again()
    {
        var reel = await SaveAsync("reel", Reel);
        var id = Assert.Single(await RunAsync(reel, Repo)).ItemId!;
        await items.DeleteAsync(new OwnerScope(Mine, IncludeUnowned: false), id, Ct);
        await JobsAsync();

        for (var run = 0; run < 2; run++)
        {
            var found = Assert.Single(await RunAsync(reel, Repo));
            Assert.Equal(((string?)null, false, "deleted"), (found.ItemId, found.Created, found.Skipped));
        }

        Assert.Equal(1, await CountAsync());
        Assert.Empty(await JobsAsync());
    }

    private Task ArticlesAsync(string itemId, params (string Status, string Url)[] articles) =>
        StoreStepAsync(itemId, PipelineSteps.Articles, new JsonObject
        {
            ["articles"] = new JsonArray([.. articles.Select(a => (JsonNode)new JsonObject { ["status"] = a.Status, ["url"] = a.Url })]),
        });

    private const string Article = "https://claude.dev/blog/practices/";

    [Fact]
    public async Task A_confirmed_article_becomes_an_item_found_via_the_reel_and_a_guess_does_not()
    {
        var reel = await SaveAsync("reel", Reel);
        await ArticlesAsync("reel", ("confirmed", Article + "?utm_source=x&page=2#top"), ("guess", "https://claude.dev/blog/other/"));

        var found = Assert.Single(await RunAsync(reel));

        Assert.Equal((Article + "?page=2", (string?)null, true), (found.Url, found.Name, found.Created));
        var article = (await items.GetAsync(found.ItemId!, Ct))!;
        Assert.Equal((FoundItems.Client, SourceTypes.Web, Mine), (article.Client, article.SourceType, article.Owner!));
        Assert.Equal([("reel", article.Id)], (await EdgesAsync("reel")).Select(e => (e.FromId, e.ToId)));
        Assert.Equal([article.Id], (await JobsAsync()).Select(j => j.ItemId));
    }

    [Theory]
    [InlineData("article", "guess", "yes", 1)]
    [InlineData("article", "confirmed", "no", 0)]
    [InlineData("tool", "guess", "yes", 0)]
    public async Task An_answer_on_an_article_holds_after_a_run_words_its_name_differently(string kind, string status, string answer, int count)
    {
        var reel = await SaveAsync("reel", Reel);
        await StoreStepAsync("reel", PipelineSteps.Things, new JsonObject
        {
            ["things"] = new JsonArray(new JsonObject { ["kind"] = kind, ["name"] = "new words", ["status"] = status, ["url"] = Article }),
        });
        await StoreStepAsync("reel", PipelineSteps.Answers, new JsonObject
        {
            ["answers"] = new JsonArray(new JsonObject { ["kind"] = kind, ["name"] = "old words", ["url"] = Article, ["answer"] = answer }),
        });

        Assert.Equal(count, (await RunAsync(reel)).Count);
    }

    [Theory]
    [InlineData("article", 0)]
    [InlineData("tool", 1)]
    public async Task The_old_articles_result_gives_no_item_after_a_run_that_knew_the_kind(string kind, int count)
    {
        var reel = await SaveAsync("reel", Reel);
        await ArticlesAsync("reel", ("confirmed", Article));
        await StoreStepAsync("reel", PipelineSteps.Things, new JsonObject { ["things"] = new JsonArray(), ["kinds"] = new JsonArray(kind) });

        Assert.Equal(count, (await RunAsync(reel)).Count);
    }

    [Theory]
    [InlineData("http://www.claude.dev/blog/practices")]
    [InlineData("https://claude.dev/blog/practices/?utm_medium=social#part")]
    public async Task An_article_the_owner_saved_before_is_linked_and_not_made_again(string saved)
    {
        await SaveAsync("saved", saved);
        await SaveAsync("theirs", Article, new ItemOwner("github", "2"));
        var reel = await SaveAsync("reel", Reel);
        await ArticlesAsync("reel", ("confirmed", Article));

        var found = Assert.Single(await RunAsync(reel));

        Assert.Equal(("saved", false), (found.ItemId, found.Created));
        Assert.Empty(await JobsAsync());
    }

    [Fact]
    public async Task An_article_of_another_owner_is_not_used()
    {
        await SaveAsync("theirs", Article, new ItemOwner("github", "2"));
        var reel = await SaveAsync("reel", Reel);
        await ArticlesAsync("reel", ("confirmed", Article));

        var found = Assert.Single(await RunAsync(reel));

        Assert.True(found.Created);
        Assert.NotEqual("theirs", found.ItemId);
    }

    [Fact]
    public async Task A_deleted_article_is_not_made_again_and_the_limit_of_the_item_holds()
    {
        options.MaxPerItem = 1;
        var reel = await SaveAsync("reel", Reel);
        await ArticlesAsync("reel", ("confirmed", Article), ("confirmed", "https://claude.dev/blog/second/"));
        var first = await RunAsync(reel);
        await items.DeleteAsync(new OwnerScope(Mine, IncludeUnowned: false), first[0].ItemId!, Ct);

        var again = await RunAsync(reel);

        Assert.Equal(["limit"], first.Where(f => f.ItemId is null).Select(f => f.Skipped));
        Assert.Equal(["deleted", "limit"], again.Select(f => f.Skipped));
        Assert.Equal(1, await CountAsync());
    }

    private static string Repos(int from, int count) => string.Join(' ', Enumerable.Range(from, count).Select(i => $"https://github.com/o/r{i}"));

    [Fact]
    public async Task The_twenty_first_address_is_over_the_limit_also_in_a_later_run()
    {
        var reel = await SaveAsync("reel", Reel);

        var found = await RunAsync(reel, Repos(1, 21));
        var again = await RunAsync(reel, Repos(1, 21));

        Assert.Equal(20, found.Count(f => f.Created));
        Assert.Equal(((string?)null, "limit"), (found[20].ItemId, found[20].Skipped));
        Assert.Equal("limit", again[20].Skipped);
        Assert.Equal(21, await CountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_stops_half_way_counts_the_items_it_made(bool cancelled)
    {
        options.MaxPerItem = 2;
        var reel = await SaveAsync("reel", Reel);
        using var cancel = new CancellationTokenSource();
        var links = DispatchProxy.Create<IKnowledgeStore, StoppingLinks>();
        ((StoppingLinks)links).Cancel = cancelled ? cancel : null;
        var failing = new FoundItems(items, items, items, queue, links, Me, options, time, NullLogger<FoundItems>.Instance, TestKinds.All);

        await Assert.ThrowsAnyAsync<Exception>(() => failing.RunAsync(new PipelineContext(reel) { Text = Repos(1, 3) }, cancel.Token));
        var again = await RunAsync(reel, Repos(1, 3));

        Assert.Equal([(false, null), (true, null), (false, "limit")], again.Select(f => (f.Created, f.Skipped)));
        Assert.Equal(3, await CountAsync());
    }

    [Theory]
    [InlineData("https://github.com/owner/long-rep…")]
    [InlineData("github.com/owner/long-rep...")]
    [InlineData("https://github.com/owner/long-rep...,")]
    public async Task A_URL_that_is_cut_short_makes_no_item(string url)
    {
        var reel = await SaveAsync("reel", Reel);

        Assert.Empty(await RunAsync(reel, $"Code: {url}"));
    }

    [Fact]
    public async Task Over_the_day_limit_an_item_is_made_only_by_a_run_of_a_later_day()
    {
        options.MaxPerDay = 1;
        var reel = await SaveAsync("reel", Reel);

        Assert.Equal([null, "daily-limit"], (await RunAsync(reel, Repos(1, 2))).Select(f => f.Skipped));
        time.Now = time.Now.AddDays(1);
        Assert.Equal([(false, null), (true, (string?)null)], (await RunAsync(reel, Repos(1, 2))).Select(f => (f.Created, f.Skipped)));
    }

    [Fact]
    public async Task The_item_of_another_user_with_the_same_address_is_not_used()
    {
        await SaveAsync("theirs", Repo, new ItemOwner("github", "2"));
        var reel = await SaveAsync("reel", Reel);

        var found = Assert.Single(await RunAsync(reel, Repo));

        Assert.True(found.Created);
        Assert.NotEqual("theirs", found.ItemId);
    }

    [Fact]
    public async Task A_reel_takes_its_confirmed_links_and_ignores_guesses_and_other_pages()
    {
        var reel = await SaveAsync("reel", Reel) with
        {
            Links = [new ItemLink(Repo, LinkStatus.Confirmed, "RinDig/icm-architect"), new ItemLink("https://github.com/a/guess", LinkStatus.Guess, "a/guess")],
        };

        var found = await RunAsync(reel, "https://github.com/a/b/issues/1 github.com/features/actions https://youtube.com/@someone "
            + "https://www.youtube.com/playlist?list=x notgithub.com/a/b https://gist.github.com/a/b https://example.com/github.com/a/b");

        Assert.Equal([Repo], found.Select(f => f.Url));
    }

    [Fact]
    public async Task A_repository_named_by_one_page_keyword_makes_no_item()
    {
        var reel = await SaveAsync("reel", Reel);
        var github = new GitHubLinksTests.StubGitHub(matches: [new GitHubRepo("x-raizor/Efficiency", "https://github.com/x-raizor/Efficiency", 500)]);
        var context = new PipelineContext(reel with { SourceType = SourceTypes.Instagram })
        {
            Text = "Instagram reel by someone\n\n20 free Google AI plugins",
            Page = new FetchedPage(new Uri(Reel), "text/html", "<meta name=\"keywords\" content=\"claude code, google ai plugins, productivity, efficiency, developers\">"),
        };
        await new GitHubLinks(github).RunAsync(context, Ct);

        Assert.Equal(LinkStatus.Guess, Assert.Single(context.Links!).Status);
        Assert.Empty(await RunAsync(reel with { Links = context.Links }));
        Assert.Equal(1, await CountAsync());
    }

    [Theory]
    [InlineData("https://example.com/article")]
    [InlineData("https://github.com/some/repository")]
    public async Task Any_other_source_finds_nothing(string url)
    {
        var item = await SaveAsync("a", url);
        await ToolsAsync("a", ("icm", ToolStatus.Confirmed, Repo));

        Assert.Empty(await RunAsync(item, $"{Video} {Repo}"));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Disabled_it_makes_no_item_and_no_edge()
    {
        options.Enabled = false;
        var reel = await SaveAsync("reel", Reel);

        Assert.Empty(await RunAsync(reel, Repo));
        Assert.Equal(1, await CountAsync());
        Assert.Empty(await EdgesAsync("reel"));
    }

    private Task SuggestAsync(string itemId, params string[] tags) =>
        StoreStepAsync(itemId, PipelineSteps.Summarise, new JsonObject
        {
            ["suggestedTags"] = new JsonArray([.. tags.Select(t => (JsonNode)new JsonObject { ["tag"] = t, ["kind"] = SuggestedTagKinds.New })]),
        });

    private async Task<CaptureItem> SaveTaggedAsync(string id, string url, params string[] tags)
    {
        await items.CreateIfAbsentAsync(Items.New(id, url: url) with { Owner = Mine, Tags = tags }, Ct);
        return (await items.GetAsync(id, Ct))!;
    }

    private async Task<IReadOnlyList<string>> TagsAsync(string id) => (await items.GetAsync(id, Ct))!.Tags;

    private Task FourToolsAsync(string itemId) => ToolsAsync(itemId,
        ("Google Workspace CLI", ToolStatus.Confirmed, Repo), ("NotebookLM", ToolStatus.Guess, "https://github.com/a/b"),
        ("Gemini", ToolStatus.None, null), ("Stitch", ToolStatus.None, null));

    private static readonly string[] FourToolTags = ["google-workspace-cli", "notebooklm", "gemini", "stitch"];

    [Fact]
    public async Task An_item_with_tools_gets_its_tool_names_and_three_suggestions_and_keeps_updatedAt()
    {
        var reel = await SaveAsync("reel", Reel);
        await FourToolsAsync("reel");
        await SuggestAsync("reel", "development", "ai-skills", "google", "claude-code");

        await RunAsync(reel);

        Assert.Equal([.. FourToolTags, "development", "ai-skills", "google"], await TagsAsync("reel"));
        Assert.Equal(reel.UpdatedAt, (await items.GetAsync("reel", Ct))!.UpdatedAt);
    }

    [Fact]
    public async Task The_tags_of_the_user_stay_first_and_the_total_is_ten()
    {
        string[] mine = [.. Enumerable.Range(1, 9).Select(i => $"t{i}")];
        var reel = await SaveTaggedAsync("reel", Reel, mine);
        await FourToolsAsync("reel");
        await SuggestAsync("reel");

        await RunAsync(reel);

        Assert.Equal([.. mine, "google-workspace-cli"], await TagsAsync("reel"));
    }

    [Fact]
    public async Task A_tag_that_the_user_added_during_the_run_is_kept()
    {
        var reel = await SaveAsync("reel", Reel);
        await FourToolsAsync("reel");
        await SuggestAsync("reel");
        await items.UpdateAsync(new OwnerScope(Mine, IncludeUnowned: false), "reel", i => i with { Tags = ["mine"] }, Ct);

        // The run holds the item from before the edit.
        await RunAsync(reel);

        Assert.Equal(["mine", .. FourToolTags], await TagsAsync("reel"));
    }

    [Fact]
    public async Task A_tag_that_the_user_removed_is_not_added_again()
    {
        var reel = await SaveAsync("reel", Reel);
        await FourToolsAsync("reel");
        await SuggestAsync("reel");
        await RunAsync(reel);
        await items.UpdateAsync(new OwnerScope(Mine, IncludeUnowned: false), "reel", i => i with { Tags = [.. i.Tags.Where(t => t != "gemini")] }, Ct);

        await RunAsync(reel);
        await RunAsync(reel);

        Assert.Equal(["google-workspace-cli", "notebooklm", "stitch"], await TagsAsync("reel"));
    }

    [Fact]
    public async Task A_variant_of_an_existing_tag_of_the_owner_becomes_that_tag()
    {
        await SaveTaggedAsync("old", "https://example.com/old", "agent-skill");
        await SaveAsync("theirs", "https://example.com/theirs", new ItemOwner("github", "2"));
        await items.UpdateAsync(new OwnerScope(new ItemOwner("github", "2"), IncludeUnowned: false), "theirs", i => i with { Tags = ["develop-ment"] }, Ct);
        var reel = await SaveAsync("reel", Reel);
        await ToolsAsync("reel", ("Agent Skills", ToolStatus.None, null));
        await SuggestAsync("reel", "agent-skills", "development");

        await RunAsync(reel);

        Assert.Equal(["agent-skill", "development"], await TagsAsync("reel"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(StepStatus.BlockedQuota)]
    [InlineData(StepStatus.BlockedAuth)]
    [InlineData(StepStatus.Failed)]
    public async Task The_tags_wait_for_a_summary_that_is_done(string? status)
    {
        var reel = await SaveAsync("reel", Reel);
        await ToolsAsync("reel", ("icm", ToolStatus.None, null));
        if (status is not null)
        {
            await items.AddAsync("reel", new CaptureStep(PipelineSteps.Summarise, "s", "1", status, null, null, null, "no", "failed-run"), Ct);
        }

        await RunAsync(reel);
        Assert.Empty(await TagsAsync("reel"));

        await SuggestAsync("reel", "development");
        await RunAsync(reel);

        Assert.Equal(["icm", "development"], await TagsAsync("reel"));
    }

    [Theory]
    [InlineData("https://example.com/article")]
    [InlineData(Reel)]
    public async Task An_item_without_tools_gets_no_tag(string url)
    {
        var item = await SaveAsync("a", url);
        await SuggestAsync("a", "development");

        await RunAsync(item);

        Assert.Empty(await TagsAsync("a"));
    }

    [Fact]
    public async Task Disabled_it_still_applies_the_tags()
    {
        options.Enabled = false;
        var item = await SaveAsync("a", "https://example.com/article");
        await ToolsAsync("a", ("icm", ToolStatus.Confirmed, Repo));
        await SuggestAsync("a");

        Assert.Empty(await RunAsync(item));

        Assert.Equal(["icm"], await TagsAsync("a"));
    }

    [Theory]
    [InlineData("ICM Architect", new[] { "icm-architect", "development", "ai", "cli" })]
    [InlineData(null, new[] { "development", "ai", "cli" })]
    public async Task A_found_item_gets_the_name_of_its_tool_and_three_suggestions(string? tool, string[] expected)
    {
        var reel = await SaveAsync("reel", Reel);
        if (tool is not null)
        {
            await ToolsAsync("reel", (tool, ToolStatus.Confirmed, Repo));
        }

        var id = Assert.Single(await RunAsync(reel, Repo)).ItemId!;
        await SuggestAsync(id, "development", "ai", "cli", "more");

        await RunAsync((await items.GetAsync(id, Ct))!);

        Assert.Equal(expected, await TagsAsync(id));
    }

    /// <summary>A capture store that runs <see cref="Before"/> right before it creates an item.</summary>
    public class BeforeCreate : DispatchProxy
    {
        public ICaptureStore Inner { get; set; } = null!;

        public Action Before { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ICaptureStore.CreateIfAbsentAsync))
            {
                Before();
            }

            return targetMethod.Invoke(Inner, args);
        }
    }

    private sealed class NoHold : IItemHold
    {
        public ItemOwner? Owner => Mine;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A knowledge store that stops the run at the first edge: a cancel when <see cref="Cancel"/> is set, else an error.</summary>
    public class StoppingLinks : DispatchProxy
    {
        public CancellationTokenSource? Cancel { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IKnowledgeStore.HoldItemAsync))
            {
                return Task.FromResult<IItemHold?>(new NoHold());
            }

            Cancel?.Cancel();
            throw Cancel is null ? new InvalidOperationException("The store is down.") : new OperationCanceledException(Cancel.Token);
        }
    }
}
