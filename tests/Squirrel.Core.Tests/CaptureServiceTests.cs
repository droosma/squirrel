using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureServiceTests
{
    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue queue = new();

    /// <summary>The caller's owner: captures store it (contract v8, D97) and the id is the dedup key per owner (D100).</summary>
    private static readonly ItemOwner Owner = new("test", "test");

    /// <summary>The caller's scope: the caller's items, plus the unowned items (D98 read-time rule).</summary>
    private static readonly OwnerScope Scope = new(new ItemOwner("test", "test"), IncludeUnowned: true);
    private readonly ListLogger<CaptureService> logger = new();
    private readonly CaptureService service;

    public CaptureServiceTests()
    {
        service = new CaptureService(store, queue, new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero)), logger);
    }

    [Fact]
    public async Task New_item_is_stored_then_queued_and_reported_created()
    {
        var result = await service.CaptureAsync(CaptureValidatorTests.Valid(), Owner, CancellationToken.None);

        Assert.Equal(CaptureOutcome.Created, result.Outcome);
        Assert.Equal(new CaptureResponse(CaptureValidatorTests.Id, "captured"), result.Response);
        Assert.Null(result.Error);
        var stored = Assert.Single(store.Items.Values);
        Assert.Equal("captured", stored.Status);
        Assert.Equal("2026-11-27T21:00:00.000Z", stored.ReceivedAt);
        Assert.Equal(new ProcessingMessage(CaptureValidatorTests.Id, "captured"), Assert.Single(queue.Messages));
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", "media")]
    [InlineData("https://example.com/a", null)]
    public async Task Capture_and_reprocess_queue_youtube_items_in_lane_media_and_others_in_the_default_lane(string url, string? lane)
    {
        await service.CaptureAsync(CaptureValidatorTests.Valid() with { Text = url }, Owner, CancellationToken.None);
        await service.ReprocessAsync(Scope, CaptureValidatorTests.Id, null, CancellationToken.None);

        Assert.All(queue.Messages, m => Assert.Equal(lane, m.Lane));
        Assert.Equal(2, queue.Messages.Count);
    }

    [Fact]
    public async Task A_reprocess_from_distil_is_queued_in_lane_knowledge_for_any_source_type()
    {
        await service.CaptureAsync(CaptureValidatorTests.Valid(), Owner, CancellationToken.None);
        queue.Messages.Clear();

        await service.ReprocessAsync(Scope, CaptureValidatorTests.Id, PipelineSteps.Distil, CancellationToken.None);

        Assert.Equal([new ProcessingMessage(CaptureValidatorTests.Id, ProcessingReason.Reprocess, PipelineSteps.Distil, Lane: QueueLanes.Knowledge)], queue.Messages);
    }

    [Fact]
    public async Task List_items_carry_the_suggested_tags_of_the_summarise_result_checked_again()
    {
        var withSteps = new CaptureService(store, queue, new FixedTimeProvider(DateTimeOffset.UnixEpoch), logger, store);
        await withSteps.CaptureAsync(CaptureValidatorTests.Valid(), Owner, CancellationToken.None);
        store.Items[CaptureValidatorTests.Id] = store.Items[CaptureValidatorTests.Id] with { Summary = "s", Status = "summarised" };
        var result = System.Text.Json.JsonDocument.Parse(
            """{"suggestedTags":[{"tag":"Rust!","kind":"new"},"old-style",{"tag":"rust","kind":"bogus"},{"tag":"","kind":"new"}]}""").RootElement.Clone();
        store.History.Add((CaptureValidatorTests.Id, new CaptureStep("summarise", "ClaudeCodeHeadless", "1", "done", null, null, result, null)));

        var list = await withSteps.ListAsync(Scope, new CaptureQuery([], [], null, 10), CancellationToken.None);

        Assert.Equal(
            [new SuggestedTag("rust", "new"), new SuggestedTag("old-style", "existing")],
            Assert.Single(list.Items).SuggestedTags);
    }

    [Fact]
    public async Task List_makes_one_step_store_call_for_a_page_of_three_items()
    {
        var withSteps = new CaptureService(store, queue, new FixedTimeProvider(DateTimeOffset.UnixEpoch), logger, store);
        foreach (var id in new[] { "a", "b", "c" })
        {
            store.Items[id] = new CaptureItem(id, 2, "https://example.com/" + id, null, null, null, "web", "summarised", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z") with { Summary = id == "c" ? null : "s" };
        }

        var tags = System.Text.Json.JsonDocument.Parse("""{"suggestedTags":[{"tag":"rust","kind":"new"}]}""").RootElement.Clone();
        store.History.Add(("a", new CaptureStep("summarise", "H", "1", "done", null, null, tags, null)));
        store.History.Add(("b", new CaptureStep("summarise", "H", "1", "done", null, null, tags, null)));
        store.History.Add(("b", new CaptureStep("summarise", "H", "1", "failed", null, null, null, "why")));
        store.History.Add(("c", new CaptureStep("summarise", "H", "1", "done", null, null, tags, null)));

        var list = await withSteps.ListAsync(Scope, new CaptureQuery([], [], null, 10), CancellationToken.None);

        Assert.Equal(1, store.LatestStepsCalls);
        Assert.Equal([new SuggestedTag("rust", "new")], list.Items.Single(i => i.Id == "a").SuggestedTags);
        Assert.Null(list.Items.Single(i => i.Id == "b").SuggestedTags);
        Assert.Null(list.Items.Single(i => i.Id == "c").SuggestedTags);
    }

    private CaptureService ServiceWithProblems()
    {
        foreach (var (id, status) in new[] { ("f", "failed"), ("s", "summarised"), ("n", "needs-extractor"), ("q", "blocked-quota") })
        {
            store.Items[id] = new CaptureItem(id, 2, "https://example.com/" + id, null, null, null, "web", status, "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z");
        }

        store.History.Add(("f", new CaptureStep("fetch", "H", "1", "failed", null, null, null, "the page answered 403")));
        store.History.Add(("n", new CaptureStep("extract", "H", "1", "needs-extractor", null, null, null, new string('x', 250))));
        store.History.Add(("s", new CaptureStep("fetch", "H", "1", "failed", null, null, null, "old failure")));
        return new CaptureService(store, queue, new FixedTimeProvider(DateTimeOffset.UnixEpoch), logger, store);
    }

    [Fact]
    public async Task List_problem_items_carry_the_latest_failed_step_with_a_message_cut_to_200_characters_in_one_step_store_call()
    {
        var list = await ServiceWithProblems().ListAsync(Scope, new CaptureQuery([], [], null, 10), CancellationToken.None);

        Assert.Equal(new ProblemInfo("fetch", "the page answered 403"), list.Items.Single(i => i.Id == "f").Problem);
        var cut = list.Items.Single(i => i.Id == "n").Problem!;
        Assert.Equal("extract", cut.Step);
        Assert.Equal(200, cut.Message.Length);
        Assert.Null(list.Items.Single(i => i.Id == "s").Problem);
        Assert.Null(list.Items.Single(i => i.Id == "q").Problem);
        Assert.Equal(1, store.LatestProblemStepsCalls);
    }

    [Fact]
    public async Task Get_carries_the_problem_of_a_problem_item_and_null_for_others()
    {
        var withSteps = ServiceWithProblems();

        Assert.Equal(new ProblemInfo("fetch", "the page answered 403"), (await withSteps.GetAsync(Scope, "f", CancellationToken.None))!.Problem);
        Assert.Null((await withSteps.GetAsync(Scope, "s", CancellationToken.None))!.Problem);
    }

    [Fact]
    public async Task List_items_without_a_summary_or_step_store_have_null_suggested_tags()
    {
        await service.CaptureAsync(CaptureValidatorTests.Valid(), Owner, CancellationToken.None);

        Assert.Null(Assert.Single((await service.ListAsync(Scope, new CaptureQuery([], [], null, 10), CancellationToken.None)).Items).SuggestedTags);
    }

    [Fact]
    public async Task Duplicate_id_returns_existing_status_and_does_not_enqueue()
    {
        await service.CaptureAsync(CaptureValidatorTests.Valid(), Owner, CancellationToken.None);
        store.Items[CaptureValidatorTests.Id] = store.Items[CaptureValidatorTests.Id] with { Status = "summarised" };
        queue.Messages.Clear();

        var result = await service.CaptureAsync(CaptureValidatorTests.Valid() with { Note = "changed" }, Owner, CancellationToken.None);

        Assert.Equal(CaptureOutcome.Existing, result.Outcome);
        Assert.Equal(new CaptureResponse(CaptureValidatorTests.Id, "summarised"), result.Response);
        Assert.Empty(queue.Messages);
        Assert.Equal("my note", store.Items[CaptureValidatorTests.Id].Note);
    }

    [Fact]
    public async Task Enqueue_failure_still_reports_created_and_logs_an_error()
    {
        var failure = new InvalidOperationException("queue down");
        queue.FailWith = failure;

        var result = await service.CaptureAsync(CaptureValidatorTests.Valid(), Owner, CancellationToken.None);

        Assert.Equal(CaptureOutcome.Created, result.Outcome);
        Assert.Equal(new CaptureResponse(CaptureValidatorTests.Id, "captured"), result.Response);
        Assert.Single(store.Items);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(failure, entry.Exception);
        Assert.Contains(CaptureValidatorTests.Id, entry.Message);
    }

    [Fact]
    public async Task Invalid_request_stores_and_queues_nothing()
    {
        var result = await service.CaptureAsync(CaptureValidatorTests.Valid() with { SchemaVersion = 3 }, Owner, CancellationToken.None);

        Assert.Equal(CaptureOutcome.Invalid, result.Outcome);
        Assert.Null(result.Response);
        Assert.Equal("unsupported-schema-version", result.Error!.Error);
        Assert.Empty(store.Items);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task List_returns_the_store_page_and_token()
    {
        foreach (var (id, at) in new[] { ("00000000-0000-0000-0000-000000000001", "2026-11-01T00:00:00Z"), ("00000000-0000-0000-0000-000000000002", "2026-11-03T00:00:00Z"), ("00000000-0000-0000-0000-000000000003", "2026-11-02T00:00:00Z") })
        {
            await service.CaptureAsync(CaptureValidatorTests.Valid() with { Id = id, CapturedAt = at }, Owner, CancellationToken.None);
        }

        var first = await service.ListAsync(Scope, new CaptureQuery([], [], null, 2), CancellationToken.None);
        Assert.Equal(["00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000003"], first.Items.Select(i => i.Id));
        Assert.NotNull(first.ContinuationToken);

        var second = await service.ListAsync(Scope, new CaptureQuery([], [], first.ContinuationToken, 2), CancellationToken.None);
        Assert.Equal(["00000000-0000-0000-0000-000000000001"], second.Items.Select(i => i.Id));
        Assert.Null(second.ContinuationToken);
    }

    /// <summary>
    /// The fake store binds a token to its filter set the way the real stores do (#450, finding 3). A flat key joined
    /// every list into one string, so the same value under <c>status</c> and under <c>sourceType</c> collided and the
    /// fake accepted a token from another filter set; the named key keeps the two apart.
    /// </summary>
    [Fact]
    public async Task A_token_is_rejected_when_the_same_value_moves_to_another_filter()
    {
        foreach (var (id, at) in new[] { ("00000000-0000-0000-0000-000000000001", "2026-11-01T00:00:00.000Z"), ("00000000-0000-0000-0000-000000000002", "2026-11-02T00:00:00.000Z") })
        {
            await store.CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, null, null, null, "web", "captured", at, at, "pwa/1", null, [], [], null, at), CancellationToken.None);
        }

        var token = (await store.ListAsync(Scope, new CaptureQuery(["captured"], [], null, 1), CancellationToken.None)).ContinuationToken;
        Assert.NotNull(token);

        await Assert.ThrowsAsync<InvalidContinuationTokenException>(
            () => store.ListAsync(Scope, new CaptureQuery([], ["captured"], token, 1), CancellationToken.None));
    }
}
