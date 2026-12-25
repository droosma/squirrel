using System.Net;
using System.Text;
using System.Text.Json;

namespace Squirrel.Tests;

/// <summary>The research routes through the web host with the in-memory stores (capture contract v18).</summary>
public class ResearchTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static async Task<(HttpStatusCode Status, string Body)> Send(HttpClient client, HttpMethod method, string path, string? body = null, string? user = "github:42", string? origin = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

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

    private static string? ResearchId(JsonElement topic) => topic.GetProperty("researchId").GetString();

    [Fact]
    public async Task A_research_is_started_read_changed_and_shown_on_its_topic()
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();

        const string start = """{"question":"Can I run a useful AI model at home?"}""";
        var created = await Send(client, HttpMethod.Post, "/api/research", start);
        Assert.Equal(HttpStatusCode.Accepted, created.Status);
        var id = Json(created.Body).GetProperty("id").GetString()!;
        var topicId = Json(created.Body).GetProperty("topicId").GetString()!;

        var read = await Send(client, HttpMethod.Get, $"/api/research/{id}");
        Assert.Equal(HttpStatusCode.OK, read.Status);
        Assert.Equal("pending", Json(read.Body).GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, Json(read.Body).GetProperty("answer").ValueKind);
        output.WriteLine($"POST /api/research {start}\n{(int)created.Status} {created.Body}\nGET /api/research/{id}\n{(int)read.Status} {read.Body}");

        var added = await Send(client, HttpMethod.Post, $"/api/research/{id}/questions", """{"text":"What does it cost?"}""");
        Assert.Equal(HttpStatusCode.Created, added.Status);
        Assert.Equal("user", Json(added.Body).GetProperty("origin").GetString());

        var list = Json((await Send(client, HttpMethod.Get, "/api/topics")).Body);
        Assert.Equal(id, ResearchId(Assert.Single(list.GetProperty("topics").EnumerateArray())));
        Assert.Equal(id, ResearchId(Json((await Send(client, HttpMethod.Get, $"/api/topics/{topicId}")).Body)));

        var stopped = await Send(client, HttpMethod.Patch, $"/api/research/{id}", """{"stopped":true}""");
        Assert.Equal(HttpStatusCode.OK, stopped.Status);
        Assert.True(Json(stopped.Body).GetProperty("stopped").GetBoolean());
        Assert.Null(ResearchId(Assert.Single(Json((await Send(client, HttpMethod.Get, "/api/topics")).Body).GetProperty("topics").EnumerateArray())));
        Assert.Null(ResearchId(Json((await Send(client, HttpMethod.Get, $"/api/topics/{topicId}")).Body)));
    }

    [Theory]
    [InlineData("POST", "/api/research")]
    [InlineData("PATCH", "/api/research/some-id")]
    [InlineData("POST", "/api/research/some-id/questions")]
    public async Task The_writes_refuse_no_login_and_another_origin(string method, string path)
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(client, new HttpMethod(method), path, "{}", user: null)).Status);
        var refused = await Send(client, new HttpMethod(method), path, "{}", origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Contains("forbidden-origin", refused.Body);
    }
}
