using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>An item with the artifact <c>thing</c> is not fetched (docs/pipeline-contract.md "Items of things").</summary>
public class ThingTextTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly InMemoryCaptureStore store = new();
    private readonly FakeHandler fetch = new(PipelineSteps.Fetch, "Fetch", _ => StepOutcome.Done([]));
    private readonly FakeHandler extract = new(PipelineSteps.Extract, "Extract", c =>
    {
        c.Text = "page";
        return StepOutcome.Done([]);
    });

    [Theory]
    [InlineData(CaptureClients.Found, true, 0, "The book.")]
    [InlineData(CaptureClients.Found, false, 1, "page")]
    [InlineData("pwa/1", true, 1, "page")]
    public async Task A_found_item_with_a_thing_text_takes_it_in_place_of_the_page(string client, bool stored, int runs, string text)
    {
        var item = new CaptureItem("a", 2, "https://www.goodreads.com/search?q=book", "Book", null, null, SourceTypes.Web, CaptureStatus.Captured,
            "2026-12-29T00:00:00.000Z", "2026-12-29T00:00:00.000Z", client, null, [], [], null, "2026-12-29T00:00:00.000Z");
        await store.CreateIfAbsentAsync(item, Ct);
        if (stored)
        {
            await store.SaveAsync("a", Artifacts.Thing, JsonSerializer.Serialize(new ThingContent("book", "The book.", false), SquirrelJson.Options), Ct);
        }

        var runner = new PipelineRunner(new HandlerRegistry([fetch, extract], [PipelineSteps.Fetch, PipelineSteps.Extract]), store, store, store,
            TimeProvider.System, NullLogger<PipelineRunner>.Instance);

        await runner.RunAsync(item, null, Ct);

        Assert.Equal((runs, runs), (fetch.Runs, extract.Runs));
        Assert.Equal(text, await store.ReadAsync("a", Artifacts.Text, Ct));
    }
}
