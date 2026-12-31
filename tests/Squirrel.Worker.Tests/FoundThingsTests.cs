using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>Items of things (docs/pipeline-contract.md "Items of things").</summary>
public class FoundThingsTests
{
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly ItemOwner Mine = new("github", "1");
    private static readonly OwnerScope Scope = new(Mine, IncludeUnowned: false);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly ManualTime time = new(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore items = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryProcessingQueue queue;
    private readonly FoundItems step;
    private int runs;

    public FoundThingsTests()
    {
        knowledge = new InMemoryKnowledgeStore(items);
        queue = new InMemoryProcessingQueue(time);
        step = Step(items);
    }

    private FoundItems Step(IContentStore content) =>
        new(items, items, content, queue, knowledge, Me, new FoundOptions(), time, NullLogger<FoundItems>.Instance, TestKinds.All);

    private sealed record Entry(string Url, string? ItemId, string? Kind, string? Name, string? Maker, bool Created, string? Skipped);

    private async Task<CaptureItem> ReelAsync(string id)
    {
        await items.CreateIfAbsentAsync(Items.New(id, url: $"https://www.instagram.com/reel/{id}/") with { Owner = Mine }, Ct);
        return (await items.GetAsync(id, Ct))!;
    }

    private Task StoreAsync(string itemId, string name, JsonObject result) =>
        items.AddAsync(itemId, new CaptureStep(name, name, "1", StepStatus.Done, null, null, JsonSerializer.SerializeToElement(result), null, $"run{runs++}"), Ct);

    private Task ThingsAsync(string itemId, params PostThing[] things) =>
        StoreAsync(itemId, PipelineSteps.Things, new JsonObject { ["things"] = JsonSerializer.SerializeToNode(things, SquirrelJson.Options) });

    private static string Search(string title) => "https://www.goodreads.com/search?q=" + Uri.EscapeDataString(title);

    private static PostThing Book(string name, string status = ToolStatus.Confirmed, string? maker = "Ann Author", string? url = null, string? said = null) =>
        new("book", name, maker, said, "10/10", ["screen"])
        {
            Status = status,
            Url = url ?? (status == ToolStatus.None ? Search(name) : "https://www.goodreads.com/book/isbn/" + Uri.EscapeDataString(name)),
            Title = status == ToolStatus.None ? null : name,
            Text = status == ToolStatus.Confirmed ? $"{name}\nWhat the catalogue says." : null,
            Search = Search(name),
        };

    private async Task<List<Entry>> RunAsync(CaptureItem item, FoundItems? with = null)
    {
        var outcome = await (with ?? step).RunAsync(new PipelineContext(item) { Text = "A post." }, Ct);
        Assert.Equal(StepStatus.Done, outcome.Status);
        await StoreAsync(item.Id, PipelineSteps.Found, outcome.Result!);
        return outcome.Result!["found"].Deserialize<List<Entry>>(SquirrelJson.Options)!;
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

    private async Task<ThingContent?> ContentAsync(string itemId) =>
        await items.ReadAsync(itemId, Artifacts.Thing, Ct) is { } json ? JsonSerializer.Deserialize<ThingContent>(json, SquirrelJson.Options) : null;

    private async Task<int> CountAsync() => (await items.ListAsync(new CaptureQuery([], [], null, CaptureQuery.MaxPageSize), Ct)).Items.Count;

    [Fact]
    public async Task Ten_books_are_ten_items_with_their_text_and_a_second_run_changes_nothing_and_a_deleted_one_stays_away()
    {
        var reel = await ReelAsync("reel");
        var books = Enumerable.Range(0, 10).Select(i => Book($"Book {i}", i % 2 == 0 ? ToolStatus.Confirmed : ToolStatus.None)).ToArray();
        await ThingsAsync("reel", books);

        var found = await RunAsync(reel);

        Assert.Equal(books.Select(b => (b.Kind, (string?)b.Name, b.Maker, true)), found.Select(f => (f.Kind!, f.Name, f.Maker, f.Created)));
        Assert.Equal(11, await CountAsync());
        Assert.Equal(10, (await knowledge.ListItemEdgesAsync(Me, ["reel"], Ct)).Count);
        Assert.Equal(10, (await JobsAsync()).Count);
        var first = (await items.GetAsync(found[0].ItemId!, Ct))!;
        Assert.Equal(("Book 0", SourceTypes.Web, FoundItems.Client), (first.Title, first.SourceType, first.Client));
        Assert.Equal(new ThingContent("book", "Book 0\nWhat the catalogue says.", Made: false), await ContentAsync(first.Id));
        Assert.Equal(new ThingContent("book", "Book 1\nby Ann Author", Made: true), await ContentAsync(found[1].ItemId!));

        var again = await RunAsync(reel);

        Assert.Equal(found.Select(f => (f.ItemId, false)), again.Select(f => (f.ItemId, f.Created)));
        Assert.Equal(11, await CountAsync());
        Assert.Empty(await JobsAsync());

        await items.DeleteAsync(Scope, found[3].ItemId!, Ct);
        var after = await RunAsync(reel);
        var last = await RunAsync(reel);

        Assert.Equal("deleted", after[3].Skipped);
        Assert.Equal("deleted", last[3].Skipped);
        Assert.Equal(10, await CountAsync());
        Assert.Equal(9, (await knowledge.ListItemEdgesAsync(Me, ["reel"], Ct)).Count);
    }

    [Fact]
    public async Task Two_reels_about_one_book_give_one_item_and_two_edges_also_with_another_edition()
    {
        var first = await ReelAsync("first");
        var second = await ReelAsync("second");
        await ThingsAsync("first", Book("Project Hail Mary", url: "https://www.goodreads.com/book/isbn/1"));
        await ThingsAsync("second", Book("project hail mary!", url: "https://www.goodreads.com/book/isbn/2", maker: "ann author"));

        var one = Assert.Single(await RunAsync(first));
        var two = Assert.Single(await RunAsync(second));

        Assert.Equal((one.ItemId, false), (two.ItemId, two.Created));
        Assert.Equal(3, await CountAsync());
        Assert.Equal(["first", "second"], (await knowledge.ListItemEdgesAsync(Me, [one.ItemId!], Ct)).Select(e => e.FromId).Order());
    }

    [Fact]
    public async Task A_deleted_book_is_not_made_again_when_its_address_changes()
    {
        var reel = await ReelAsync("reel");
        await ThingsAsync("reel", Book("Dune", ToolStatus.None));
        var id = Assert.Single(await RunAsync(reel)).ItemId!;
        await items.DeleteAsync(Scope, id, Ct);
        await ThingsAsync("reel", Book("Dune"));

        var found = Assert.Single(await RunAsync(reel));

        Assert.Equal(((string?)null, "deleted"), (found.ItemId, found.Skipped));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task A_book_that_is_there_already_gets_an_edge_and_no_second_item_and_keeps_its_content()
    {
        await items.CreateIfAbsentAsync(Items.New("saved", url: "https://goodreads.com/book/isbn/Dune") with { Owner = Mine }, Ct);
        var reel = await ReelAsync("reel");
        await ThingsAsync("reel", Book("Dune"));

        var found = Assert.Single(await RunAsync(reel));

        Assert.Equal(("saved", false), (found.ItemId, found.Created));
        Assert.Null(await ContentAsync("saved"));
        Assert.Single(await knowledge.ListItemEdgesAsync(Me, ["reel"], Ct));
        Assert.Empty(await JobsAsync());
    }

    [Theory]
    [InlineData("book", ToolStatus.Confirmed, null, true)]
    [InlineData("book", ToolStatus.Guess, "Ann", true)]
    [InlineData("book", ToolStatus.None, "Ann", true)]
    [InlineData("book", ToolStatus.None, null, false)]
    [InlineData("book", ToolStatus.Guess, null, false)]
    [InlineData("tool", ToolStatus.Guess, "Ann", false)]
    [InlineData("tool", ToolStatus.None, "Ann", false)]
    [InlineData("nosuchkind", ToolStatus.Confirmed, "Ann", false)]
    public async Task The_kind_and_the_status_say_which_thing_gets_an_item(string kind, string status, string? maker, bool gets)
    {
        var reel = await ReelAsync("reel");
        await ThingsAsync("reel", Book("Dune", status, maker) with { Kind = kind });

        var found = await RunAsync(reel);

        Assert.Equal(gets ? 2 : 1, await CountAsync());
        if (gets)
        {
            Assert.Equal(status == ToolStatus.Confirmed ? "https://www.goodreads.com/book/isbn/Dune" : Search("Dune"), Assert.Single(found).Url);
        }
    }

    [Fact]
    public async Task A_text_that_Squirrel_made_is_replaced_once_and_the_item_runs_again_from_fetch()
    {
        var reel = await ReelAsync("reel");
        await ThingsAsync("reel", Book("Dune", ToolStatus.None, said: "Read it"));
        var id = Assert.Single(await RunAsync(reel)).ItemId!;
        Assert.Equal(new ThingContent("book", "Dune\nby Ann Author\nRead it", Made: true), await ContentAsync(id));
        await JobsAsync();
        await ThingsAsync("reel", Book("Dune"));

        var found = Assert.Single(await RunAsync(reel));

        Assert.Equal((id, false), (found.ItemId, found.Created));
        Assert.Equal(new ThingContent("book", "Dune\nWhat the catalogue says.", Made: false), await ContentAsync(id));
        var job = Assert.Single(await JobsAsync());
        Assert.Equal((id, ProcessingReason.Reprocess, PipelineSteps.Fetch), (job.ItemId, job.Reason, job.FromStep));

        await ThingsAsync("reel", Book("Dune") with { Text = "Another text." });
        await RunAsync(reel);

        Assert.Equal("Dune\nWhat the catalogue says.", (await ContentAsync(id))!.Text);
        Assert.Empty(await JobsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_stops_after_the_upgraded_text_is_stored_queues_the_item_at_the_retry(bool enqueueFails)
    {
        var reel = await ReelAsync("reel");
        await ThingsAsync("reel", Book("Dune", ToolStatus.None));
        var id = Assert.Single(await RunAsync(reel)).ItemId!;
        await StoreAsync(id, PipelineSteps.Extract, new JsonObject { ["kind"] = "book", ["made"] = true });
        await JobsAsync();
        await ThingsAsync("reel", Book("Dune"));
        var failing = enqueueFails
            ? new FoundItems(items, items, items, new FailingQueue(), knowledge, Me, new FoundOptions(), time, NullLogger<FoundItems>.Instance, TestKinds.All)
            : new FoundItems(items, items, items, queue, DispatchProxy.Create<IKnowledgeStore, FoundItemsTests.StoppingLinks>(), Me, new FoundOptions(), time, NullLogger<FoundItems>.Instance, TestKinds.All);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.RunAsync(new PipelineContext(reel) { Text = "A post." }, Ct));
        Assert.False((await ContentAsync(id))!.Made);
        Assert.Empty(await JobsAsync());
        await RunAsync(reel);

        var job = Assert.Single(await JobsAsync());
        Assert.Equal((id, ProcessingReason.Reprocess, PipelineSteps.Fetch), (job.ItemId, job.Reason, job.FromStep));

        await StoreAsync(id, PipelineSteps.Extract, new JsonObject { ["kind"] = "book", ["made"] = false });
        await RunAsync(reel);

        Assert.Empty(await JobsAsync());
    }

    [Fact]
    public async Task A_run_that_stops_before_the_text_is_stored_stores_it_at_the_retry_and_queues_the_item()
    {
        var reel = await ReelAsync("reel");
        await ThingsAsync("reel", Book("Dune"));
        var failing = Step(new FailingContent());

        await Assert.ThrowsAsync<IOException>(() => failing.RunAsync(new PipelineContext(reel) { Text = "A post." }, Ct));
        Assert.Empty(await JobsAsync());
        var found = Assert.Single(await RunAsync(reel));

        Assert.NotNull(await ContentAsync(found.ItemId!));
        Assert.Equal([found.ItemId!], (await JobsAsync()).Select(j => j.ItemId));
    }

    private sealed class FailingQueue : IProcessingQueue
    {
        public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken) => throw new InvalidOperationException("The queue is down.");

        public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HasWaitingAsync(string kind, string itemId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsEmptyExceptAsync(IReadOnlyList<string?> lanes, IReadOnlyCollection<string> exceptKinds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CountDueOrLeasedAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FailingContent : IContentStore
    {
        public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken) => throw new IOException("disk");

        public Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private async Task<IReadOnlyList<string>> TagsAsync(string id)
    {
        var item = (await items.GetAsync(id, Ct))!;
        await StoreAsync(id, PipelineSteps.Summarise, new JsonObject { ["suggestedTags"] = new JsonArray("fiction") });
        await RunAsync(item);
        return (await items.GetAsync(id, Ct))!.Tags;
    }

    [Fact]
    public async Task A_book_item_gets_the_tag_of_its_kind_and_its_name_once()
    {
        var reel = await ReelAsync("reel");
        await ThingsAsync("reel", Book("Dune"), Book("Emma"));
        var found = await RunAsync(reel);
        var id = found[0].ItemId!;

        Assert.Equal(["book", "dune", "fiction"], await TagsAsync(id));
        Assert.Equal(["dune", "emma", "fiction"], await TagsAsync("reel"));

        await items.UpdateAsync(Scope, id, i => i with { Tags = ["dune"] }, Ct);

        Assert.Equal(["dune"], await TagsAsync(id));
    }
}
