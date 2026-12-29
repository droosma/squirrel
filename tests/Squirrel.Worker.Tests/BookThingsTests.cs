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

    private async Task<PostThing> RunAsync(CaptureItem item, StubHttp http, Func<ClaudeCliResult> recognised)
    {
        var step = new ThingsStep(new QueueClaude(recognised), [new CaptionReader(items)], ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName]), [Catalogue.Finder(http)],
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
