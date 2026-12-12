using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>A handler whose behavior a test sets. Counts its runs.</summary>
public sealed class FakeHandler(
    string step, string name, Func<PipelineContext, StepOutcome> run, Func<CaptureItem, bool>? canHandle = null, string version = "1",
    IReadOnlyList<string>? inputs = null, IReadOnlyList<string>? outputs = null, string configuration = "")
    : IHandler
{
    public int Runs { get; private set; }

    public string Step => step;

    public string Name => name;

    public string Version => version;

    public string Configuration => configuration;

    public IReadOnlyList<string> Inputs => inputs ?? [];

    public IReadOnlyList<string> Outputs => outputs ?? [];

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
    public void The_plan_has_every_step_in_order_with_the_first_registered_handler_that_can_handle_the_item()
    {
        var reddit = new FakeHandler(PipelineSteps.Fetch, "RedditFetch", _ => throw new NotSupportedException(), i => i.SourceType == "reddit");
        var generic = new FakeHandler(PipelineSteps.Fetch, "GenericHttpFetch", _ => throw new NotSupportedException());
        var extract = new FakeHandler(PipelineSteps.Extract, "Readability", _ => throw new NotSupportedException());
        var registry = new HandlerRegistry([extract, reddit, generic]);

        Assert.Equal([("fetch", reddit), ("extract", extract), ("summarise", (IHandler?)null)], registry.Plan(Item("reddit")).Select(p => (p.Step, p.Handler)));
        Assert.Same(generic, registry.Plan(Item("web"))[0].Handler);
    }

    [Fact]
    public void Registration_order_decides_between_two_matching_handlers()
    {
        var first = new FakeHandler(PipelineSteps.Fetch, "First", _ => throw new NotSupportedException());
        var second = new FakeHandler(PipelineSteps.Fetch, "Second", _ => throw new NotSupportedException());

        Assert.Same(first, new HandlerRegistry([first, second]).Plan(Item("web"))[0].Handler);
        Assert.Same(second, new HandlerRegistry([second, first]).Plan(Item("web"))[0].Handler);
    }

    [Fact]
    public void A_registry_with_its_own_step_order_plans_only_those_steps()
    {
        var extract = new FakeHandler(PipelineSteps.Extract, "Readability", _ => throw new NotSupportedException());

        Assert.Equal(["extract"], new HandlerRegistry([extract], [PipelineSteps.Extract]).Plan(Item("web")).Select(p => p.Step));
    }
}

public class StepConfigTests
{
    private static FakeHandler Handler(string name = "H", string version = "1", string configuration = "") =>
        new(PipelineSteps.Fetch, name, _ => throw new NotSupportedException(), version: version, configuration: configuration);

    [Fact]
    public void The_config_hash_is_16_lowercase_hex_characters_of_sha256_over_name_version_and_configuration()
    {
        // SHA-256 of "H\n1\nmodel=a" (docs/pipeline-contract.md).
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("H\n1\nmodel=a"u8))[..16];

        Assert.Equal(expected, StepConfig.Hash(Handler(configuration: "model=a")));
        Assert.Matches("^[0-9a-f]{16}$", StepConfig.Hash(Handler()));
    }

    [Fact]
    public void Name_version_and_configuration_each_change_the_hash()
    {
        var hashes = new[] { Handler(), Handler(name: "G"), Handler(version: "2"), Handler(configuration: "model=b") }.Select(StepConfig.Hash);

        Assert.Equal(4, hashes.Distinct().Count());
        Assert.Equal(StepConfig.Hash(Handler()), StepConfig.Hash(Handler()));
    }
}

public class PipelineRunnerRunTests
{
    private static readonly CaptureItem Item = new("a", 2, "https://example.com/a", "Shared", null, null, "web", "captured", "t", "t", "c", null, [], [], null, "t");

    private static (PipelineRunner Runner, InMemoryCaptureStore Store) Build(params IHandler[] handlers)
    {
        var store = new InMemoryCaptureStore();
        store.Items[Item.Id] = Item;
        var runner = new PipelineRunner(new HandlerRegistry(handlers, [PipelineSteps.Extract, PipelineSteps.Summarise]), store, store, store,
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);
        return (runner, store);
    }

    [Fact]
    public async Task A_finished_run_stores_summary_links_and_display_title()
    {
        ItemLink[] links = [new("https://b", LinkStatus.Confirmed, "repo")];
        var (runner, store) = Build(
            new FakeHandler(PipelineSteps.Extract, "E", c => { c.Title = "page"; c.Links = links; return StepOutcome.Done([]); }),
            new FakeHandler(PipelineSteps.Summarise, "S", c => { c.Summary = "sum"; return StepOutcome.Done([]); }));

        store.Items[Item.Id] = Item with { Summary = "old", Links = [new("https://old", LinkStatus.Confirmed, "old")] };

        var result = await runner.RunAsync(store.Items[Item.Id], null, CancellationToken.None);

        Assert.Equal(RunOutcome.Finished, result.Outcome);
        var stored = store.Items[Item.Id];
        Assert.Equal((CaptureStatus.Summarised, "sum", "repo"), (stored.Status, stored.Summary, stored.DisplayTitle));
        Assert.Equal(links, stored.Links);
        Assert.Equal(2, store.History.Count);
    }

