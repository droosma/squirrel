using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The reading queue routes through the web host with the in-memory queue store (capture contract v10).</summary>
public class QueueTests
{
    private static async Task<(HttpStatusCode Status, string Body)> Send(HttpClient client, HttpMethod method, string path, string? body = null, string? origin = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(WebHostFactory.TestUserHeader, "github:42");
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static string[] Ids(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public async Task A_capture_is_listed_once_settled_and_done_add_archive_and_delete_change_the_list()
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();
        var id = Guid.NewGuid().ToString();
        var capture = $$"""{"schemaVersion":2,"id":"{{id}}","url":"https://example.com/a","capturedAt":"2026-12-01T00:00:00Z","client":"pwa/1"}""";
        Assert.Equal(HttpStatusCode.Created, (await Send(client, HttpMethod.Post, "/api/captures", capture)).Status);
        await factory.Services.GetRequiredService<ICaptureStore>()
            .UpdatePipelineAsync(id, item => item with { Status = CaptureStatus.Summarised }, default);
        async Task<string[]> Queued() => Ids((await Send(client, HttpMethod.Get, "/api/queue")).Body);

        Assert.Equal([id], await Queued());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Post, $"/api/captures/{id}/done")).Status);
        Assert.Empty(await Queued());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Post, $"/api/captures/{id}/queue")).Status);
        Assert.Equal([id], await Queued());
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Patch, $"/api/captures/{id}", """{"archived":true}""")).Status);
        Assert.Empty(await Queued());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Post, $"/api/captures/{id}/queue")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Delete, $"/api/captures/{id}")).Status);
        Assert.Empty(await Queued());
    }

    [Fact]
    public async Task An_item_added_after_it_settled_is_counted_and_gets_an_estimate()
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();
        var id = Guid.NewGuid().ToString();
        var capture = $$"""{"schemaVersion":2,"id":"{{id}}","url":"https://example.com/a","capturedAt":"2026-12-01T00:00:00Z","client":"pwa/1","queue":false}""";
        Assert.Equal(HttpStatusCode.Created, (await Send(client, HttpMethod.Post, "/api/captures", capture)).Status);
        Assert.True(await factory.Services.GetRequiredService<IContentStore>().SaveAsync(id, Artifacts.Text, new string('x', 2300), default));
        await factory.Services.GetRequiredService<ICaptureStore>()
            .UpdatePipelineAsync(id, item => item with { Status = CaptureStatus.Summarised }, default);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Post, $"/api/captures/{id}/queue")).Status);

        var body = JsonDocument.Parse((await Send(client, HttpMethod.Get, "/api/queue")).Body).RootElement;
        Assert.Equal(1, body.GetProperty("unreadCount").GetInt32());
        var estimate = Assert.Single(body.GetProperty("items").EnumerateArray()).GetProperty("estimate");
        Assert.Equal((100, "read"), (estimate.GetProperty("seconds").GetInt32(), estimate.GetProperty("kind").GetString()));
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("done")]
    public async Task The_posts_refuse_another_origin(string route)
    {
        using var factory = new WebHostFactory("Development", true);

        var (status, body) = await Send(factory.Client(), HttpMethod.Post, $"/api/captures/x/{route}", origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("\"error\":\"forbidden-origin\"", body);
    }
}
