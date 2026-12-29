using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The books of a reel through the step <c>things</c> with the book finder of the program.</summary>
public class BookThingsTests
{
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly InMemoryCaptureStore items = new();
    private readonly InMemoryKnowledgeStore knowledge;

    public BookThingsTests() => knowledge = new InMemoryKnowledgeStore(items);

    private static Func<ClaudeCliResult> Recognised(string name, string maker, string said = "") => () =>
        QueueClaude.Structured(new { things = new[] { new { kind = "book", name, maker, said, rating = "", seen = new[] { "caption" } } } });

    private async Task<CaptureItem> SaveAsync(string id)
    {
        var item = Items.New(id, url: $"https://www.instagram.com/reel/{id}/") with { Summary = "Books." };
        await items.CreateIfAbsentAsync(item, Ct);
        await items.SaveAsync(id, Artifacts.Text, "Read these.", Ct);
        return item;
    }

    private Task<PostThing> RunAsync(CaptureItem item, StubHttp http, Func<ClaudeCliResult> recognised) => RunAsync(item, http, [recognised]);

    private async Task<PostThing> RunAsync(CaptureItem item, StubHttp http, Func<ClaudeCliResult>[] answers)
    {
        var step = new ThingsStep(new QueueClaude(answers), [new CaptionReader(items)], ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]), [Catalogue.Finder(http)],
            knowledge, items, items, Me, new ClaudeOptions(), TimeProvider.System);
        var outcome = await step.RunAsync(new PipelineContext(item), Ct);
        await ((IStepStore)items).AddAsync(item.Id,
            new CaptureStep(step.Step, step.Name, step.Version, outcome.Status, null, "2026-12-29T00:00:00Z", JsonSerializer.SerializeToElement(outcome.Result), null), Ct);
        return Assert.Single(outcome.Result!["things"].Deserialize<List<PostThing>>(SquirrelJson.Options)!);
    }

    [Theory]
    [InlineData("Northern Lights", "Northern Lights")]
    [InlineData("The Golden Compass", "Northern Lights")]
    [InlineData("Northern Lights", "The Golden Compass")]
    public async Task The_same_book_from_two_reels_is_one_thing(string first, string second)
    {
        var http = new StubHttp(Catalogue.OpenLibrary);

        var one = await RunAsync(await SaveAsync("a"), http, Recognised(first, "Philip Pullman", "A classic"));
        var two = await RunAsync(await SaveAsync("b"), http, Recognised(second, "Philip Pullman", "Start here"));

        Assert.Equal((one.Url, ToolStatus.Confirmed, "A classic", "Start here"), (two.Url, two.Status, one.Said, two.Said));
        var candidates = await knowledge.FindEntityCandidatesAsync(Me, "Northern Lights", 10, Ct);
        var entity = Assert.Single(candidates, e => e.Type == "book");
        Assert.Equal(("Northern Lights", one.Url, EntityStatus.Confirmed), (entity.Name, entity.Url, entity.Status));
        foreach (var id in new[] { "a", "b" })
        {
            Assert.Equal(entity.Id, Assert.Single(await knowledge.NeighboursAsync(Me, KnowledgeModel.Item, id, 1, Ct)).Id);
        }
    }

    [Fact]
    public async Task Without_open_library_the_book_is_there_and_the_next_run_adds_the_rest()
    {
        var item = await SaveAsync("a");

        var down = await RunAsync(item, new StubHttp(_ => Catalogue.Json("{}", HttpStatusCode.ServiceUnavailable)), Recognised("Hyperion", "Dan Simmons", "Read it"));
        var later = await RunAsync(item, new StubHttp(Catalogue.OpenLibrary), Recognised("Hyperion", "Dan Simmons", "Read it"));

        Assert.Equal(("Hyperion", "Dan Simmons", "Read it", ToolStatus.None, "https://www.goodreads.com/search?q=Hyperion%20Dan%20Simmons"),
            (down.Name, down.Maker, down.Said, down.Status, down.Url));
        Assert.Empty(down.Details);
        Assert.Equal((ToolStatus.Confirmed, "https://www.goodreads.com/book/isbn/9780553283686"), (later.Status, later.Url));
        Assert.Equal("1989", later.Details["year"].ToString());
        Assert.NotNull(later.Text);
    }

    [Theory]
    [InlineData("503")]
    [InlineData("timeout")]
    public async Task A_refusal_of_the_editions_after_a_good_run_keeps_the_ISBN_address(string refusal)
    {
        const string url = "https://www.goodreads.com/book/isbn/9780441478026";
        var item = await SaveAsync("a");
        var recognised = Recognised("The Left Hand of Darkness", "Ursula K. Le Guin");
        StubHttp Down() => new(r => r.RequestUri!.AbsolutePath.EndsWith("/editions.json", StringComparison.Ordinal)
            ? Catalogue.Refusal(refusal)
            : Catalogue.OpenLibrary(r));

        await RunAsync(item, new StubHttp(Catalogue.OpenLibrary), recognised);
        var again = await RunAsync(item, Down(), recognised);
        await RunAsync(await SaveAsync("b"), Down(), recognised);

        Assert.Equal((ToolStatus.Confirmed, url), (again.Status, again.Url));
        var entity = await LinkedAsync("a");
        Assert.Equal((url, EntityStatus.Confirmed), (entity.Url, entity.Status));
        Assert.Equal(url, Assert.Single(await knowledge.FindEntityCandidatesAsync(Me, "The Left Hand of Darkness", 10, Ct), e => e.Url is not null).Url);
    }

    [Theory]
    [InlineData("Pride & Prejudice", "Pride and Prejudice")]
    [InlineData("Pride and Prejudice", "Pride & Prejudice")]
    public async Task Two_spellings_of_and_in_two_posts_are_one_entity(string first, string second)
    {
        var http = Catalogue.Made([new("OL1W", "Pride and Prejudice", ["Jane Austen"])]);

        var one = await RunAsync(await SaveAsync("a"), http, Recognised(first, "Jane Austen"));
        var two = await RunAsync(await SaveAsync("b"), http, Recognised(second, "Jane Austen"));

        Assert.Equal(one.Url, two.Url);
        Assert.Equal((await LinkedAsync("a")).Id, (await LinkedAsync("b")).Id);
    }

    [Theory]
    [InlineData("Pride & Prejudice", "Pride and Prejudice", "Jane Austen")]
    [InlineData("Pride and Prejudice by Jane Austen", "Pride & Prejudice", "Jane Austen")]
    [InlineData("The Handmaid\u2019s Tale", "The Handmaid's Tale", "Margaret Atwood")]
    public async Task The_book_that_distil_spelled_in_another_way_is_the_same_entity(string distilled, string posted, string author)
    {
        var item = await SaveAsync("a");
        await DistilledAsync("a", "book", distilled);
        var title = posted.Replace("&", "and", StringComparison.Ordinal);

        await RunAsync(item, Catalogue.Made([new("OL1W", title, [author])]), Recognised(posted, author));

        Assert.Equal(distilled, (await LinkedAsync("a")).Name);
    }

    private async Task<KnowledgeEntity> LinkedAsync(string itemId)
    {
        var link = Assert.Single(await knowledge.NeighboursAsync(Me, KnowledgeModel.Item, itemId, 1, Ct));
        return (await knowledge.GetEntityAsync(Me, link.Id, Ct))!;
    }

    private async Task DistilledAsync(string itemId, string type, string name)
    {
        var entity = await knowledge.UpsertEntityAsync(Me, type, name, [], Ct);
        await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-entity", itemId, entity.Id, "model", itemId), Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_book_that_distil_made_under_the_name_of_the_post_is_the_same_entity(bool alsoUnderTheTitleOfTheWork)
    {
        var item = await SaveAsync("a");
        await DistilledAsync("a", "book", "The Golden Compass");
        if (alsoUnderTheTitleOfTheWork)
        {
            await knowledge.UpsertEntityAsync(Me, "book", "Northern Lights", [], Ct);
        }

        var thing = await RunAsync(item, new StubHttp(Catalogue.OpenLibrary), Recognised("The Golden Compass", "Philip Pullman"));

        var entity = await LinkedAsync("a");
        Assert.Equal((thing.Url, EntityStatus.Confirmed), (entity.Url, entity.Status));
        foreach (var name in new[] { "The Golden Compass", "Northern Lights" })
        {
            Assert.Equal(entity.Id, (await knowledge.UpsertEntityAsync(Me, "book", name, [], Ct)).Id);
        }
    }

    [Theory]
    [InlineData("The Acorn Handbook by Jane Birchwood", "The Acorn Handbook", "The Acorn Handbook")]
    [InlineData("The Golden Compass by Philip Pullman", "The Golden Compass", "Northern Lights")]
    [InlineData("Northern Lights by P. Pullman", "The Golden Compass", "Northern Lights")]
    public async Task The_book_that_distil_named_with_its_author_is_the_same_entity(string distilled, string posted, string title)
    {
        var item = await SaveAsync("a");
        await DistilledAsync("a", "book", distilled);
        var author = title == "Northern Lights" ? "Philip Pullman" : "Jane Birchwood";
        var http = title == "Northern Lights" ? new StubHttp(Catalogue.OpenLibrary) : Catalogue.Made([new("OL1W", title, [author])]);

        var thing = await RunAsync(item, http, Recognised(posted, author));

        var entity = await LinkedAsync("a");
        Assert.Equal((distilled, thing.Url, EntityStatus.Confirmed), (entity.Name, entity.Url, entity.Status));
        Assert.Equal(entity.Id, (await knowledge.UpsertEntityAsync(Me, "book", title, [], Ct)).Id);
    }

    [Theory]
    [InlineData("https://openlibrary.org/works/OL1W")]
    [InlineData("http://books.google.nl/books?id=abc&dq=Hyperion")]
    [InlineData("https://play.google.com/store/books/details?id=abc")]
    [InlineData("https://www.goodreads.com/search?q=Hyperion%20Dan%20Simmons")]
    public async Task A_book_that_the_earlier_lookup_confirmed_gets_the_new_address(string old)
    {
        var earlier = await knowledge.UpsertEntityAsync(Me, "book", "Hyperion", [], Ct);
        await knowledge.SetEntityCheckAsync(Me, earlier.Id, old, EntityStatus.Confirmed, Ct);

        var thing = await RunAsync(await SaveAsync("a"), Catalogue.Made([new("OL1W", "Hyperion", ["Dan Simmons"])]),
            Recognised("Hyperion", "Dan Simmons"));

        var entity = await LinkedAsync("a");
        Assert.Equal((earlier.Id, thing.Url), (entity.Id, entity.Url));
    }

    [Fact]
    public async Task A_book_whose_ISBN_changes_between_two_runs_stays_one_entity()
    {
        await RunAsync(await SaveAsync("a"), Catalogue.Made([new("OL1W", "Hyperion", ["Dan Simmons"], "9780000000001")]),
            Recognised("Hyperion", "Dan Simmons"));
        await RunAsync(await SaveAsync("b"), Catalogue.Made([new("OL1W", "Hyperion", ["Dan Simmons"], "9780000000002")]),
            Recognised("Hyperion", "Dan Simmons"));

        var entity = await LinkedAsync("b");
        Assert.Equal((entity.Id, "https://www.goodreads.com/book/isbn/9780000000002"), ((await LinkedAsync("a")).Id, entity.Url));
        Assert.Equal("Hyperion", entity.Name);
    }

    [Fact]
    public async Task Two_spellings_of_the_second_author_of_a_title_give_one_entity()
    {
        await RunAsync(await SaveAsync("a"), Catalogue.Made([new("OL1W", "Hyperion", ["Dan Simmons"], "9780000000001")]),
            Recognised("Hyperion", "Dan Simmons"));
        var other = Catalogue.Made([new("OL2W", "Hyperion", ["Henry Wadsworth Longfellow"], "9780000000002")]);
        await RunAsync(await SaveAsync("b"), other, Recognised("Hyperion", "Henry Longfellow"));
        await RunAsync(await SaveAsync("c"), other, Recognised("Hyperion", "H. W. Longfellow"));

        var second = await LinkedAsync("b");
        Assert.Equal("Hyperion (Henry Wadsworth Longfellow)", second.Name);
        Assert.Equal(second.Id, (await LinkedAsync("c")).Id);
    }

    [Fact]
    public async Task A_book_without_any_author_whose_title_another_book_has_gets_no_entity()
    {
        const string url = "https://www.goodreads.com/book/isbn/9780000000002";
        var other = await knowledge.UpsertEntityAsync(Me, "book", "Hyperion", [], Ct);
        await knowledge.SetEntityCheckAsync(Me, other.Id, "https://www.goodreads.com/book/isbn/9780000000001", EntityStatus.Confirmed, Ct);

        var thing = await RunAsync(await SaveAsync("a"), Catalogue.Made([new("OL2W", "Hyperion", [], "9780000000002")]),
            [
                Recognised("Hyperion", ""),
                () => QueueClaude.Structured(new { choices = new[] { new { id = 0, candidate = url, confidence = 0.95 } } }),
            ]);

        Assert.Equal((ToolStatus.Confirmed, url), (thing.Status, thing.Url));
        Assert.Empty(await knowledge.NeighboursAsync(Me, KnowledgeModel.Item, "a", 1, Ct));
        Assert.Equal("https://www.goodreads.com/book/isbn/9780000000001", (await knowledge.GetEntityAsync(Me, other.Id, Ct))!.Url);
    }

    [Fact]
    public async Task A_concept_with_the_title_of_a_book_is_left_alone()
    {
        var concept = await knowledge.UpsertEntityAsync(Me, "concept", "Domain-Driven Design", [], Ct);

        await RunAsync(await SaveAsync("a"), Catalogue.Made([new("OL1W", "Domain-Driven Design", ["Eric Evans"])]),
            Recognised("Domain-Driven Design", "Eric Evans"));

        Assert.Equal("book", (await LinkedAsync("a")).Type);
        Assert.Null((await knowledge.GetEntityAsync(Me, concept.Id, Ct))!.Url);
    }

    [Fact]
    public async Task Two_books_with_one_title_are_two_entities()
    {
        await RunAsync(await SaveAsync("a"), Catalogue.Made([new("OL1W", "Hyperion", ["Dan Simmons"], "9780000000001")]),
            Recognised("Hyperion", "Dan Simmons"));
        var other = Catalogue.Made([new("OL2W", "Hyperion", ["Henry Longfellow"], "9780000000002")]);
        await RunAsync(await SaveAsync("b"), other, Recognised("Hyperion", "Henry Longfellow"));
        await RunAsync(await SaveAsync("c"), other, Recognised("Hyperion", "Henry Longfellow"));

        var (first, second) = (await LinkedAsync("a"), await LinkedAsync("b"));
        Assert.Equal(("Hyperion", "https://www.goodreads.com/book/isbn/9780000000001"), (first.Name, first.Url));
        Assert.Equal(("Hyperion (Henry Longfellow)", "https://www.goodreads.com/book/isbn/9780000000002"), (second.Name, second.Url));
        Assert.Equal(second.Id, (await LinkedAsync("c")).Id);
    }

    [Fact]
    public async Task A_book_without_an_author_takes_the_name_of_the_chosen_candidate()
    {
        const string url = "https://www.goodreads.com/book/isbn/9780000000001";

        var thing = await RunAsync(await SaveAsync("a"), Catalogue.Made([new("OL1W", "Dune", ["Frank Herbert"])]),
            [
                Recognised("Dune (Deluxe Edition)", ""),
                () => QueueClaude.Structured(new { choices = new[] { new { id = 0, candidate = url, confidence = 0.95 } } }),
            ]);

        Assert.Equal((ToolStatus.Confirmed, "Dune"), (thing.Status, thing.EntityName));
        Assert.Equal("Dune", (await LinkedAsync("a")).Name);
    }

    [Fact]
    public async Task A_second_run_without_open_library_keeps_the_name_of_the_work()
    {
        var item = await SaveAsync("a");
        var recognised = Recognised("The Golden Compass", "Philip Pullman");

        await RunAsync(item, new StubHttp(Catalogue.OpenLibrary), recognised);
        var down = await RunAsync(item, new StubHttp(_ => Catalogue.Json("{}", HttpStatusCode.ServiceUnavailable)), recognised);

        Assert.Equal((ToolStatus.Confirmed, "Northern Lights", "Philip Pullman"), (down.Status, down.EntityName, down.EntityMaker));
        Assert.Equal("Northern Lights", (await LinkedAsync("a")).Name);
    }

    [Fact]
    public async Task A_book_that_no_catalogue_has_keeps_the_author_of_the_post()
    {
        var thing = await RunAsync(await SaveAsync("a"), new StubHttp(Catalogue.OpenLibrary), Recognised("Moon Over Brendle", "Jeff Noon"));

        Assert.Equal((ToolStatus.None, "Jeff Noon"), (thing.Status, thing.Details["author"].ToString()));
    }

    [Fact]
    public async Task The_worker_finds_books_at_both_catalogues_with_the_configured_key()
    {
        var http = new StubHttp(r => Catalogue.Json(r.RequestUri!.Host == "openlibrary.org" ? """{"docs":[]}""" : """{"items":[]}"""));
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Knowledge:Owner"] = "github:1";
        builder.Configuration["Store:Provider"] = "InMemory";
        builder.Configuration["Queue:Provider"] = "InMemory";
        builder.Configuration["GoogleBooks:ApiKey"] = "the-key";
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment, () => http);
        builder.Services.AddSingleton<IClaudeCli>(new QueueClaude(Recognised("Hyperion", "Dan Simmons")));
        await using var services = builder.Services.BuildServiceProvider();
        var store = services.GetRequiredService<ICaptureStore>();
        var item = Items.New("a", url: "https://www.instagram.com/reel/a/");
        await store.CreateIfAbsentAsync(item, Ct);
        await services.GetRequiredService<IContentStore>().SaveAsync(item.Id, Artifacts.Text, "Read this.", Ct);

        var things = Assert.Single(services.GetServices<IHandler>(), h => h.Step == PipelineSteps.Things);
        await things.RunAsync(new PipelineContext(item), Ct);

        Assert.Equal(["openlibrary.org", "www.googleapis.com"], http.Requests.Select(r => r.RequestUri!.Host));
        Assert.Contains("key=the-key", http.Requests[1].RequestUri!.Query);
    }
}