    [Fact]
    public async Task A_run_after_the_summarise_step_keeps_the_stored_summary_and_links()
    {
        var store = new InMemoryCaptureStore();
        ItemLink[] links = [new("https://old", LinkStatus.Confirmed, "old")];
        store.Items[Item.Id] = Item with { Summary = "old", Links = links };
        var runner = new PipelineRunner(
            new HandlerRegistry([new FakeHandler(PipelineSteps.Summarise, "S", _ => StepOutcome.Done([])), new FakeHandler(PipelineSteps.Links, "L", _ => StepOutcome.Done([]))],
                [PipelineSteps.Summarise, PipelineSteps.Links]),
            store, store, store, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);

        await runner.RunAsync(store.Items[Item.Id], PipelineSteps.Links, CancellationToken.None);

        var stored = store.Items[Item.Id];
        Assert.Equal((CaptureStatus.Summarised, "old"), (stored.Status, stored.Summary));
        Assert.Equal(links, stored.Links);
    }

    [Fact]
    public async Task A_run_with_a_stored_summary_and_an_early_step_resumes_at_the_requested_step()
    {
        var store = new InMemoryCaptureStore();
        store.Items[Item.Id] = Item with { Summary = "old" };
        var ran = new List<string>();
        FakeHandler Step(string name) => new(name, name, _ => { ran.Add(name); return StepOutcome.Done([]); });
        var runner = new PipelineRunner(
            new HandlerRegistry([Step(PipelineSteps.Extract), Step(PipelineSteps.Summarise), Step(PipelineSteps.Links)], [PipelineSteps.Extract, PipelineSteps.Summarise, PipelineSteps.Links]),
            store, store, store, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);

        await runner.RunAsync(store.Items[Item.Id], PipelineSteps.Links, CancellationToken.None);

        Assert.Equal([PipelineSteps.Links], ran);
    }

    [Fact]
    public async Task A_run_after_the_summarise_step_with_no_stored_summary_starts_at_the_first_step()
    {
        var store = new InMemoryCaptureStore();
        store.Items[Item.Id] = Item with { Status = CaptureStatus.BlockedAuth };
        var ran = new List<string>();
        FakeHandler Step(string name) => new(name, name, _ => { ran.Add(name); return StepOutcome.Done([]); });
        var runner = new PipelineRunner(
            new HandlerRegistry([Step(PipelineSteps.Summarise), Step(PipelineSteps.Links)], [PipelineSteps.Summarise, PipelineSteps.Links]),
            store, store, store, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);

        await runner.RunAsync(store.Items[Item.Id], PipelineSteps.Links, CancellationToken.None);

        Assert.Equal([PipelineSteps.Summarise, PipelineSteps.Links], ran);
    }

    [Fact]
    public async Task A_run_from_links_with_no_stored_summary_starts_at_the_first_step_even_when_other_steps_precede_summarise()
    {
        var store = new InMemoryCaptureStore();
        store.Items[Item.Id] = Item with { Status = CaptureStatus.BlockedAuth };
        var ran = new List<string>();
        FakeHandler Step(string name) => new(name, name, _ => { ran.Add(name); return StepOutcome.Done([]); });
        var runner = new PipelineRunner(
            new HandlerRegistry([Step(PipelineSteps.Extract), Step(PipelineSteps.Summarise), Step(PipelineSteps.Links)], [PipelineSteps.Extract, PipelineSteps.Summarise, PipelineSteps.Links]),
            store, store, store, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);

        await runner.RunAsync(store.Items[Item.Id], PipelineSteps.Links, CancellationToken.None);

        Assert.Equal(PipelineSteps.Extract, ran[0]);
    }

    private sealed class RejectingContent : IContentStore
    {
        public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task A_content_save_that_finds_no_item_ends_the_run()
    {
        var store = new InMemoryCaptureStore();
        store.Items[Item.Id] = Item;
        var runner = new PipelineRunner(
            new HandlerRegistry([new FakeHandler(PipelineSteps.Extract, "E", c => { c.Text = "t"; return StepOutcome.Done([]); })], [PipelineSteps.Extract]),
            store, new RejectingContent(), store, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);

        Assert.Equal(RunOutcome.ItemGone, (await runner.RunAsync(Item, null, CancellationToken.None)).Outcome);
        Assert.Empty(store.History);
    }

