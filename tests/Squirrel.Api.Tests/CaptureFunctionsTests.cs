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
        var endpoints = new CaptureEndpoints(service, AllowList.Parse("aad:u-allowed"), OwnerPolicy.FromConfiguration("aad:u-allowed", null), new ListLogger<CaptureEndpoints>());
        functions = new CaptureFunctions(endpoints, ExtensionOrigins.Parse("chrome-extension://abc"));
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
    public async Task Counts_has_its_own_route_that_the_id_route_does_not_take_and_applies_the_same_rules()
    {
        await Post(Allowed);
        async Task<FakeHttpResponseData> Counts(string query, string? principal) =>
            (FakeHttpResponseData)await functions.CountCaptures(new FakeHttpRequestData("GET", Url + "/counts" + query, null, principal), CancellationToken.None);

        var ok = await Counts("?status=captured", Allowed);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("""{"total":1,"status":{"captured":1},"sourceType":{"github":1}}""", ok.ReadBody());
        Assert.Equal(HttpStatusCode.BadRequest, (await Counts("?" + string.Join("&", Enumerable.Repeat("status=x", 11)), Allowed)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Counts("", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Counts("", NotAllowed)).StatusCode);

        var routes = typeof(CaptureFunctions).GetMethods()
            .Select(m => m.GetParameters().Select(p => p.GetCustomAttributes(typeof(Microsoft.Azure.Functions.Worker.HttpTriggerAttribute), false)).SelectMany(a => a).Cast<Microsoft.Azure.Functions.Worker.HttpTriggerAttribute>().SingleOrDefault())
            .Where(t => t is not null && t.Methods.Contains("get")).Select(t => t!.Route).ToList();
        Assert.Contains("captures/counts", routes);
        Assert.Contains("captures/{id}", routes);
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

    [Fact]
    public async Task Get_passes_repeated_tag_values()
    {
        store.Items[Id] = Item() with { Tags = ["a", "b"] };

        var both = await Get("?tag=a&tag=b", Allowed);
        var missing = await Get("?tag=a&tag=c", Allowed);

        Assert.Equal(1, JsonDocument.Parse(both.ReadBody()).RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(0, JsonDocument.Parse(missing.ReadBody()).RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Patch_passes_the_id_and_body_and_writes_the_item()
    {
        await Post(Allowed);

        var response = (FakeHttpResponseData)await functions.PatchCapture(new FakeHttpRequestData("PATCH", Url + "/" + Id, """{"note":"new"}""", Allowed), Id, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("new", JsonDocument.Parse(response.ReadBody()).RootElement.GetProperty("note").GetString());
        Assert.Equal("new", store.Items[Id].Note);
    }

    [Fact]
    public async Task Patch_without_principal_is_401()
    {
        var response = (FakeHttpResponseData)await functions.PatchCapture(new FakeHttpRequestData("PATCH", Url + "/x", "{}", null), "x", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Delete_is_204_with_no_body_then_404()
    {
        await Post(Allowed);

        var deleted = (FakeHttpResponseData)await functions.DeleteCapture(new FakeHttpRequestData("DELETE", Url + "/" + Id, null, Allowed), Id, CancellationToken.None);
        var again = (FakeHttpResponseData)await functions.DeleteCapture(new FakeHttpRequestData("DELETE", Url + "/" + Id, null, Allowed), Id, CancellationToken.None);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal("", deleted.ReadBody());
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Contains("not-found", again.ReadBody());
    }

    [Fact]
    public async Task Reprocess_is_202_and_queues_a_reprocess_job()
    {
        await Post(Allowed);
        queue.Messages.Clear();

        var response = (FakeHttpResponseData)await functions.ReprocessCapture(
            new FakeHttpRequestData("POST", Url + "/" + Id + "/reprocess", """{"fromStep":"summarise"}""", Allowed), Id, CancellationToken.None);
        var denied = (FakeHttpResponseData)await functions.ReprocessCapture(new FakeHttpRequestData("POST", Url + "/x/reprocess", null, NotAllowed), "x", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("captured", JsonDocument.Parse(response.ReadBody()).RootElement.GetProperty("status").GetString());
        Assert.Equal([new ProcessingMessage(Id, "reprocess", "summarise")], queue.Messages);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Tags_lists_tags_and_checks_access()
    {
        store.Items[Id] = Item() with { Tags = ["rust"] };

        var allowed = (FakeHttpResponseData)await functions.ListTags(new FakeHttpRequestData("GET", "http://localhost:7071/api/tags", null, Allowed), CancellationToken.None);
        var other = (FakeHttpResponseData)await functions.ListTags(new FakeHttpRequestData("GET", "http://localhost:7071/api/tags", null, NotAllowed), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("rust", JsonDocument.Parse(allowed.ReadBody()).RootElement.GetProperty("tags")[0].GetProperty("tag").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
    }

    private static CaptureItem Item() =>
        new(Id, 2, "https://github.com/o/r", null, null, "n", "github", "captured", "2026-11-27T20:15:30.000Z", "2026-11-27T21:00:00.000Z", "pwa/1", null, [],
            [], null, "2026-11-27T21:00:00.000Z");

    [Theory]
    [InlineData("Origin", "https://evil.example", HttpStatusCode.Forbidden, "forbidden-origin")]
    [InlineData("Sec-Fetch-Site", "cross-site", HttpStatusCode.Forbidden, "forbidden-origin")]
    [InlineData("Content-Type", "text/plain", HttpStatusCode.UnsupportedMediaType, "unsupported-media-type")]
    public async Task Post_from_another_site_or_with_a_non_json_body_is_refused_and_stores_nothing(string header, string value, HttpStatusCode status, string code)
    {
        var response = (FakeHttpResponseData)await functions.PostCapture(new FakeHttpRequestData("POST", Url, Body(), Allowed, (header, value)), CancellationToken.None);

        Assert.Equal(status, response.StatusCode);
        Assert.Contains($"\"error\":\"{code}\"", response.ReadBody());
        Assert.Equal(HttpStatusCode.OK, (await Get("", Allowed)).StatusCode);
        Assert.DoesNotContain(Id, (await Get("", Allowed)).ReadBody());
    }

    [Fact]
    public async Task Delete_with_another_origin_is_refused_but_the_app_origin_and_an_extension_origin_pass()
    {
        var other = (FakeHttpResponseData)await functions.DeleteCapture(new FakeHttpRequestData("DELETE", Url + "/" + Id, null, Allowed, ("Origin", "https://evil.example")), Id, CancellationToken.None);
        var app = (FakeHttpResponseData)await functions.DeleteCapture(new FakeHttpRequestData("DELETE", Url + "/" + Id, null, Allowed, ("Origin", "http://localhost:7071")), Id, CancellationToken.None);
        var extension = (FakeHttpResponseData)await functions.DeleteCapture(new FakeHttpRequestData("DELETE", Url + "/" + Id, null, Allowed, ("Origin", "chrome-extension://abc")), Id, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, app.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, extension.StatusCode);
    }
}
