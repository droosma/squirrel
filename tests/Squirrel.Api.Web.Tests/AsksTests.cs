using System.Net;
using System.Text;
using System.Text.Json;

namespace Squirrel.Tests;

/// <summary>The asks routes through the web host with the in-memory ask store (capture contract v11).</summary>
public class AsksTests
{
    private static async Task<(HttpStatusCode Status, string Body)> Send(HttpClient client, HttpMethod method, string path, string user = "github:42", string? body = null, string? origin = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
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

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    [Fact]
    public async Task An_ask_is_created_listed_read_and_rerun()
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();

        var created = await Send(client, HttpMethod.Post, "/api/asks", body: """{"question":"What do I know?"}""");
        Assert.Equal(HttpStatusCode.Accepted, created.Status);
        var id = Json(created.Body).GetProperty("id").GetString();

        var read = await Send(client, HttpMethod.Get, $"/api/asks/{id}");
        Assert.Equal(HttpStatusCode.OK, read.Status);
        Assert.Equal("pending", Json(read.Body).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Accepted, (await Send(client, HttpMethod.Post, $"/api/asks/{id}/rerun")).Status);
        Assert.Equal(2, Json((await Send(client, HttpMethod.Get, "/api/asks")).Body).GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData("/api/asks")]
    [InlineData("/api/asks/some-id/rerun")]
    public async Task The_posts_refuse_another_origin(string path)
    {
        using var factory = new WebHostFactory("Development", true);

        var refused = await Send(factory.Client(), HttpMethod.Post, path, origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Contains("forbidden-origin", refused.Body);
    }
}
