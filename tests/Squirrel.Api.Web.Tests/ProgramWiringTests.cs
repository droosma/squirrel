using System.Net;
using System.Text;

namespace Squirrel.Tests;

/// <summary>
/// Program.cs wiring. Each test builds its own host: a host shared by a test class is built once, so mutation testing
/// cannot switch a mutant of the host setup on for the tests that use it.
/// </summary>
public class ProgramWiringTests
{
    private const string User = "github:42";

    private static async Task<HttpResponseMessage> Send(WebHostFactory factory, HttpMethod method, string path, string? json = null, string? origin = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebHostFactory.TestUserHeader, User);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return await factory.Client().SendAsync(request);
    }

    private static string Capture(string id) =>
        $$"""{"schemaVersion":2,"id":"{{id}}","url":"https://www.example.org/page","capturedAt":"2026-11-29T10:00:00Z","client":"extension/1"}""";

    private static async Task<(WebHostFactory Factory, string Id)> Seeded()
    {
        var factory = new WebHostFactory(testAuth: true);
        var id = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Created, (await Send(factory, HttpMethod.Post, "/api/captures", Capture(id))).StatusCode);
        return (factory, id);
    }

    [Fact]
    public async Task Get_one_route_is_mapped()
    {
        var (factory, id) = await Seeded();
        using var _ = factory;
        Assert.Equal(HttpStatusCode.OK, (await Send(factory, HttpMethod.Get, "/api/captures/" + id)).StatusCode);
    }

    [Fact]
    public async Task Patch_route_is_mapped()
    {
        var (factory, id) = await Seeded();
        using var _ = factory;
        Assert.Equal(HttpStatusCode.OK, (await Send(factory, HttpMethod.Patch, "/api/captures/" + id, """{"note":"n"}""")).StatusCode);
    }

    [Fact]
    public async Task Delete_route_is_mapped_and_answers_204_with_no_body()
    {
        var (factory, id) = await Seeded();
        using var _ = factory;
        var response = await Send(factory, HttpMethod.Delete, "/api/captures/" + id);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Reprocess_route_is_mapped()
    {
        var (factory, id) = await Seeded();
        using var _ = factory;
        Assert.Equal(HttpStatusCode.Accepted, (await Send(factory, HttpMethod.Post, $"/api/captures/{id}/reprocess")).StatusCode);
    }

    [Fact]
    public async Task Share_target_redirects_to_share_lost()
    {
        using var factory = new WebHostFactory(testAuth: true);
        var response = await factory.Client().GetAsync("/share-target");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/index.html?share=lost", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Root_serves_the_index_page_and_the_security_headers_are_set()
    {
        using var factory = new WebHostFactory(testAuth: true);
        var response = await factory.Client().GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<html", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task A_post_from_a_configured_extension_origin_is_allowed()
    {
        using var factory = new WebHostFactory("Development", true, ("Auth:ExtensionOrigins", "chrome-extension://abc"));
        var ok = await Send(factory, HttpMethod.Post, "/api/captures", Capture(Guid.NewGuid().ToString()), "chrome-extension://abc");
        var other = await Send(factory, HttpMethod.Post, "/api/captures", Capture(Guid.NewGuid().ToString()), "chrome-extension://zzz");
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
    }
}
