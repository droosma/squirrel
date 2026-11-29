using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>A handler whose behavior a test sets. Counts its runs.</summary>
public sealed class FakeHandler(string step, string name, Func<PipelineContext, StepOutcome> run, Func<CaptureItem, bool>? canHandle = null, string version = "1")
    : IHandler
{
    public int Runs { get; private set; }

    public string Step => step;

    public string Name => name;

    public string Version => version;

    public bool CanHandle(CaptureItem item) => canHandle?.Invoke(item) ?? true;

    public Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        Runs++;
        return Task.FromResult(run(context));
    }
}

public class HandlerRegistryTests
{
    private static CaptureItem Item(string sourceType) =>
        new("a", 2, "https://example.com", null, null, null, sourceType, "captured", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [],
            null, "2026-11-01T00:00:00.000Z");

    [Fact]
    public void Picks_the_first_registered_handler_of_the_step_that_can_handle_the_item()
    {
        var reddit = new FakeHandler(PipelineSteps.Fetch, "RedditFetch", _ => throw new NotSupportedException(), i => i.SourceType == "reddit");
        var generic = new FakeHandler(PipelineSteps.Fetch, "GenericHttpFetch", _ => throw new NotSupportedException());
        var extract = new FakeHandler(PipelineSteps.Extract, "Readability", _ => throw new NotSupportedException());
        var registry = new HandlerRegistry([extract, reddit, generic]);

        Assert.Same(reddit, registry.Find(PipelineSteps.Fetch, Item("reddit")));
        Assert.Same(generic, registry.Find(PipelineSteps.Fetch, Item("web")));
        Assert.Same(extract, registry.Find(PipelineSteps.Extract, Item("reddit")));
        Assert.Null(registry.Find(PipelineSteps.Summarise, Item("web")));
    }

    [Fact]
    public void Registration_order_decides_between_two_matching_handlers()
    {
        var first = new FakeHandler(PipelineSteps.Fetch, "First", _ => throw new NotSupportedException());
        var second = new FakeHandler(PipelineSteps.Fetch, "Second", _ => throw new NotSupportedException());

        Assert.Same(first, new HandlerRegistry([first, second]).Find(PipelineSteps.Fetch, Item("web")));
        Assert.Same(second, new HandlerRegistry([second, first]).Find(PipelineSteps.Fetch, Item("web")));
    }
}

public class PipelineRunnerTests
{
    private const string Id = "a";
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryCaptureStore store = new();
    private readonly List<string> seenStatus = [];

    public PipelineRunnerTests() =>
        store.Items[Id] = new CaptureItem(Id, 2, "https://example.com/a", "Shared title", null, "note", "web", "captured", "2026-11-01T00:00:00.000Z",
            "2026-11-01T00:00:00.000Z", "pwa/1", null, [], ["x"], null, "2026-11-01T00:00:00.000Z");

    private FakeHandler Fetch(Func<PipelineContext, StepOutcome>? run = null) => new(PipelineSteps.Fetch, "GenericHttpFetch", run ?? (c =>
    {
        seenStatus.Add(store.Items[Id].Status);
        c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", "<p>page</p>");
        return StepOutcome.Done(new JsonObject { ["statusCode"] = 200 });
    }));

    private static FakeHandler Extract(Func<PipelineContext, StepOutcome>? run = null, string version = "1") => new(PipelineSteps.Extract, "Readability", run ?? (c =>
    {
        c.Title = "Page title";
        c.Text = "the main text";
        return StepOutcome.Done(new JsonObject { ["title"] = "Page title" }, "the main text");
    }), version: version);

    private static FakeHandler Summarise(Func<PipelineContext, StepOutcome>? run = null) => new(PipelineSteps.Summarise, "ClaudeCodeHeadless", run ?? (c =>
    {
        c.Summary = "Summary of " + c.Text + " / " + c.Title;
        return StepOutcome.Done(new JsonObject { ["summary"] = c.Summary });
    }));

    private PipelineRunner Runner(params IHandler[] handlers) =>
        new(new HandlerRegistry(handlers), store, store, new FixedTimeProvider(Now), new ListLogger<PipelineRunner>());

    private CaptureItem Stored => store.Items[Id];

