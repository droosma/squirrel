using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The shared StepStore suite (D51). A step store works next to a capture store: results belong to an item, are only added
/// (history, oldest first), an add for an unknown item stores nothing, and deleting the item deletes its history.
/// </summary>
public abstract class StepStoreContract
{
    /// <summary>A capture store and its step store, both empty.</summary>
    protected abstract Task<(ICaptureStore Items, IStepStore Steps)> EmptyStoresAsync();

    private static CaptureItem Item(string id) =>
        new(id, 2, "https://example.com/" + id, null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [],
            [], null, "2026-11-01T00:00:00.000Z");

    /// <summary>The items in these cases have no owner; a scope that includes the unowned items reaches them (the read-time rule, D98).</summary>
    private static readonly OwnerScope UnownedScope = new(new ItemOwner("test", "test"), IncludeUnowned: true);

    private static CaptureStep Step(string step, string status, string? runId = "run-1", string? result = null) =>
        new(step, "Handler", "1", status, "2026-11-29T10:00:00.123Z", "2026-11-29T10:00:01.000Z",
            result is null ? null : JsonDocument.Parse(result).RootElement, status == "done" ? null : "why", runId, runId is null ? null : "0123456789abcdef");

    private static string Json(IEnumerable<CaptureStep> steps) => JsonSerializer.Serialize(steps, SquirrelJson.Options);

    [Fact]
    public async Task Add_keeps_every_result_in_order_with_every_field()
    {
        var (items, steps) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        var history = new[]
        {
            Step("fetch", "failed"),
            Step("fetch", "done", "run-2", """{"statusCode":200,"finalUrl":"https://example.com/a"}"""),
            Step("extract", "done", "run-2", """{"title":"日本語","contentLength":12}"""),
            Step("pipeline", "failed", null),
        };

        foreach (var step in history)
        {
            Assert.True(await steps.AddAsync("a", step, CancellationToken.None));
        }

        Assert.Equal(Json(history), Json(await steps.ListAsync("a", CancellationToken.None)));
    }

    [Fact]
    public async Task Histories_are_per_item_and_an_item_without_results_has_none()
    {
        var (items, steps) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        await items.CreateIfAbsentAsync(Item("b"), CancellationToken.None);
        await steps.AddAsync("a", Step("fetch", "done"), CancellationToken.None);

        Assert.Single(await steps.ListAsync("a", CancellationToken.None));
        Assert.Empty(await steps.ListAsync("b", CancellationToken.None));
        Assert.Empty(await steps.ListAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task LatestSteps_returns_the_latest_result_of_the_step_per_item_and_skips_items_without_it()
    {
        var (items, steps) = await EmptyStoresAsync();
        foreach (var id in new[] { "a", "b", "c" })
        {
            await items.CreateIfAbsentAsync(Item(id), CancellationToken.None);
        }

        await steps.AddAsync("a", Step("summarise", "done", "run-1", """{"n":1}"""), CancellationToken.None);
        await steps.AddAsync("a", Step("summarise", "done", "run-2", """{"n":2}"""), CancellationToken.None);
        await steps.AddAsync("a", Step("fetch", "done", "run-3"), CancellationToken.None);
        await steps.AddAsync("b", Step("fetch", "done"), CancellationToken.None);

        var latest = await steps.LatestStepsAsync(["a", "b", "c", "missing"], "summarise", CancellationToken.None);

        Assert.Equal(["a"], latest.Keys);
        Assert.Equal("run-2", latest["a"].RunId);
        Assert.Equal(2, latest["a"].Result!.Value.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task LatestProblemSteps_returns_the_latest_non_done_result_per_item_and_skips_items_without_one()
    {
        var (items, steps) = await EmptyStoresAsync();
        foreach (var id in new[] { "a", "b", "c" })
        {
            await items.CreateIfAbsentAsync(Item(id), CancellationToken.None);
        }

        await steps.AddAsync("a", Step("fetch", "failed", "run-1"), CancellationToken.None);
        await steps.AddAsync("a", Step("extract", "needs-extractor", "run-1"), CancellationToken.None);
        await steps.AddAsync("a", Step("summarise", "done", "run-1"), CancellationToken.None);
        await steps.AddAsync("b", Step("fetch", "done"), CancellationToken.None);

        var latest = await steps.LatestProblemStepsAsync(["a", "b", "c", "missing"], CancellationToken.None);

        Assert.Equal(["a"], latest.Keys);
        Assert.Equal("extract", latest["a"].Step);
    }

    [Fact]
    public async Task Add_for_an_unknown_item_stores_nothing_and_returns_false()
    {
        var (_, steps) = await EmptyStoresAsync();

        Assert.False(await steps.AddAsync("missing", Step("fetch", "done"), CancellationToken.None));
        Assert.Empty(await steps.ListAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_the_item_deletes_its_history_and_a_new_item_with_the_id_starts_empty()
    {
        var (items, steps) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        await steps.AddAsync("a", Step("fetch", "done"), CancellationToken.None);

        await items.DeleteAsync(UnownedScope, "a", CancellationToken.None);
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);

        Assert.Empty(await steps.ListAsync("a", CancellationToken.None));
    }
}
