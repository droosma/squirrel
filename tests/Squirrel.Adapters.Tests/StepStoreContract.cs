using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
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

    [Fact]
    public async Task Add_if_count_adds_only_when_the_item_has_that_many_results_of_the_step()
    {
        var (items, steps) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        await items.CreateIfAbsentAsync(Item("b"), CancellationToken.None);
        await steps.AddAsync("a", Step("fetch", "done"), CancellationToken.None);
        await steps.AddAsync("b", Step("fetch", "done"), CancellationToken.None);

        Assert.False(await steps.AddIfCountAsync("a", Step("answers", "done"), 1, CancellationToken.None));
        Assert.True(await steps.AddIfCountAsync("a", Step("answers", "done", "first"), 0, CancellationToken.None));
        Assert.False(await steps.AddIfCountAsync("a", Step("answers", "done", "late"), 0, CancellationToken.None));
        Assert.True(await steps.AddIfCountAsync("a", Step("answers", "done", "second"), 1, CancellationToken.None));
        Assert.False(await steps.AddIfCountAsync("missing", Step("answers", "done"), 0, CancellationToken.None));

        Assert.Equal(["run-1", "first", "second"], (await steps.ListAsync("a", CancellationToken.None)).Select(s => s.RunId));
        Assert.Equal(["a"], await steps.ListItemIdsAsync("answers", CancellationToken.None));
        Assert.Empty(await steps.ListItemIdsAsync("found", CancellationToken.None));
    }

    [Fact]
    public async Task Two_answers_on_two_things_of_one_post_at_the_same_moment_both_stay()
    {
        var answers = await AnswerTogetherAsync(("Dune", ThingAnswer.Yes), ("Emma", ThingAnswer.No));

        Assert.Equal([("Dune", "yes"), ("Emma", "no")], answers.Select(a => (a.Name, a.Answer)).Order());
        Assert.Equal([1L, 2L], answers.Select(a => a.Seq).Order());
    }

    [Fact]
    public async Task Of_two_answers_on_one_thing_at_the_same_moment_the_one_stored_last_counts()
    {
        var answers = await AnswerTogetherAsync(("Dune", ThingAnswer.Yes), ("Dune", ThingAnswer.No));

        Assert.Equal(2, Assert.Single(answers).Seq);
    }

    /// <summary>Two processes answer at once: each reads the history before one of them has written.</summary>
    private async Task<IReadOnlyList<ThingAnswer>> AnswerTogetherAsync(params (string Name, string Answer)[] given)
    {
        var (items, steps) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        var things = JsonSerializer.Serialize(new
        {
            things = new[] { "Dune", "Emma" }.Select(name => new { kind = "book", name, status = ToolStatus.Guess, url = "https://example.com/" + name }),
        }, SquirrelJson.Options);
        await steps.AddAsync("a", Step(PipelineSteps.Things, "done", result: things), CancellationToken.None);
        var meet = new Meeting(given.Length);
        var labels = new ThingLabels(new Dictionary<string, string> { ["book"] = "Books" });

        var outcomes = await Task.WhenAll(given.Select(g => Task.Run(() =>
            new CaptureService(items, new InMemoryProcessingQueue(), TimeProvider.System, NullLogger<CaptureService>.Instance, new MeetingSteps(steps, meet), thingLabels: labels)
                .AnswerThingAsync(UnownedScope, "a", new ThingAnswerRequest("book", g.Name, null, "https://example.com/" + g.Name, g.Answer), CancellationToken.None))));

        Assert.All(outcomes, o => Assert.Equal(ThingAnswerOutcome.Answered, o));
        var latest = (await steps.LatestStepsAsync(["a"], PipelineSteps.Answers, CancellationToken.None))["a"];
        return ThingAnswer.Of(latest);
    }

    /// <summary>Holds the first <paramref name="count"/> readers until all of them have read.</summary>
    private sealed class Meeting(int count)
    {
        private readonly TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int waiting;

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref waiting) == count)
            {
                all.SetResult();
            }

            return all.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class MeetingSteps(IStepStore inner, Meeting meeting) : IStepStore
    {
        public async Task<IReadOnlyList<CaptureStep>> ListAsync(string itemId, CancellationToken cancellationToken)
        {
            var list = await inner.ListAsync(itemId, cancellationToken);
            await meeting.ArriveAsync();
            return list;
        }

        public Task<bool> AddAsync(string itemId, CaptureStep step, CancellationToken cancellationToken) => inner.AddAsync(itemId, step, cancellationToken);

        public Task<bool> AddIfCountAsync(string itemId, CaptureStep step, int count, CancellationToken cancellationToken) =>
            inner.AddIfCountAsync(itemId, step, count, cancellationToken);

        public Task<IReadOnlyList<string>> ListItemIdsAsync(string step, CancellationToken cancellationToken) => inner.ListItemIdsAsync(step, cancellationToken);

        public Task<IReadOnlyDictionary<string, CaptureStep>> LatestStepsAsync(IReadOnlyCollection<string> itemIds, string step, CancellationToken cancellationToken) =>
            inner.LatestStepsAsync(itemIds, step, cancellationToken);

        public Task<IReadOnlyDictionary<string, CaptureStep>> LatestProblemStepsAsync(IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken) =>
            inner.LatestProblemStepsAsync(itemIds, cancellationToken);
    }
}
