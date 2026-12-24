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
        step = new FoundItems(items, items, items, queue, knowledge, Me, options, time, NullLogger<FoundItems>.Instance);
    }

    private sealed record Found(string Url, string? ItemId, string? Tool, bool Created, string? Skipped);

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

        Assert.Equal([(Repo, "icm", true), (Video, null, true)], found.Select(f => (f.Url, f.Tool, f.Created)));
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

    private static string Repos(int from, int count) => string.Join(' ', Enumerable.Range(from, count).Select(i => $"https://github.com/o/r{i}"));

    [Fact]
    public async Task The_ninth_address_is_over_the_limit_also_in_a_later_run()
    {
        var reel = await SaveAsync("reel", Reel);

        var found = await RunAsync(reel, Repos(1, 9));
        var again = await RunAsync(reel, Repos(1, 9));

        Assert.Equal(8, found.Count(f => f.Created));
        Assert.Equal(((string?)null, "limit"), (found[8].ItemId, found[8].Skipped));
        Assert.Equal("limit", again[8].Skipped);
        Assert.Equal(9, await CountAsync());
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
        var failing = new FoundItems(items, items, items, queue, links, Me, options, time, NullLogger<FoundItems>.Instance);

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

    /// <summary>A knowledge store that stops the run at the first call: a cancel when <see cref="Cancel"/> is set, else an error.</summary>
    public class StoppingLinks : DispatchProxy
    {
        public CancellationTokenSource? Cancel { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Cancel?.Cancel();
            throw Cancel is null ? new InvalidOperationException("The store is down.") : new OperationCanceledException(Cancel.Token);
        }
    }
}