    [Fact]
    public async Task A_step_without_a_handler_needs_an_extractor()
    {
        var (runner, store) = Build(new FakeHandler(PipelineSteps.Extract, "E", _ => StepOutcome.Done([]), _ => false));

        await runner.RunAsync(Item, null, CancellationToken.None);

        Assert.Equal(CaptureStatus.NeedsExtractor, store.Items[Item.Id].Status);
    }

    [Fact]
    public async Task A_deleted_item_is_gone()
    {
        var (runner, store) = Build();
        store.Items.Clear();

        Assert.Equal(RunOutcome.ItemGone, (await runner.RunAsync(Item, null, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task A_throwing_handler_is_a_transient_failure()
    {
        var (runner, store) = Build(new FakeHandler(PipelineSteps.Extract, "E", _ => throw new InvalidOperationException("boom")));

        var result = await runner.RunAsync(Item, null, CancellationToken.None);

        Assert.Equal((RunOutcome.Transient, "extract: boom"), (result.Outcome, result.Error));
        Assert.Equal("boom", store.History.Single().Step.Error);
    }
}

public class DisplayTitleTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_title_gives_null(string? extracted) => Assert.Null(PipelineRunner.DisplayTitleFor(null, null, extracted));

    [Fact]
    public void The_summary_title_wins_over_the_extracted_title_and_a_blank_one_does_not()
    {
        Assert.Equal("Summary", PipelineRunner.DisplayTitleFor(null, " Summary ", "page"));
        Assert.Equal("page", PipelineRunner.DisplayTitleFor(null, "   ", "page"));
        Assert.Equal("page", PipelineRunner.DisplayTitleFor(null, null, "page"));
        Assert.Null(PipelineRunner.DisplayTitleFor(null, "", null));
    }

    [Fact]
    public void The_first_confirmed_link_title_wins_over_the_extracted_title()
    {
        ItemLink[] links = [new("https://a", "rejected", "skip"), new("https://b", LinkStatus.Confirmed, "repo")];
        Assert.Equal("repo", PipelineRunner.DisplayTitleFor(links, "summary", "page"));
        Assert.Equal("page", PipelineRunner.DisplayTitleFor(links[..1], null, " page "));
    }

    [Fact]
    public void A_title_cut_does_not_split_a_surrogate_pair()
    {
        Assert.Equal(new string('t', 199), PipelineRunner.DisplayTitleFor(null, null, new string('t', 199) + "😀tail"));
    }
}

public class PipelineContextTests
{
    private static readonly CaptureItem Item = new("a", 2, "https://example.com/a", "Shared", null, null, "web", "captured", "t", "t", "c", null, [], [], null, "t");

    [Fact]
    public void Typed_properties_are_views_on_the_artifacts()
    {
        var context = new PipelineContext(Item)
        {
            Page = new FetchedPage(new Uri("https://example.com/final"), "text/html", "<p>x</p>"),
            Text = "text",
            Title = null,
        };

        Assert.Equal("<p>x</p>", context.Get(Artifacts.Html));
        Assert.Equal("""{"finalUrl":"https://example.com/final","contentType":"text/html"}""", context.Get(Artifacts.Page));
        Assert.Equal(new FetchedPage(new Uri("https://example.com/final"), "text/html", "<p>x</p>"), context.Page);
        Assert.Equal("text", context.Get(Artifacts.Text));
        Assert.Equal("", context.Get(Artifacts.Title));
        Assert.Null(context.Title);
    }

    [Fact]
    public void A_null_page_or_text_cannot_be_set()
    {
        var context = new PipelineContext(Item);

        Assert.Throws<ArgumentNullException>(() => context.Page = null);
        Assert.Throws<ArgumentNullException>(() => context.Text = null);
    }

    [Fact]
    public void An_empty_context_has_no_page_text_or_title()
    {
        var context = new PipelineContext(Item);

        Assert.Equal((null, null, null), (context.Page, context.Text, context.Title));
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
    }), outputs: [Artifacts.Html, Artifacts.Page], configuration: "fetch-config");

    private static FakeHandler Extract(Func<PipelineContext, StepOutcome>? run = null, string version = "1") => new(PipelineSteps.Extract, "Readability", run ?? (c =>
    {
        c.Title = "Page title from " + c.Page!.Html;
        c.Text = "the main text";
        return StepOutcome.Done(new JsonObject { ["title"] = "Page title" });
    }), version: version, inputs: [Artifacts.Html, Artifacts.Page], outputs: [Artifacts.Text, Artifacts.Title]);

    private static FakeHandler Summarise(Func<PipelineContext, StepOutcome>? run = null) => new(PipelineSteps.Summarise, "ClaudeCodeHeadless", run ?? (c =>
    {
        c.Summary = "Summary of " + c.Text + " / " + c.Title;
        return StepOutcome.Done(new JsonObject { ["summary"] = c.Summary });
    }), inputs: [Artifacts.Text, Artifacts.Title]);

    private PipelineRunner Runner(params IHandler[] handlers) => Runner(new HandlerRegistry(handlers));

    private readonly ListLogger<PipelineRunner> log = new();

    private PipelineRunner Runner(HandlerRegistry registry) => new(registry, store, store, store, new FixedTimeProvider(Now), log);

    private List<CaptureStep> History => store.History.Where(h => h.ItemId == Id).Select(h => h.Step).ToList();

    private string? Artifact(string name) => store.Contents.Where(c => c.ItemId == Id && c.Name == name).Select(c => c.Text).SingleOrDefault();

    private CaptureItem Stored => store.Items[Id];

    [Fact]
    public async Task A_full_run_records_every_step_and_ends_summarised_with_the_summary()
    {
        var result = await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(new PipelineResult(RunOutcome.Finished, CaptureStatus.Summarised), result);
        Assert.Equal(["processing"], seenStatus);
        Assert.Equal(CaptureStatus.Summarised, Stored.Status);
        Assert.Equal("Summary of the main text / Page title from <p>page</p>", Stored.Summary);
        Assert.Equal(
            [("fetch", "GenericHttpFetch", "1", "done"), ("extract", "Readability", "1", "done"), ("summarise", "ClaudeCodeHeadless", "1", "done")],
            History.Select(s => (s.Step, s.Handler, s.Version, s.Status)));
        Assert.All(History, s => Assert.Equal(("2026-11-29T12:00:00.000Z", "2026-11-29T12:00:00.000Z", (string?)null), (s.StartedAt!, s.FinishedAt!, s.Error)));
        Assert.Equal(["x"], Stored.Tags);
        Assert.Equal("note", Stored.Note);
    }

    [Fact]
    public async Task The_links_step_runs_after_the_summary_and_its_links_go_into_the_item()
    {
        var links = new FakeHandler(PipelineSteps.Links, "GitHubLinks", c =>
        {
            c.Links = [new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")];
            return StepOutcome.Done(new JsonObject());
        }, inputs: [Artifacts.Text, Artifacts.Title]);

        var result = await Runner(Fetch(), Extract(), Summarise(), links).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(new PipelineResult(RunOutcome.Finished, CaptureStatus.Summarised), result);
        Assert.Equal([new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")], Stored.Links);
        Assert.Equal("links", History[^1].Step);
    }

    private static FakeHandler ConfirmedLink() => new(PipelineSteps.Links, "GitHubLinks", c =>
    {
        c.Links = [new ItemLink("https://github.com/a/b", "guess", "x/guess"), new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")];
        return StepOutcome.Done(new JsonObject());
    }, inputs: [Artifacts.Text, Artifacts.Title]);

    [Fact]
    public async Task The_display_title_is_the_first_confirmed_link_title()
    {
        await Runner(Fetch(), Extract(), Summarise(), ConfirmedLink()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal("a/b", Stored.DisplayTitle);
    }

    [Fact]
    public async Task Without_a_confirmed_link_the_display_title_is_the_extracted_title_cut_to_200_characters()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        Assert.Equal("Page title from <p>page</p>", Stored.DisplayTitle);

        var longTitle = Extract(c =>
        {
            c.Title = "  " + new string('x', 300) + "  ";
            c.Text = "t";
            return StepOutcome.Done(new JsonObject());
        });
        await Runner(Fetch(), longTitle, Summarise()).RunAsync(Stored, null, CancellationToken.None);
        Assert.Equal(new string('x', 200), Stored.DisplayTitle);
    }

    [Fact]
    public async Task With_no_link_and_no_title_the_display_title_is_null()
    {
        var noTitle = Extract(c =>
        {
            c.Text = "t";
            return StepOutcome.Done(new JsonObject());
        });
        store.Items[Id] = Stored with { DisplayTitle = "old" };

        await Runner(Fetch(), noTitle, Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Null(Stored.DisplayTitle);
    }

    [Fact]
    public async Task A_run_from_the_links_step_updates_the_display_title()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        await Runner(Fetch(), Extract(), Summarise(), ConfirmedLink()).RunAsync(Stored, PipelineSteps.Links, CancellationToken.None);

        Assert.Equal("a/b", Stored.DisplayTitle);
    }

    [Fact]
    public async Task A_run_from_the_links_step_uses_the_stored_summary_title()
    {
        var withTitle = Summarise(c =>
        {
            c.Summary = "S";
            c.Set(Artifacts.SummaryTitle, "What it is about");
            return StepOutcome.Done(new JsonObject());
        });
        await Runner(Fetch(), Extract(), withTitle).RunAsync(Stored, null, CancellationToken.None);
        Assert.Equal("What it is about", Stored.DisplayTitle);
        var other = new FakeHandler(PipelineSteps.Links, "GitHubLinks", _ => StepOutcome.Done(new JsonObject()));

        await Runner(Fetch(), Extract(), Summarise(), other).RunAsync(Stored, PipelineSteps.Links, CancellationToken.None);

        Assert.Equal("What it is about", Stored.DisplayTitle);
    }

    [Fact]
    public async Task A_run_from_the_links_step_keeps_the_summary_and_stores_the_links()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        var summary = Stored.Summary;
        var links = new FakeHandler(PipelineSteps.Links, "GitHubLinks", c =>
        {
            c.Links = [new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")];
            return StepOutcome.Done(new JsonObject());
        });

        var result = await Runner(Fetch(), Extract(), Summarise(), links).RunAsync(Stored, PipelineSteps.Links, CancellationToken.None);

        Assert.Equal(new PipelineResult(RunOutcome.Finished, CaptureStatus.Summarised), result);
        Assert.NotNull(summary);
        Assert.Equal(summary, Stored.Summary);
        Assert.Equal([new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")], Stored.Links);
    }

    [Fact]
    public async Task New_links_replace_the_links_of_an_earlier_run()
    {
        store.Items[Id] = Stored with { Links = [new ItemLink("https://github.com/old/old", "guess", "old/old")] };
        var links = new FakeHandler(PipelineSteps.Links, "GitHubLinks", c =>
        {
            c.Links = [new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")];
            return StepOutcome.Done(new JsonObject());
        });

        await Runner(Fetch(), Extract(), Summarise(), links).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal([new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")], Stored.Links);
    }

    [Fact]
    public async Task A_links_step_that_leaves_links_null_keeps_the_stored_links()
    {
        var old = new ItemLink("https://github.com/old/old", "guess", "old/old");
        store.Items[Id] = Stored with { Links = [old] };
        var links = new FakeHandler(PipelineSteps.Links, "GitHubLinks", c => StepOutcome.Done(new JsonObject()));

        await Runner(Fetch(), Extract(), Summarise(), links).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal([old], Stored.Links);
    }

    [Fact]
    public async Task The_log_has_one_line_per_step_and_a_warning_for_a_transient_failure_and_a_note_for_a_missing_artifact()
    {
        await Runner(Fetch(), Extract(c => StepOutcome.Stop(StepStatus.NeedsExtractor, "Thin content."))).RunAsync(Stored, null, CancellationToken.None);
        await Runner(Fetch(_ => throw new HttpRequestException("HTTP 503"))).RunAsync(Stored, null, CancellationToken.None);
        store.Contents.Clear();
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, PipelineSteps.Summarise, CancellationToken.None);

        var lines = log.Entries.Select(e => (e.Level, e.Message)).ToList();
        Assert.Matches(@"^a fetch GenericHttpFetch v1: done in \d+ ms$", lines[0].Message);
        Assert.Matches(@"^a extract Readability v1: needs-extractor in \d+ ms: Thin content\.$", lines[1].Message);
        Assert.Equal(LogLevel.Information, lines[1].Level);
        Assert.Matches(@"^a fetch GenericHttpFetch v1: transient failure after \d+ ms: HTTP 503$", lines[2].Message);
        Assert.Equal(LogLevel.Warning, lines[2].Level);
        Assert.Equal("a: artifact text is not stored; the run starts at the first step instead of summarise.", lines[3].Message);
    }

    [Fact]
    public async Task A_run_without_a_links_step_keeps_the_links_of_an_earlier_run()
    {
        store.Items[Id] = Stored with { Links = [new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")] };

        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal([new ItemLink("https://github.com/a/b", LinkStatus.Confirmed, "a/b")], Stored.Links);
    }

    [Fact]
    public async Task Without_a_links_handler_the_plan_has_no_links_step_and_the_item_has_no_links()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Null(Stored.Links);
        Assert.DoesNotContain(History, s => s.Step == "links");
    }

    [Fact]
    public async Task The_outputs_of_done_steps_go_to_the_content_store_as_artifacts()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(["page.html", "page.json", "text", "title"], store.Contents.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal("<p>page</p>", Artifact(Artifacts.Html));
        Assert.Equal("""{"finalUrl":"https://example.com/a","contentType":"text/html"}""", Artifact(Artifacts.Page));
        Assert.Equal("the main text", Artifact(Artifacts.Text));
        Assert.Equal("Page title from <p>page</p>", Artifact(Artifacts.Title));
    }

    [Fact]
    public async Task A_step_that_does_not_finish_done_stores_none_of_its_outputs()
    {
        await Runner(Fetch(), Extract(c =>
        {
            c.Text = "thin";
            return StepOutcome.Stop(StepStatus.NeedsExtractor, "Thin content.");
        }), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Null(Artifact(Artifacts.Text));
        Assert.NotNull(Artifact(Artifacts.Html));
    }

    [Fact]
    public async Task Every_result_goes_to_the_history_with_one_run_id_per_run_and_the_config_hash()
    {
        var fetch = Fetch();
        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(6, History.Count);
        Assert.Equal(2, History.Select(s => s.RunId).Distinct().Count());
        Assert.All(History.Take(3), s => Assert.Equal(History[0].RunId, s.RunId));
        Assert.Equal(StepConfig.Hash(fetch), History[0].ConfigHash);
    }

    [Fact]
    public async Task Pipeline_results_have_a_run_id_and_no_config_hash()
    {
        await Runner(Fetch(), Extract(), Summarise(_ => StepOutcome.Done([]))).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(("pipeline", (string?)null), (History[^1].Step, History[^1].ConfigHash));
        Assert.Equal(History[0].RunId, History[^1].RunId);
    }

    [Fact]
    public async Task A_plan_without_a_summarise_step_ends_processed_without_a_summary()
    {
        var result = await Runner(new HandlerRegistry([Fetch(), Extract()], [PipelineSteps.Fetch, PipelineSteps.Extract])).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(new PipelineResult(RunOutcome.Finished, CaptureStatus.Processed), result);
        Assert.Equal((CaptureStatus.Processed, (string?)null), (Stored.Status, Stored.Summary));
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
        var extract = History[^1];
        Assert.Equal((stepStatus, "Thin content: 12 characters.", """{"textLength":12}"""), (extract.Status, extract.Error, JsonSerializer.Serialize(extract.Result)));
    }

    [Fact]
    public async Task The_summary_is_stored_when_a_later_step_throws()
    {
        var links = new FakeHandler(PipelineSteps.Links, "GitHubLinks", _ => throw new InvalidOperationException("boom"));

        var result = await Runner(Fetch(), Extract(), Summarise(), links).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(RunOutcome.Transient, result.Outcome);
        Assert.Equal("Summary of the main text / Page title from <p>page</p>", Stored.Summary);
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
        Assert.Equal(("fetch", "failed", "HTTP 503"), (History.Single().Step, History.Single().Status, History.Single().Error));
        Assert.Equal(0, extract.Runs);
    }

    [Fact]
    public async Task A_rerun_adds_to_the_history_and_keeps_other_versions()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        await Runner(Fetch(), Extract(version: "2"), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(
            ["fetch/1", "extract/1", "summarise/1", "fetch/1", "extract/1", "summarise/1", "fetch/1", "extract/2", "summarise/1"],
            History.Select(s => s.Step + "/" + s.Version));
    }

    [Fact]
    public async Task A_transient_failure_then_success_keeps_both_results_in_the_history()
    {
        var fail = true;
        var fetch = Fetch(c => fail ? throw new TimeoutException("slow") : Fetch().RunAsync(c, CancellationToken.None).Result);

        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        fail = false;
        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(["failed", "done", "done", "done"], History.Select(s => s.Status));
        Assert.Equal(CaptureStatus.Summarised, Stored.Status);
    }

    [Fact]
    public async Task No_handler_for_a_step_sets_needs_extractor()
    {
        var result = await Runner(Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(CaptureStatus.NeedsExtractor, result.Status);
        Assert.Equal(("fetch", "none", "needs-extractor"), (History.Single().Step, History.Single().Handler, History.Single().Status));
        Assert.Contains("web", History.Single().Error);
    }

    [Fact]
    public async Task Summarise_without_a_summary_fails_the_item()
    {
        var result = await Runner(Fetch(), Extract(), Summarise(_ => StepOutcome.Done([]))).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(CaptureStatus.Failed, result.Status);
        Assert.Equal(("pipeline", "failed"), (History[^1].Step, History[^1].Status));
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
        Assert.Equal("again: the main text / Page title from <p>page</p>", Stored.Summary);
    }

    private readonly List<RunProgress?> seenProgress = [];

    private IReadOnlyList<IHandler> SpyingPlan(Func<PipelineContext, StepOutcome>? extractRun = null) =>
    [
        Fetch(c =>
        {
            seenProgress.Add(Stored.Progress);
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", "<p>page</p>");
            return StepOutcome.Done([]);
        }),
        Extract(extractRun ?? (c =>
        {
            seenProgress.Add(Stored.Progress);
            c.Title = "t";
            c.Text = "the main text";
            return StepOutcome.Done([]);
        })),
        Summarise(c =>
        {
            seenProgress.Add(Stored.Progress);
            c.Summary = "s";
            return StepOutcome.Done([]);
        }),
        new FakeHandler(PipelineSteps.Links, "GitHubLinks", _ =>
        {
            seenProgress.Add(Stored.Progress);
            return StepOutcome.Done([]);
        }, inputs: [Artifacts.Text, Artifacts.Title]),
    ];

    [Fact]
    public async Task Progress_names_the_running_step_and_is_cleared_with_the_final_status()
    {
        await Runner(SpyingPlan().ToArray()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal([new("fetch", 1, 4), new("extract", 2, 4), new("summarise", 3, 4), new("links", 4, 4)], seenProgress);
        Assert.Equal((CaptureStatus.Summarised, (RunProgress?)null), (Stored.Status, Stored.Progress));
    }

    [Fact]
    public async Task A_failed_step_clears_progress_with_the_failed_status()
    {
        await Runner(SpyingPlan(_ => StepOutcome.Stop(StepStatus.Failed, "boom", [])).ToArray()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal((CaptureStatus.Failed, (RunProgress?)null), (Stored.Status, Stored.Progress));
    }

    [Fact]
    public async Task Mark_failed_clears_progress()
    {
        store.Items[Id] = Stored with { Progress = new RunProgress("fetch", 1, 4) };

        await Runner().MarkFailedAsync(Id, "x", CancellationToken.None);

        Assert.Null(Stored.Progress);
    }

    [Fact]
    public async Task A_run_from_step_summarise_reports_index_3_of_4()
    {
        await Runner(SpyingPlan().ToArray()).RunAsync(Stored, null, CancellationToken.None);
        seenProgress.Clear();

        await Runner(SpyingPlan().ToArray()).RunAsync(Stored, PipelineSteps.Summarise, CancellationToken.None);

        Assert.Equal([new("summarise", 3, 4), new("links", 4, 4)], seenProgress);
    }

    [Fact]
    public async Task From_step_extract_reuses_the_stored_page_and_runs_extract_and_summarise()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        var fetch = Fetch();
        var extract = Extract();

        var result = await Runner(fetch, extract, Summarise()).RunAsync(Stored, PipelineSteps.Extract, CancellationToken.None);

        Assert.Equal(CaptureStatus.Summarised, result.Status);
        Assert.Equal((0, 1), (fetch.Runs, extract.Runs));
        Assert.Equal(["extract", "summarise"], History.Skip(3).Select(s => s.Step));
    }

    [Fact]
    public async Task From_step_summarise_needs_every_input_else_it_runs_every_step()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        store.Contents.RemoveAll(c => c.Name == Artifacts.Title);
        var fetch = Fetch();

        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, PipelineSteps.Summarise, CancellationToken.None);

        Assert.Equal(1, fetch.Runs);
    }

    [Fact]
    public async Task A_resume_needs_only_the_inputs_that_earlier_steps_write()
    {
        await Runner(Fetch(), Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        store.Contents.RemoveAll(c => c.Name is Artifacts.Text or Artifacts.Title);
        var fetch = Fetch();

        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, PipelineSteps.Extract, CancellationToken.None);

        Assert.Equal(0, fetch.Runs);
        Assert.Equal(CaptureStatus.Summarised, Stored.Status);
    }

    [Fact]
    public async Task Results_without_a_handler_name_none_with_version_0_and_worker_results_version_1()
    {
        await Runner(Extract(), Summarise()).RunAsync(Stored, null, CancellationToken.None);
        await Runner(Fetch(), Extract(), Summarise(_ => StepOutcome.Done([]))).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(("none", "0", (string?)null), (History[0].Handler, History[0].Version, History[0].ConfigHash));
        Assert.Equal(("PipelineRunner", "1", "The summary step gave no summary."), (History[^1].Handler, History[^1].Version, History[^1].Error));
        Assert.Null(History[^1].Result);
        Assert.NotNull(History[1].Result);
    }

    [Fact]
    public async Task An_item_deleted_after_a_step_stops_the_run_before_the_next_step()
    {
        var extract = Extract();
        var fetch = Fetch(c =>
        {
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", "x");
            store.Items.Clear();
            return StepOutcome.Done([]);
        });

        var result = await Runner(fetch, extract, Summarise()).RunAsync(Stored, null, CancellationToken.None);

        Assert.Equal(RunOutcome.ItemGone, result.Outcome);
        Assert.Equal(0, extract.Runs);
    }

    [Fact]
    public async Task An_unknown_from_step_runs_every_step()
    {
        var fetch = Fetch();

        await Runner(fetch, Extract(), Summarise()).RunAsync(Stored, "other", CancellationToken.None);

        Assert.Equal(1, fetch.Runs);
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
        Assert.Equal(("pipeline", "Worker", "failed", "Stopped after 6 attempts."), (History[0].Step, History[0].Handler, History[0].Status, History[0].Error));
            }
}

public class CaptureItemStepTests
{
    [Fact]
    public void Latest_per_step_keeps_the_last_result_of_each_step_in_the_order_of_those_results()
    {
        var history = new[] { Step("fetch", "1", "failed"), Step("fetch", "1", "done"), Step("extract", "1", "done"), Step("summarise", "1", "failed"), Step("extract", "2", "done") };

        Assert.Equal(["fetch/1/done", "summarise/1/failed", "extract/2/done"], CaptureStep.LatestPerStep(history).Select(s => $"{s.Step}/{s.Version}/{s.Status}"));
        Assert.Empty(CaptureStep.LatestPerStep([]));
    }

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
    public void With_step_does_not_replace_a_step_with_another_name_that_has_the_same_handler_and_version()
    {
        var item = new CaptureItem("a", 2, "u", null, null, null, "web", "captured", "t", "t", "c", null, [Step("extract", "1", "done")], [], null, "t");

        Assert.Equal(["extract/1/done", "fetch/1/done"], item.WithStep(Step("fetch", "1", "done")).Steps.Select(s => $"{s.Step}/{s.Version}/{s.Status}"));
    }

    [Fact]
    public void With_pipeline_fields_takes_only_status_summary_and_steps()
    {
        var item = new CaptureItem("a", 2, "u", "t", null, "n", "web", "captured", "t", "t", "c", null, [], ["x"], null, "t");
        var source = item with { Status = "summarised", Summary = "s", Steps = [Step("fetch", "1", "done")], Note = "other", Tags = [], Url = "v" };

        var result = item.WithPipelineFields(source);

        Assert.Equal(item with { Status = "summarised", Summary = "s" }, result);
    }
}

public class PipelineRunnerFallbackTests
{
    private sealed class Fallback(Func<PipelineContext, StepOutcome> run) : IHandler
    {
        public int Runs { get; private set; }
        public string Step => PipelineSteps.Fetch;
        public string Name => "Browser";
        public string Version => "1";
        public bool IsFallback => true;
        public bool CanHandle(CaptureItem item) => true;
        public Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(run(context));
        }
    }

    [Fact]
    public async Task A_needs_extractor_fetch_is_retried_with_the_fallback_and_its_result_is_recorded()
    {
        var item = new CaptureItem("a", 2, "https://example.com/a", "Shared", null, null, "web", "captured", "t", "t", "c", null, [], [], null, "t");
        var store = new InMemoryCaptureStore();
        store.Items[item.Id] = item;
        var http = new FakeHandler(PipelineSteps.Fetch, "Http", _ => StepOutcome.Stop(StepStatus.NeedsExtractor, "blocked"));
        var browser = new Fallback(_ => StepOutcome.Done([]));
        var runner = new PipelineRunner(new HandlerRegistry([http, browser], [PipelineSteps.Fetch]), store, store, store,
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);

        await runner.RunAsync(item, null, CancellationToken.None);

        Assert.Equal(1, http.Runs);
        Assert.Equal(("Browser", StepStatus.Done), (store.History.Single().Step.Handler, store.History.Single().Step.Status));
    }

    private static CaptureItem Item => new("a", 2, "https://example.com/a", "Shared", null, null, "web", "captured", "t", "t", "c", null, [], [], null, "t");

    private static async Task<(PipelineResult Result, InMemoryCaptureStore Store)> RunAsync(IHandler primary, IHandler? fallback)
    {
        var store = new InMemoryCaptureStore();
        store.Items[Item.Id] = Item;
        IHandler[] all = fallback is null ? [primary] : [primary, fallback];
        var runner = new PipelineRunner(new HandlerRegistry(all, [PipelineSteps.Fetch]), store, store, store,
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<PipelineRunner>.Instance);
        return (await runner.RunAsync(Item, null, CancellationToken.None), store);
    }

    [Fact]
    public async Task The_fallback_does_not_run_when_the_fetch_is_done_or_failed()
    {
        foreach (var status in new[] { StepStatus.Done, StepStatus.Failed })
        {
            var fallback = new Fallback(_ => StepOutcome.Done([]));
            await RunAsync(new FakeHandler(PipelineSteps.Fetch, "Http", _ => new StepOutcome(status, [], null)), fallback);

            Assert.Equal(0, fallback.Runs);
        }
    }

    [Fact]
    public async Task A_fallback_that_also_gives_needs_extractor_ends_the_item_and_runs_once()
    {
        var fallback = new Fallback(_ => StepOutcome.Stop(StepStatus.NeedsExtractor, "browser-empty"));

        var (result, store) = await RunAsync(new FakeHandler(PipelineSteps.Fetch, "Http", _ => StepOutcome.Stop(StepStatus.NeedsExtractor, "blocked")), fallback);

        Assert.Equal((RunOutcome.Finished, CaptureStatus.NeedsExtractor), (result.Outcome, result.Status));
        Assert.Equal(1, fallback.Runs);
        Assert.Equal("browser-empty", store.History.Single().Step.Error);
    }

    [Fact]
    public async Task A_fallback_that_throws_is_a_transient_failure_recorded_for_the_fallback()
    {
        var fallback = new Fallback(_ => throw new InvalidOperationException("chrome crashed"));

        var (result, store) = await RunAsync(new FakeHandler(PipelineSteps.Fetch, "Http", _ => StepOutcome.Stop(StepStatus.NeedsExtractor, "blocked")), fallback);

        Assert.Equal(RunOutcome.Transient, result.Outcome);
        Assert.Equal(("Browser", StepStatus.Failed), (store.History.Single().Step.Handler, store.History.Single().Step.Status));
    }
}
