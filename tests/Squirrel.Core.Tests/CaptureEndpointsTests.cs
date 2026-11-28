using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureEndpointsTests
{
    private const string Id = "3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f";

    private static readonly CallerIdentity Allowed = new("github", "12345678", "me");
    private static readonly CallerIdentity NotAllowed = new("github", "87654321", "me");

    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue queue = new();
    private readonly ListLogger<CaptureEndpoints> logger = new();
    private readonly CaptureService service;
    private readonly CaptureEndpoints endpoints;

    public CaptureEndpointsTests()
    {
        service = new CaptureService(store, queue, new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero)), new ListLogger<CaptureService>());
        endpoints = new CaptureEndpoints(service, AllowList.Parse("github:12345678"), logger);
    }

    private static string Body(string id = Id, string capturedAt = "2026-11-27T20:15:30.000Z", string text = "Look https://github.com/o/r now", string? note = "n") =>
        JsonSerializer.Serialize(new { schemaVersion = 1, id, url = "", title = "t", text, note, capturedAt, client = "pwa/1" });

    private Task<EndpointResult> Post(string body, CallerIdentity? caller) => endpoints.PostAsync(caller, body, CancellationToken.None);

    private Task<EndpointResult> Post(string body) => Post(body, Allowed);

    private Task<EndpointResult> Get(Dictionary<string, string>? query = null, CallerIdentity? caller = null) =>
        endpoints.ListAsync(caller ?? Allowed, name => query?.GetValueOrDefault(name), CancellationToken.None);

    private static JsonElement Json(EndpointResult result) =>
        JsonDocument.Parse(JsonSerializer.Serialize(result.Body, SquirrelJson.Options)).RootElement;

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
        var closed = new CaptureEndpoints(service, AllowList.Parse(""), logger);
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
    [InlineData("""{"schemaVersion":2}""", "unsupported-schema-version")]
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
        var result = await endpoints.ListAsync(null, _ => null, CancellationToken.None);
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
        Assert.Equal(1, first.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("https://github.com/o/r", first.GetProperty("url").GetString());
        Assert.Equal("github", first.GetProperty("sourceType").GetString());
        Assert.Equal("captured", first.GetProperty("status").GetString());
        Assert.Equal("2026-11-02T00:00:00.000Z", first.GetProperty("capturedAt").GetString());
        Assert.Equal("2026-11-27T21:00:00.000Z", first.GetProperty("receivedAt").GetString());
        Assert.Equal("pwa/1", first.GetProperty("client").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("summary").ValueKind);
        Assert.Equal(0, first.GetProperty("steps").GetArrayLength());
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

        var page2 = Json(await Get(new() { ["sourceType"] = "github", ["pageSize"] = "1", ["continuationToken"] = token }));
        Assert.Equal("00000000-0000-0000-0000-000000000001", Assert.Single(page2.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        var none = Json(await Get(new() { ["status"] = "summarised" }));
        Assert.Equal(0, none.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Get_with_invalid_page_size_is_400()
    {
        var result = await Get(new() { ["pageSize"] = "0" });
        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-page-size", Json(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_with_a_token_the_store_cannot_read_is_400()
    {
        var result = await Get(new() { ["continuationToken"] = "not-a-token" });

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-continuation-token", Json(result).GetProperty("error").GetString());
        Assert.Equal("continuationToken must be a value from an earlier response.", Json(result).GetProperty("message").GetString());
    }
}