    [Fact]
    public async Task A_full_run_records_every_step_and_ends_summarised_with_the_summary()
    {
        var result = await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(new PipelineResult(RunOutcome.Finished, CaptureStatus.Summarised), result);
        Assert.Equal(["processing"], seenStatus);
        Assert.Equal(CaptureStatus.Summarised, Stored.Status);
        Assert.Equal("Summary of the main text / Page title", Stored.Summary);
        Assert.Equal(
            [("fetch", "GenericHttpFetch", "1", "done"), ("extract", "Readability", "1", "done"), ("summarise", "ClaudeCodeHeadless", "1", "done")],
            Stored.Steps.Select(s => (s.Step, s.Handler, s.Version, s.Status)));
        Assert.All(Stored.Steps, s => Assert.Equal(("2026-11-29T12:00:00.000Z", "2026-11-29T12:00:00.000Z", (string?)null), (s.StartedAt!, s.FinishedAt!, s.Error)));
        Assert.Equal(["x"], Stored.Tags);
        Assert.Equal("note", Stored.Note);
    }

    [Fact]
    public async Task Extracted_text_goes_to_the_content_store_and_the_step_result_keeps_a_reference_and_the_length()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        var extract = Stored.Steps.Single(s => s.Step == "extract");
        Assert.Equal("""{"title":"Page title","contentRef":"extract/Readability/1","contentLength":13}""", JsonSerializer.Serialize(extract.Result));
        Assert.Equal([(Id, "extract/Readability/1", "the main text")], store.Contents);
    }

    [Theory]
    [InlineData(StepStatus.NeedsExtractor, CaptureStatus.NeedsExtractor)]
    [InlineData(StepStatus.Failed, CaptureStatus.Failed)]
    public async Task A_final_outcome_at_extract_sets_its_status_with_no_summary_and_stops(string stepStatus, string itemStatus)
    {
        var summarise = Summarise();

        var result = await Runner(Fetch(), Extract(_ => StepOutcome.Stop(stepStatus, "Thin content: 12 characters.", new JsonObject { ["textLength"] = 12 })), summarise)
            .RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(new PipelineResult(RunOutcome.Finished, itemStatus, "Thin content: 12 characters."), result);
        Assert.Equal(itemStatus, Stored.Status);
        Assert.Null(Stored.Summary);
        Assert.Equal(0, summarise.Runs);
        var extract = Stored.Steps[^1];
        Assert.Equal((stepStatus, "Thin content: 12 characters.", """{"textLength":12}"""), (extract.Status, extract.Error, JsonSerializer.Serialize(extract.Result)));
    }

    [Fact]
    public async Task An_auth_failure_at_summarise_sets_blocked_auth()
    {
        var result = await Runner(Fetch(), Extract(), Summarise(_ => StepOutcome.Stop(StepStatus.BlockedAuth, "Not logged in")))
            .RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(CaptureStatus.BlockedAuth, result.Status);
        Assert.Equal(CaptureStatus.BlockedAuth, Stored.Status);
        Assert.Null(Stored.Summary);
    }

    [Fact]
    public async Task A_handler_that_throws_records_a_failed_step_keeps_processing_and_returns_transient()
    {
        var extract = Extract();

        var result = await Runner(Fetch(_ => throw new HttpRequestException("HTTP 503")), extract, Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(new PipelineResult(RunOutcome.Transient, Error: "fetch: HTTP 503"), result);
        Assert.Equal(CaptureStatus.Processing, Stored.Status);
        Assert.Equal(("fetch", "failed", "HTTP 503"), (Stored.Steps.Single().Step, Stored.Steps.Single().Status, Stored.Steps.Single().Error));
        Assert.Equal(0, extract.Runs);
    }

    [Fact]
    public async Task A_rerun_replaces_the_result_of_the_same_handler_version_and_keeps_other_versions()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        await Runner(Fetch(), Extract(version: "2"), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(
            ["fetch/1", "extract/1", "summarise/1", "extract/2"],
            Stored.Steps.Select(s => s.Step + "/" + s.Version));
    }

    [Fact]
    public async Task A_transient_failure_then_success_leaves_one_done_entry()
    {
        var fail = true;
        var fetch = Fetch(c => fail ? throw new TimeoutException("slow") : Fetch().RunAsync(c, CancellationToken.None).Result);

        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        fail = false;
        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(["done", "done", "done"], Stored.Steps.Select(s => s.Status));
        Assert.Equal(CaptureStatus.Summarised, Stored.Status);
    }

    [Fact]
    public async Task No_handler_for_a_step_sets_needs_extractor()
    {
        var result = await Runner(Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(CaptureStatus.NeedsExtractor, result.Status);
        Assert.Equal(("fetch", "none", "needs-extractor"), (Stored.Steps.Single().Step, Stored.Steps.Single().Handler, Stored.Steps.Single().Status));
        Assert.Contains("web", Stored.Steps.Single().Error);
    }

    [Fact]
    public async Task Summarise_without_a_summary_fails_the_item()
    {
        var result = await Runner(Fetch(), Extract(), Summarise(_ => StepOutcome.Done([]))).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(CaptureStatus.Failed, result.Status);
        Assert.Equal(("pipeline", "failed"), (Stored.Steps[^1].Step, Stored.Steps[^1].Status));
    }

    [Fact]
    public async Task From_step_summarise_reuses_the_stored_text_and_runs_only_the_summary()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        var fetch = Fetch();
        var extract = Extract();

        var result = await Runner(fetch, extract, Summarise(c =>
        {
            c.Summary = "again: " + c.Text + " / " + c.Title;
            return StepOutcome.Done([]);
        })).RunAsync(Stored, PipelineSteps.Summarise, CancellationToken.None);

        Assert.Equal(CaptureStatus.Summarised, result.Status);
        Assert.Equal((0, 0), (fetch.Runs, extract.Runs));
        Assert.Equal("again: the main text / Page title", Stored.Summary);
    }

    [Fact]
    public async Task From_step_summarise_without_stored_text_runs_every_step()
    {
        var fetch = Fetch();

        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, PipelineSteps.Summarise, CancellationToken.None);

        Assert.Equal(1, fetch.Runs);
        Assert.Equal(CaptureStatus.Summarised, Stored.Status);
    }

    [Fact]
    public async Task An_item_deleted_during_the_run_is_not_created_again()
    {
        var item = Stored;
        var fetch = Fetch(c =>
        {
            _ = store.DeleteAsync(Id, CancellationToken.None);
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", "x");
            return StepOutcome.Done([]);
        });

        var result = await Runner(fetch, Extract(), Summarise()).RunAsync(item, null, CancellationToken.None);

        Assert.Equal(RunOutcome.ItemGone, result.Outcome);
        Assert.Empty(store.Items);
        Assert.Empty(store.Contents);
    }

    [Fact]
    public async Task A_run_for_a_deleted_item_writes_nothing()
    {
        var item = Stored;
        store.Items.Clear();
        var fetch = Fetch();

        Assert.Equal(RunOutcome.ItemGone, (await Runner(fetch, Extract(), Summarise()).RunAsync(item, null, CancellationToken.None)).Outcome);
        Assert.Equal(0, fetch.Runs);
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Mark_failed_sets_failed_with_a_pipeline_step_that_says_why()
    {
        Assert.True(await Runner().MarkFailedAsync(Id, "Stopped after 6 attempts.", CancellationToken.None));
        Assert.False(await Runner().MarkFailedAsync("missing", "x", CancellationToken.None));

        Assert.Equal(CaptureStatus.Failed, Stored.Status);
        Assert.Equal(("pipeline", "Worker", "failed", "Stopped after 6 attempts."), (Stored.Steps[0].Step, Stored.Steps[0].Handler, Stored.Steps[0].Status, Stored.Steps[0].Error));
    }
}

