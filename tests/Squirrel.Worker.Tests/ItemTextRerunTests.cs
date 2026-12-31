using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The text of an item after a reprocess (capture contract v42).</summary>
public class ItemTextRerunTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly OwnerScope Scope = new(new ItemOwner("github", "42"), IncludeUnowned: true);

    [Fact]
    public async Task A_reprocess_that_finds_no_text_leaves_the_earlier_text_and_hasText_agrees()
    {
        var store = new InMemoryCaptureStore();
        var service = new CaptureService(store, new InMemoryProcessingQueue(), TimeProvider.System, NullLogger<CaptureService>.Instance, store, content: store);
        var html = ReadingPageTests.Page("list");
        var fetch = new FakeHandler(PipelineSteps.Fetch, "Fetch", context =>
        {
            context.Page = new FetchedPage(new Uri("https://example.com/a"), "text/html", html);
            return StepOutcome.Done(new JsonObject());
        });
        var runner = new PipelineRunner(new HandlerRegistry([fetch, new ReadabilityExtract(new ExtractOptions())], [PipelineSteps.Fetch, PipelineSteps.Extract]), store, store, store,
            TimeProvider.System, NullLogger<PipelineRunner>.Instance);
        var item = Items.New("a");
        await store.CreateIfAbsentAsync(item, Ct);

        Assert.False((await service.GetAsync(Scope, "a", Ct))!.HasText);
        await runner.RunAsync(item, null, Ct);
        var first = await service.GetTextAsync(Scope, "a", Ct);
        html = "<html><body><p>Gone.</p></body></html>";
        var second = await runner.RunAsync(item, null, Ct);

        Assert.Equal(CaptureStatus.NeedsExtractor, second.Status);
        Assert.True((await service.GetAsync(Scope, "a", Ct))!.HasText);
        Assert.NotNull(first.Reading);
        Assert.Equal(first, await service.GetTextAsync(Scope, "a", Ct));
    }
}
