using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Api;
using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureFunctionsTests
{
    private const string Url = "http://localhost:7071/api/captures";
    private const string Id = "3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f";

    private static readonly string Allowed = Principal("aad", "me@example.com");
    private static readonly string NotAllowed = Principal("aad", "other@example.com");

    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue queue = new();
    private readonly ListLogger<CaptureFunctions> logger = new();
    private readonly CaptureService service;
    private readonly CaptureFunctions functions;

    public CaptureFunctionsTests()
    {
        service = new CaptureService(store, queue, new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero)), new ListLogger<CaptureService>());
        functions = new CaptureFunctions(service, AllowList.Parse("aad:me@example.com"), logger);
    }

    private static string Principal(string provider, string user) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { identityProvider = provider, userId = "u1", userDetails = user, userRoles = new[] { "anonymous", "authenticated" } })));

    private static string Body(string id = Id, string capturedAt = "2026-11-27T20:15:30.000Z", string text = "Look https://github.com/o/r now", string? note = "n") =>
        JsonSerializer.Serialize(new { schemaVersion = 1, id, url = "", title = "t", text, note, capturedAt, client = "pwa/1" });

    private async Task<FakeHttpResponseData> Post(string? body, string? principal = null) =>
        (FakeHttpResponseData)await functions.PostCapture(new FakeHttpRequestData("POST", Url, body, principal ?? Allowed), CancellationToken.None);

    private async Task<FakeHttpResponseData> Get(string query = "", string? principal = null) =>
        (FakeHttpResponseData)await functions.ListCaptures(new FakeHttpRequestData("GET", Url + query, null, principal ?? Allowed), CancellationToken.None);

    private static JsonElement Json(FakeHttpResponseData response)
    {
        Assert.Equal("application/json; charset=utf-8", response.Headers.GetValues("Content-Type").Single());
        return JsonDocument.Parse(response.ReadBody()).RootElement;
    }

    [Fact]
    public async Task Post_without_principal_is_401_with_no_body_and_no_redirect()
    {
        var response = (FakeHttpResponseData)await functions.PostCapture(new FakeHttpRequestData("POST", Url, Body()), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("", response.ReadBody());
        Assert.False(response.Headers.Contains("Location"));
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Post_from_user_not_on_allow_list_is_403_with_no_body()
    {
        var response = await Post(Body(), NotAllowed);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("", response.ReadBody());
        Assert.Empty(store.Items);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Empty_allow_list_denies_everyone_with_403_and_logs_a_warning()
    {
        var closed = new CaptureFunctions(service, AllowList.Parse(""), logger);
        var response = (FakeHttpResponseData)await closed.PostCapture(new FakeHttpRequestData("POST", Url, Body(), Allowed), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(store.Items);
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
    }

    [Fact]
    public async Task Post_new_item_is_201_with_id_and_captured_status()
    {
        var response = await Post(Body());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = Json(response);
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

        var response = await Post(Body());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = Json(response);
        Assert.Equal(Id, json.GetProperty("id").GetString());
        Assert.Equal("needs-extractor", json.GetProperty("status").GetString());
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task Post_is_201_when_enqueue_fails()
    {
        queue.FailWith = new InvalidOperationException("down");
        var response = await Post(Body());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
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
        var response = await Post(body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = Json(response);
        Assert.Equal(code, json.GetProperty("error").GetString());
        Assert.False(string.IsNullOrEmpty(json.GetProperty("message").GetString()));
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Post_without_resolvable_url_is_400_no_url()
    {
        var response = await Post(Body(text: "no link"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-url", Json(response).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_without_principal_is_401()
    {
        var response = (FakeHttpResponseData)await functions.ListCaptures(new FakeHttpRequestData("GET", Url), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("", response.ReadBody());
    }

    [Fact]
    public async Task Get_from_user_not_on_allow_list_is_403()
    {
        var response = await Get(principal: NotAllowed);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("", response.ReadBody());
    }

    [Fact]
    public async Task Get_returns_camel_case_items_newest_first()
    {
        await Post(Body(id: "00000000-0000-0000-0000-000000000001", capturedAt: "2026-11-01T00:00:00Z"));
        await Post(Body(id: "00000000-0000-0000-0000-000000000002", capturedAt: "2026-11-02T00:00:00Z", note: null));

        var response = await Get();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = Json(response);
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

        var page1 = Json(await Get("?status=captured&sourceType=github&pageSize=1"));
        Assert.Equal("00000000-0000-0000-0000-000000000002", page1.GetProperty("items")[0].GetProperty("id").GetString());
        var token = page1.GetProperty("continuationToken").GetString();
        Assert.NotNull(token);

        var page2 = Json(await Get($"?sourceType=github&pageSize=1&continuationToken={token}"));
        Assert.Equal("00000000-0000-0000-0000-000000000001", Assert.Single(page2.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        var none = Json(await Get("?status=summarised"));
        Assert.Equal(0, none.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Get_with_invalid_page_size_is_400()
    {
        var response = await Get("?pageSize=0");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid-page-size", Json(response).GetProperty("error").GetString());
    }
}
