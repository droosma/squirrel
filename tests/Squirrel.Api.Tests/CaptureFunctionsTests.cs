using System.Net;
using System.Text.Json;
using Squirrel.Api;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The Functions host glue: SWA identity in, shared endpoint result out. Endpoint behavior is tested in Core (CaptureEndpointsTests).</summary>
public class CaptureFunctionsTests
{
    private const string Url = "http://localhost:7071/api/captures";
    private const string Id = "3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f";

    private static readonly string Allowed = SwaClientPrincipalTests.Principal("aad", "u-allowed");
    private static readonly string NotAllowed = SwaClientPrincipalTests.Principal("aad", "u-other");

    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue queue = new();
    private readonly CaptureFunctions functions;

    public CaptureFunctionsTests()
    {
        var service = new CaptureService(store, queue, new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero)), new ListLogger<CaptureService>());
        functions = new CaptureFunctions(new CaptureEndpoints(service, AllowList.Parse("aad:u-allowed"), new ListLogger<CaptureEndpoints>()));
    }

    private static string Body() =>
        JsonSerializer.Serialize(new { schemaVersion = 1, id = Id, url = "", title = "t", text = "https://github.com/o/r", note = "n", capturedAt = "2026-11-27T20:15:30.000Z", client = "pwa/1" });

    private async Task<FakeHttpResponseData> Post(string? principal) =>
        (FakeHttpResponseData)await functions.PostCapture(new FakeHttpRequestData("POST", Url, Body(), principal), CancellationToken.None);

    private async Task<FakeHttpResponseData> Get(string query, string? principal) =>
        (FakeHttpResponseData)await functions.ListCaptures(new FakeHttpRequestData("GET", Url + query, null, principal), CancellationToken.None);

    [Fact]
    public async Task Post_without_principal_is_401_with_no_body_and_no_redirect()
    {
        var response = await Post(null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("", response.ReadBody());
        Assert.False(response.Headers.Contains("Location"));
        Assert.False(response.Headers.Contains("Content-Type"));
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Post_from_user_not_on_allow_list_is_403_with_no_body()
    {
        var response = await Post(NotAllowed);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("", response.ReadBody());
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task Post_from_allowed_user_is_201_with_json_body()
    {
        var response = await Post(Allowed);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", response.Headers.GetValues("Content-Type").Single());
        Assert.Equal($$"""{"id":"{{Id}}","status":"captured"}""", response.ReadBody());
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task Get_passes_the_query_string_to_the_endpoint()
    {
        await Post(Allowed);

        var found = await Get("?sourceType=github&pageSize=1", Allowed);
        var none = await Get("?sourceType=web", Allowed);
        var invalid = await Get("?pageSize=x", Allowed);

        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal(Id, JsonDocument.Parse(found.ReadBody()).RootElement.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(0, JsonDocument.Parse(none.ReadBody()).RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Get_without_principal_is_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("", null)).StatusCode);
    }
}