public class CaptureItemStepTests
{
    private static CaptureStep Step(string step, string version, string status) => new(step, "H", version, status, null, null, null, null);

    [Fact]
    public void With_step_replaces_the_same_step_handler_and_version_in_place_and_adds_others()
    {
        var item = new CaptureItem("a", 2, "u", null, null, null, "web", "captured", "t", "t", "c", null, [Step("fetch", "1", "failed"), Step("extract", "1", "done")], [],
            null, "t");

        var replaced = item.WithStep(Step("fetch", "1", "done"));
        var added = item.WithStep(Step("fetch", "2", "done"));

        Assert.Equal(["fetch/1/done", "extract/1/done"], replaced.Steps.Select(s => $"{s.Step}/{s.Version}/{s.Status}"));
        Assert.Equal(["fetch/1/failed", "extract/1/done", "fetch/2/done"], added.Steps.Select(s => $"{s.Step}/{s.Version}/{s.Status}"));
        Assert.Equal(2, item.Steps.Count);
    }

    [Fact]
    public void With_pipeline_fields_takes_only_status_summary_and_steps()
    {
        var item = new CaptureItem("a", 2, "u", "t", null, "n", "web", "captured", "t", "t", "c", null, [], ["x"], null, "t");
        var source = item with { Status = "summarised", Summary = "s", Steps = [Step("fetch", "1", "done")], Note = "other", Tags = [], Url = "v" };

        var result = item.WithPipelineFields(source);

        Assert.Equal(item with { Status = "summarised", Summary = "s", Steps = source.Steps }, result);
    }
}
