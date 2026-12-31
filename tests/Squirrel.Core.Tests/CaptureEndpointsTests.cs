using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureEndpointsTests
{
    private const string Id = "3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f";

    private static readonly CallerIdentity Allowed = new("github", "12345678", "me");
    private static readonly CallerIdentity NotAllowed = new("github", "87654321", "me");

    /// <summary>The instance owner is the allowed user: the tests run as one owner, so every capture belongs to its caller (D97).</summary>
    private static readonly OwnerPolicy Owners = OwnerPolicy.FromConfiguration("github:12345678", null);

    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue queue = new();
    private readonly ListLogger<CaptureEndpoints> logger = new();
    private readonly CaptureService service;
    private readonly CaptureEndpoints endpoints;

    public CaptureEndpointsTests()
    {
        service = new CaptureService(store, queue, new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero)), new ListLogger<CaptureService>(), store);
        endpoints = new CaptureEndpoints(service, AllowList.Parse("github:12345678"), Owners, logger);
    }

    private static string Body(string id = Id, string capturedAt = "2026-11-27T20:15:30.000Z", string text = "Look https://github.com/o/r now", string? note = "n") =>
        JsonSerializer.Serialize(new { schemaVersion = 1, id, url = "", title = "t", text, note, capturedAt, client = "pwa/1" });

    private Task<EndpointResult> Post(string body, CallerIdentity? caller) => endpoints.PostAsync(caller, body, CancellationToken.None);

    private Task<EndpointResult> Post(string body) => Post(body, Allowed);

    private Task<EndpointResult> Get(Dictionary<string, string>? query = null, CallerIdentity? caller = null) =>
        endpoints.ListAsync(caller ?? Allowed, name => query?.GetValueOrDefault(name) is { } value ? [value] : [], CancellationToken.None);

    private static JsonElement Json(EndpointResult result) =>
        JsonDocument.Parse(JsonSerializer.Serialize(result.Body, SquirrelJson.Options)).RootElement;

    [Theory]
    [InlineData("view", "overview")]
    [InlineData("via", "a")]
    public async Task A_host_without_an_overview_store_keeps_the_present_list(string name, string value)
    {
        var result = await endpoints.ListAsync(new CallerIdentity("github", "12345678", null), n => n == name ? [value] : [], CancellationToken.None);

        Assert.IsType<CaptureListResponse>(result.Body);
    }

    [Fact]
    public async Task Post_without_identity_is_401_with_no_body()
    {
        var result = await Post(Body(), null);
        Assert.Equal(new EndpointResult(401, null), result);
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Post_from_user_not_on_allow_list_is_403_with_no_body()
    {
        var result = await Post(Body(), NotAllowed);
        Assert.Equal(new EndpointResult(403, null), result);
        Assert.Empty(store.Items);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Empty_allow_list_denies_everyone_with_403_and_logs_a_warning()
    {
        var closed = new CaptureEndpoints(service, AllowList.Parse(""), Owners, logger);
        var result = await closed.PostAsync(Allowed, Body(), CancellationToken.None);
        Assert.Equal(403, result.StatusCode);
        Assert.Empty(store.Items);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("Auth:AllowedUsers is empty", warning.Message);
    }

    [Fact]
    public async Task Post_new_item_is_201_with_id_and_captured_status()
    {
        var result = await Post(Body());
        Assert.Equal(201, result.StatusCode);
        var json = Json(result);
        Assert.Equal(Id, json.GetProperty("id").GetString());
        Assert.Equal("captured", json.GetProperty("status").GetString());
        Assert.Equal("https://github.com/o/r", store.Items[Id].Url);
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task Get_during_a_run_returns_progress_and_after_it_null()
    {
        await Post(Body());
        store.Items[Id] = store.Items[Id] with { Status = "processing", Progress = new RunProgress("summarise", 3, 4) };

        var running = Json(await endpoints.GetAsync(Allowed, Id, CancellationToken.None));
        store.Items[Id] = store.Items[Id] with { Status = "summarised", Progress = null };
        var done = Json(await endpoints.GetAsync(Allowed, Id, CancellationToken.None));

        Assert.Equal("""{"step":"summarise","index":3,"total":4}""", running.GetProperty("progress").GetRawText());
        Assert.Equal(JsonValueKind.Null, done.GetProperty("progress").ValueKind);
    }

    [Fact]
    public async Task Post_existing_id_is_200_with_current_status()
    {
        await Post(Body());
        store.Items[Id] = store.Items[Id] with { Status = "needs-extractor" };

        var result = await Post(Body());

        Assert.Equal(200, result.StatusCode);
        var json = Json(result);
        Assert.Equal(Id, json.GetProperty("id").GetString());
        Assert.Equal("needs-extractor", json.GetProperty("status").GetString());
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task Post_is_201_when_enqueue_fails()
    {
        queue.FailWith = new InvalidOperationException("down");
        var result = await Post(Body());
        Assert.Equal(201, result.StatusCode);
        Assert.Single(store.Items);
    }

    [Theory]
    [InlineData("", "invalid-body")]
    [InlineData("not json", "invalid-body")]
    [InlineData("null", "invalid-body")]
    [InlineData("""{"schemaVersion":"1"}""", "invalid-body")]
    [InlineData("""{"schemaVersion":0}""", "unsupported-schema-version")]
    [InlineData("""{"schemaVersion":3}""", "unsupported-schema-version")]
    [InlineData("""{"schemaVersion":1,"id":"x"}""", "invalid-id")]
    public async Task Post_invalid_body_is_400_with_error_code(string body, string code)
    {
        var result = await Post(body);
        Assert.Equal(400, result.StatusCode);
        var json = Json(result);
        Assert.Equal(code, json.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(json.GetProperty("message").GetString()));
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Post_without_resolvable_url_is_400_no_url()
    {
        var result = await Post(Body(text: "no link"));
        Assert.Equal(400, result.StatusCode);
        Assert.Equal("no-url", Json(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_without_identity_is_401()
    {
        var result = await endpoints.ListAsync(null, _ => [], CancellationToken.None);
        Assert.Equal(new EndpointResult(401, null), result);
    }

    [Fact]
    public async Task Get_from_user_not_on_allow_list_is_403()
    {
        Assert.Equal(new EndpointResult(403, null), await Get(caller: NotAllowed));
    }

    [Fact]
    public async Task Get_returns_camel_case_items_newest_first()
    {
        await Post(Body(id: "00000000-0000-0000-0000-000000000001", capturedAt: "2026-11-01T00:00:00Z"));
        await Post(Body(id: "00000000-0000-0000-0000-000000000002", capturedAt: "2026-11-02T00:00:00Z", note: null));

        var result = await Get();

        Assert.Equal(200, result.StatusCode);
        var json = Json(result);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("continuationToken").ValueKind);
        var items = json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000001"], items.Select(i => i.GetProperty("id").GetString()));
        var first = items[0];
        Assert.Equal(2, first.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("https://github.com/o/r", first.GetProperty("url").GetString());
        Assert.Equal("github", first.GetProperty("sourceType").GetString());
        Assert.Equal("captured", first.GetProperty("status").GetString());
        Assert.Equal("2026-11-02T00:00:00.000Z", first.GetProperty("capturedAt").GetString());
        Assert.Equal("2026-11-27T21:00:00.000Z", first.GetProperty("receivedAt").GetString());
        Assert.Equal("pwa/1", first.GetProperty("client").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("summary").ValueKind);
        Assert.False(first.TryGetProperty("steps", out _), "list items have no steps (contract v3)");
        Assert.False(first.TryGetProperty("text", out _), "list items have no text (contract v3)");
    }

    [Fact]
    public async Task Get_passes_filters_page_size_and_token()
    {
        await Post(Body(id: "00000000-0000-0000-0000-000000000001", capturedAt: "2026-11-01T00:00:00Z"));
        await Post(Body(id: "00000000-0000-0000-0000-000000000002", capturedAt: "2026-11-02T00:00:00Z"));
        await Post(Body(id: "00000000-0000-0000-0000-000000000003", capturedAt: "2026-11-03T00:00:00Z", text: "https://example.com/x"));

        var page1 = Json(await Get(new() { ["status"] = "captured", ["sourceType"] = "github", ["pageSize"] = "1" }));
        Assert.Equal("00000000-0000-0000-0000-000000000002", page1.GetProperty("items")[0].GetProperty("id").GetString());
        var token = page1.GetProperty("continuationToken").GetString();
        Assert.NotNull(token);

        // The token belongs to the filter set it came from; the page size may change (pageSize is not a filter).
        var page2 = Json(await Get(new() { ["status"] = "captured", ["sourceType"] = "github", ["pageSize"] = "2", ["continuationToken"] = token }));
        Assert.Equal("00000000-0000-0000-0000-000000000001", Assert.Single(page2.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        var none = Json(await Get(new() { ["status"] = "summarised" }));
        Assert.Equal(0, none.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Get_with_a_token_from_another_filter_set_is_400()
    {
        await Post(Body(id: "00000000-0000-0000-0000-000000000001", capturedAt: "2026-11-01T00:00:00Z"));
        await Post(Body(id: "00000000-0000-0000-0000-000000000002", capturedAt: "2026-11-02T00:00:00Z"));

        var page1 = Json(await Get(new() { ["status"] = "captured", ["pageSize"] = "1" }));
        var token = page1.GetProperty("continuationToken").GetString();
        Assert.NotNull(token);

        var result = await Get(new() { ["pageSize"] = "1", ["continuationToken"] = token });

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-continuation-token", Json(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_with_invalid_page_size_is_400()
    {
        var result = await Get(new() { ["pageSize"] = "0" });
        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-page-size", Json(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Counts_with_an_invalid_query_is_400()
    {
        var result = await endpoints.CountsAsync(Allowed, name => name == "pageSize" ? ["0"] : [], CancellationToken.None);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-page-size", Json(result).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("""{"fromStep":1}""", "invalid-body", "The body must be empty or a JSON object with an optional string fromStep.")]
    [InlineData("""{"fromStep":"\ud800"}""", "invalid-body", "fromStep must be valid text.")]
    [InlineData("""{"fromStep":"pipeline"}""", "invalid-from-step", "fromStep must be fetch, extract, summarise, links, distil or learnings.")]
    [InlineData("""{"fromStep":"things"}""", "invalid-from-step", "fromStep must be fetch, extract, summarise, links, distil or learnings.")]
    [InlineData("""{"fromStep":"repos"}""", "invalid-from-step", "fromStep must be fetch, extract, summarise, links, distil or learnings.")]
    [InlineData("""{"fromStep":"articles"}""", "invalid-from-step", "fromStep must be fetch, extract, summarise, links, distil or learnings.")]
    [InlineData("""{"fromStep":"found"}""", "invalid-from-step", "fromStep must be fetch, extract, summarise, links, distil or learnings.")]
    [InlineData("""{"fromStep":"extracts"}""", "invalid-from-step", "fromStep must be fetch, extract, summarise, links, distil or learnings.")]
    public async Task Reprocess_with_an_invalid_body_says_why(string body, string error, string message)
    {
        var result = await Reprocess("unknown", body);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal(new ErrorResponse(error, message), result.Body);
    }

    [Fact]
    public async Task Get_with_a_token_the_store_cannot_read_is_400()
    {
        var result = await Get(new() { ["continuationToken"] = "not-a-token" });

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-continuation-token", Json(result).GetProperty("error").GetString());
        Assert.Equal("continuationToken must be a value from an earlier response.", Json(result).GetProperty("message").GetString());
    }

    private Task<EndpointResult> Patch(string id, string body, CallerIdentity? caller = null) =>
        endpoints.PatchAsync(caller ?? Allowed, id, body, CancellationToken.None);

    private Task<EndpointResult> Delete(string id, CallerIdentity? caller = null) => endpoints.DeleteAsync(caller ?? Allowed, id, CancellationToken.None);

    private Task<EndpointResult> Tags(CallerIdentity? caller = null) => endpoints.ListTagsAsync(caller ?? Allowed, CancellationToken.None);

    private static string V2Body(string id = Id, string tags = "[]") =>
        $$"""{"schemaVersion":2,"id":"{{id}}","text":"https://www.github.com/o/r","capturedAt":"2026-11-27T20:15:30.000Z","client":"extension/1","tags":{{tags}}}""";

    [Fact]
    public async Task Post_v2_with_tags_stores_normalized_tags()
    {
        var result = await Post(V2Body(tags: """["  #Machine Learning ", "AI/ML", "🔥"]"""));

        Assert.Equal(201, result.StatusCode);
        Assert.Equal(["machine-learning", "ai-ml"], store.Items[Id].Tags);
    }

    [Fact]
    public async Task Post_v2_with_malformed_tags_is_400_invalid_tags()
    {
        var result = await Post(V2Body(tags: "\"rust\""));

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-tags", Json(result).GetProperty("error").GetString());
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Post_retry_ignores_tags_and_note()
    {
        await Post(V2Body(tags: """["a"]"""));

        var retry = await Post(V2Body(tags: """["b"]"""));

        Assert.Equal(200, retry.StatusCode);
        Assert.Equal(["a"], store.Items[Id].Tags);
    }

    [Fact]
    public async Task Get_returns_the_v2_fields()
    {
        await Post(V2Body(tags: """["rust"]"""));

        var item = Json(await Get()).GetProperty("items")[0];

        Assert.Equal("rust", Assert.Single(item.GetProperty("tags").EnumerateArray()).GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("archivedAt").ValueKind);
        Assert.Equal("2026-11-27T21:00:00.000Z", item.GetProperty("updatedAt").GetString());
    }

    [Fact]
    public async Task Get_with_an_invalid_filter_is_400_invalid_filter()
    {
        var result = await Get(new() { ["archived"] = "maybe" });

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-filter", Json(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_passes_search_and_tag_filters_to_the_store()
    {
        await Post(V2Body(id: "00000000-0000-0000-0000-000000000001", tags: """["rust"]"""));
        await Post(V2Body(id: "00000000-0000-0000-0000-000000000002"));

        var tagged = Json(await Get(new() { ["tag"] = "Rust" })).GetProperty("items");
        var untagged = Json(await Get(new() { ["untagged"] = "true" })).GetProperty("items");
        var search = Json(await Get(new() { ["q"] = "GITHUB" })).GetProperty("items");

        Assert.Equal("00000000-0000-0000-0000-000000000001", Assert.Single(tagged.EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000002", Assert.Single(untagged.EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(2, search.GetArrayLength());
    }

    [Theory]
    [InlineData(false, 401)]
    [InlineData(true, 403)]
    public async Task Patch_delete_and_tags_check_access_before_the_body_and_the_id(bool loggedIn, int status)
    {
        var caller = loggedIn ? NotAllowed : null;
        await Post(Body());

        Assert.Equal(new EndpointResult(status, null), await endpoints.PatchAsync(caller, Id, "not json", CancellationToken.None));
        Assert.Equal(new EndpointResult(status, null), await endpoints.PatchAsync(caller, "unknown", "{}", CancellationToken.None));
        Assert.Equal(new EndpointResult(status, null), await endpoints.DeleteAsync(caller, Id, CancellationToken.None));
        Assert.Equal(new EndpointResult(status, null), await endpoints.DeleteAsync(caller, "unknown", CancellationToken.None));
        Assert.Equal(new EndpointResult(status, null), await endpoints.ListTagsAsync(caller, CancellationToken.None));
        Assert.Equal("n", store.Items[Id].Note);
    }

    [Theory]
    [InlineData("""{"note":"x\ud83d"}""")]
    [InlineData("""{"tags":["x\ud83d"]}""")]
    public async Task Patch_with_a_lone_surrogate_escape_is_400_not_500(string body)
    {
        Assert.Equal(400, (await Patch(Id, body)).StatusCode);
    }

    [Fact]
    public async Task Patch_is_200_with_the_list_item_and_does_not_enqueue()
    {
        await Post(V2Body(tags: """["a"]"""));

        var result = await Patch(Id, """{"note":"new","tags":["B"],"archived":true}""");

        Assert.Equal(200, result.StatusCode);
        var item = Json(result);
        Assert.Equal(Id, item.GetProperty("id").GetString());
        Assert.Equal("new", item.GetProperty("note").GetString());
        Assert.Equal("b", Assert.Single(item.GetProperty("tags").EnumerateArray()).GetString());
        Assert.Equal("2026-11-27T21:00:00.000Z", item.GetProperty("archivedAt").GetString());
        Assert.Equal("2026-11-27T21:00:00.000Z", item.GetProperty("updatedAt").GetString());
        Assert.Equal("captured", item.GetProperty("status").GetString());
        Assert.False(item.TryGetProperty("text", out _));
        Assert.False(item.TryGetProperty("steps", out _));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task The_display_title_is_in_the_list_and_the_full_item_and_patch_ignores_it()
    {
        await Post(V2Body());
        store.Items[Id] = store.Items[Id] with { DisplayTitle = "owner/repo" };

        var patched = await Patch(Id, """{"note":"x","displayTitle":"hacked"}""");

        Assert.Equal("owner/repo", Json(patched).GetProperty("displayTitle").GetString());
        Assert.Equal("owner/repo", Json(await endpoints.GetAsync(Allowed, Id, CancellationToken.None)).GetProperty("displayTitle").GetString());
        Assert.Equal("owner/repo", Json(await Get()).GetProperty("items")[0].GetProperty("displayTitle").GetString());
    }

    [Fact]
    public async Task Get_one_is_200_with_the_full_item_and_the_latest_result_per_step()
    {
        await Post(V2Body(tags: """["a"]"""));
        store.Items[Id] = store.Items[Id] with { Text = "shared text", Steps = [new CaptureStep("legacy", "H", "1", "done", null, null, null, null)] };
        CaptureStep Step(string step, string status, string run) => new(step, "H", "1", status, null, null, null, null, run, "hash");
        store.History.AddRange([(Id, Step("fetch", "failed", "r1")), (Id, Step("fetch", "done", "r2")), (Id, Step("extract", "done", "r2")), ("other", Step("x", "done", "r3"))]);

        var result = await endpoints.GetAsync(Allowed, Id, CancellationToken.None);

        Assert.Equal(200, result.StatusCode);
        var item = Json(result);
        Assert.Equal("shared text", item.GetProperty("text").GetString());
        Assert.Equal(["fetch/done/r2/hash", "extract/done/r2/hash"],
            item.GetProperty("steps").EnumerateArray().Select(s => $"{s.GetProperty("step")}/{s.GetProperty("status")}/{s.GetProperty("runId")}/{s.GetProperty("configHash")}"));
    }

    [Fact]
    public async Task Get_one_without_a_step_store_shows_the_stored_steps_like_the_azure_host()
    {
        var withoutSteps = new CaptureEndpoints(
            new CaptureService(store, queue, new FixedTimeProvider(DateTimeOffset.UnixEpoch), new ListLogger<CaptureService>()), AllowList.Parse("github:12345678"), Owners,
            new ListLogger<CaptureEndpoints>());
        await Post(V2Body());
        store.Items[Id] = store.Items[Id] with { Steps = [new CaptureStep("fetch", "H", "1", "done", null, null, null, null)] };

        var result = await withoutSteps.GetAsync(Allowed, Id, CancellationToken.None);

        Assert.Equal("fetch", Assert.Single(Json(result).GetProperty("steps").EnumerateArray()).GetProperty("step").GetString());
    }

    [Theory]
    [InlineData(false, 401)]
    [InlineData(true, 403)]
    public async Task Get_text_checks_access_before_the_lookup(bool loggedIn, int status)
    {
        var caller = loggedIn ? new CallerIdentity("aad", "other", null) : null;

        Assert.Equal(new EndpointResult(status, null), await endpoints.GetTextAsync(caller, "unknown", null, CancellationToken.None));
    }

    [Fact]
    public void A_request_without_an_entity_tag_gets_the_text()
    {
        Assert.Equal("{}", ItemText.Of("{}", null).Json);
    }

    [Theory]
    [InlineData(false, 401)]
    [InlineData(true, 403)]
    public async Task Get_one_checks_access_before_the_lookup(bool loggedIn, int status)
    {
        var caller = loggedIn ? new CallerIdentity("aad", "other", null) : null;

        Assert.Equal(new EndpointResult(status, null), await endpoints.GetAsync(caller, "unknown", CancellationToken.None));
    }

    [Fact]
    public async Task Get_one_of_an_unknown_id_is_404_not_found()
    {
        var result = await endpoints.GetAsync(Allowed, "unknown", CancellationToken.None);

        Assert.Equal(404, result.StatusCode);
        Assert.Equal("not-found", Json(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Patch_of_an_unknown_id_is_404_not_found()
    {
        var result = await Patch("unknown", """{"note":"x"}""");

        Assert.Equal(404, result.StatusCode);
        Assert.Equal("not-found", Json(result).GetProperty("error").GetString());
        Assert.Contains("unknown", Json(result).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Patch_id_matches_exactly()
    {
        await Post(Body());

        Assert.Equal(404, (await Patch(Id.ToUpperInvariant(), "{}")).StatusCode);
    }

    [Theory]
    [InlineData("not json", "invalid-body")]
    [InlineData("""{"tags":"x"}""", "invalid-tags")]
    [InlineData("""{"note":1}""", "invalid-body")]
    public async Task Patch_validates_the_body_before_the_lookup(string body, string code)
    {
        var result = await Patch("unknown", body);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal(code, Json(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Delete_is_204_then_404_and_a_post_creates_the_item_again()
    {
        await Post(Body());

        Assert.Equal(new EndpointResult(204, null), await Delete(Id));
        var second = await Delete(Id);
        Assert.Equal(404, second.StatusCode);
        Assert.Equal("not-found", Json(second).GetProperty("error").GetString());
        Assert.Equal(201, (await Post(Body())).StatusCode);
    }

    private Task<EndpointResult> Reprocess(string id, string body, CallerIdentity? caller = null) =>
        endpoints.ReprocessAsync(caller ?? Allowed, id, body, CancellationToken.None);

    [Theory]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("{}", null)]
    [InlineData("""{"fromStep":"fetch","other":1}""", "fetch")]
    [InlineData("""{"fromStep":"summarise"}""", "summarise")]
    [InlineData("""{"fromStep":"distil"}""", "distil")]
    [InlineData("""{"fromStep":"learnings"}""", "learnings")]
    public async Task Reprocess_is_202_with_the_current_status_and_queues_a_reprocess_job(string body, string? fromStep)
    {
        await Post(Body());
        store.Items[Id] = store.Items[Id] with { Status = CaptureStatus.Summarised };
        queue.Messages.Clear();

        var result = await Reprocess(Id, body);

        Assert.Equal(202, result.StatusCode);
        Assert.Equal(new CaptureResponse(Id, "summarised"), result.Body);
        Assert.Equal([new ProcessingMessage(Id, ProcessingReason.Reprocess, fromStep, Lane: fromStep is "distil" or "learnings" ? "knowledge" : null)], queue.Messages);
        Assert.Equal(CaptureStatus.Summarised, store.Items[Id].Status);
    }

    [Theory]
    [InlineData("not json", "invalid-body")]
    [InlineData("[]", "invalid-body")]
    [InlineData("""{"fromStep":1}""", "invalid-body")]
    [InlineData("""{"fromStep":null}""", "invalid-body")]
    [InlineData("""{"fromStep":"pipeline"}""", "invalid-from-step")]
    [InlineData("""{"fromStep":"Summarise"}""", "invalid-from-step")]
    public async Task Reprocess_with_an_invalid_body_is_400_before_the_lookup(string body, string error)
    {
        var result = await Reprocess("unknown", body);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal(error, Json(result).GetProperty("error").GetString());
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task Reprocess_of_an_unknown_id_is_404_and_queues_nothing()
    {
        var result = await Reprocess("unknown", "");

        Assert.Equal(404, result.StatusCode);
        Assert.Equal("not-found", Json(result).GetProperty("error").GetString());
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task Reprocess_checks_access_first()
    {
        Assert.Equal(new EndpointResult(401, null), await endpoints.ReprocessAsync(null, "unknown", "not json", CancellationToken.None));
        Assert.Equal(new EndpointResult(403, null), await Reprocess("unknown", "not json", NotAllowed));
    }

    [Fact]
    public async Task Tags_lists_tags_with_counts_and_hosts()
    {
        await Post(V2Body(id: "00000000-0000-0000-0000-000000000001", tags: """["rust", "cli"]"""));
        await Post(V2Body(id: "00000000-0000-0000-0000-000000000002", tags: """["rust"]"""));

        var result = await Tags();

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(
            """{"tags":[{"tag":"rust","count":2,"lastUsedAt":"2026-11-27T21:00:00.000Z","hosts":[{"host":"github.com","count":2}]},"""
            + """{"tag":"cli","count":1,"lastUsedAt":"2026-11-27T21:00:00.000Z","hosts":[{"host":"github.com","count":1}]}]}""",
            JsonSerializer.Serialize(result.Body, SquirrelJson.Options));
    }
}
