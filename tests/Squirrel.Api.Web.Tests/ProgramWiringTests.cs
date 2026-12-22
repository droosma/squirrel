using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// Program.cs wiring. Each test builds its own host: a host shared by a test class is built once, so mutation testing
/// cannot switch a mutant of the host setup on for the tests that use it.
/// </summary>
public class ProgramWiringTests
{
    private const string User = "github:42";

    private static async Task<HttpResponseMessage> Send(WebApplicationFactory<Program> factory, HttpMethod method, string path, string? json = null, string? origin = null, string user = User)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        return await client.SendAsync(request);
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
    public async Task Recall_route_is_mapped_and_answers_only_the_callers_items()
    {
        using var factory = new WebHostFactory("Development", true, ("Auth:AllowedUsers", "github:42,github:43"));
        var id = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Created, (await Send(factory, HttpMethod.Post, "/api/captures", Capture(id))).StatusCode);

        await Send(factory, HttpMethod.Patch, "/api/captures/" + id, """{"note":"kleppmann"}""");
        var found = await (await Send(factory, HttpMethod.Get, "/api/recall?q=kleppmann")).Content.ReadAsStringAsync();
        Assert.Equal(id, JsonDocument.Parse(found).RootElement.GetProperty("items")[0].GetProperty("id").GetString());
        var other = await (await Send(factory, HttpMethod.Get, "/api/recall?q=kleppmann", user: "github:43")).Content.ReadAsStringAsync();
        Assert.Equal("""{"query":"kleppmann","items":[],"claims":[],"entities":[],"topics":[]}""", other);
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

    [Fact]
    public async Task With_no_instance_owner_the_host_warns_and_unowned_rows_stay_hidden()
    {
        var logs = new LogCollector();
        using var baseFactory = new WebHostFactory("Development", true);
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(logs)));

        // An item stored before the owner slice has no owner (D98).
        var id = Guid.NewGuid().ToString();
        await factory.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.org/old", null, null, null,
            "url", "captured", "2026-11-29T10:00:00Z", "2026-11-29T10:00:00Z", "test/1", null, [], [], null, "2026-11-29T10:00:00Z"), CancellationToken.None);

        var list = await Send(factory, HttpMethod.Get, "/api/captures");
        Assert.DoesNotContain(id, await list.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(factory, HttpMethod.Get, "/api/captures/" + id)).StatusCode);

        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("instance owner", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_an_instance_owner_set_the_host_does_not_warn_about_one()
    {
        var logs = new LogCollector();
        using var baseFactory = new WebHostFactory("Development", true, ("Auth:Owner", "github:42"));
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<ILoggerProvider>(logs)));

        await Send(factory, HttpMethod.Get, "/api/captures");

        Assert.DoesNotContain(logs.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("instance owner", StringComparison.Ordinal));
    }

    /// <summary>Collects every log entry of the host, so a test can assert on a startup warning.</summary>
    private sealed class LogCollector : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Collector(this);

        public void Dispose()
        {
        }

        private sealed class Collector(LogCollector owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
