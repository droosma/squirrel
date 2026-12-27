using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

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

    private static string? StoppedResearchId(JsonElement topic) => topic.GetProperty("stoppedResearchId").GetString();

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
        var runningTopic = Json((await Send(client, HttpMethod.Get, $"/api/topics/{topicId}")).Body);
        Assert.Equal((id, null), (ResearchId(runningTopic), StoppedResearchId(runningTopic)));

        var stopped = await Send(client, HttpMethod.Patch, $"/api/research/{id}", """{"stopped":true}""");
        Assert.Equal(HttpStatusCode.OK, stopped.Status);
        Assert.True(Json(stopped.Body).GetProperty("stopped").GetBoolean());
        var stoppedList = Assert.Single(Json((await Send(client, HttpMethod.Get, "/api/topics")).Body).GetProperty("topics").EnumerateArray());
        var stoppedTopic = Json((await Send(client, HttpMethod.Get, $"/api/topics/{topicId}")).Body);
        Assert.Equal((null, id), (ResearchId(stoppedList), StoppedResearchId(stoppedList)));
        Assert.Equal((null, id), (ResearchId(stoppedTopic), StoppedResearchId(stoppedTopic)));
        output.WriteLine($"GET /api/topics/{topicId} (stopped)\n{stoppedTopic}");
    }

    [Fact]
    public async Task A_question_is_asked_listed_and_its_answer_kept()
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();
        var id = Json((await Send(client, HttpMethod.Post, "/api/research", """{"question":"Can I run AI at home?"}""")).Body).GetProperty("id").GetString()!;

        const string question = """{"question":"Is it cheaper than a subscription?"}""";
        var asked = await Send(client, HttpMethod.Post, $"/api/research/{id}/messages", question);
        Assert.Equal(HttpStatusCode.Accepted, asked.Status);
        Assert.Equal("pending", Json(asked.Body).GetProperty("status").GetString());
        var messageId = Json(asked.Body).GetProperty("id").GetString()!;
        var store = factory.Services.GetRequiredService<IResearchStore>();
        await store.CompleteMessageAsync(messageId, "Yes, after two years [1].", ["itemA"], true, FindingKind.OneSource, default);

        var listed = await Send(client, HttpMethod.Get, $"/api/research/{id}/messages");
        Assert.Equal(HttpStatusCode.OK, listed.Status);
        Assert.Equal(messageId, Assert.Single(Json(listed.Body).GetProperty("messages").EnumerateArray()).GetProperty("id").GetString());

        var kept = await Send(client, HttpMethod.Post, $"/api/research/{id}/messages/{messageId}/keep");
        Assert.Equal(HttpStatusCode.OK, kept.Status);
        Assert.Equal("chat", Json(kept.Body).GetProperty("origin").GetString());
        var again = await Send(client, HttpMethod.Post, $"/api/research/{id}/messages/{messageId}/keep");
        Assert.Equal(kept, again);
        output.WriteLine($"POST /api/research/{id}/messages {question}\n{(int)asked.Status} {asked.Body}\nPOST /api/research/{id}/messages/{messageId}/keep\n{(int)kept.Status} {kept.Body}\nPOST (second call)\n{(int)again.Status} {again.Body}");
    }

    [Fact]
    public async Task The_read_of_a_research_holds_the_reason_of_each_finding()
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();
        var id = Json((await Send(client, HttpMethod.Post, "/api/research", """{"question":"Can I run AI at home?"}""")).Body).GetProperty("id").GetString()!;
        var store = factory.Services.GetRequiredService<IResearchStore>();
        var run = (await store.BeginRunAsync(id, default))!.Value;
        await store.FinishRunAsync(id, run,
            new ResearchResult("Yes [1].", ["itemA"], [new ResearchResultFinding("It runs [1].", ["itemA"], FindingKind.OneSource, "It is small.")], [], []), default);
        var messageId = Json((await Send(client, HttpMethod.Post, $"/api/research/{id}/messages", """{"question":"Is it cheaper?"}""")).Body).GetProperty("id").GetString()!;
        await store.CompleteMessageAsync(messageId, "Yes [1].", ["itemA"], true, FindingKind.OneSource, default);
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Post, $"/api/research/{id}/messages/{messageId}/keep")).Status);

        var findings = Json((await Send(client, HttpMethod.Get, $"/api/research/{id}")).Body).GetProperty("findings");

        Assert.Equal([("model", "It is small."), ("chat", null)],
            findings.EnumerateArray().Select(f => (f.GetProperty("origin").GetString()!, f.GetProperty("why").GetString())));
    }

    [Fact]
    public async Task A_suggested_source_is_kept_or_skipped_and_a_question_looked_at()
    {
        using var factory = new WebHostFactory("Development", true);
        var client = factory.Client();
        var id = Json((await Send(client, HttpMethod.Post, "/api/research", """{"question":"Can I run AI at home?"}""")).Body).GetProperty("id").GetString()!;
        var store = factory.Services.GetRequiredService<IResearchStore>();
        await store.AddSuggestionsAsync(id,
        [
            new ResearchSuggestion("", "Widget", "https://github.com/acme/widget", "github", "It runs at home.", "", "", null),
            new ResearchSuggestion("", "Paper", "https://arxiv.org/abs/1", "arxiv", "It measures the cost.", "", "", null),
        ], 5, default);
        var suggestions = Json((await Send(client, HttpMethod.Get, $"/api/research/{id}")).Body).GetProperty("suggestions").EnumerateArray()
            .ToDictionary(s => s.GetProperty("title").GetString()!, s => s.GetProperty("id").GetString()!);

        var keep = $"/api/research/{id}/suggestions/{suggestions["Widget"]}/keep";
        var kept = await Send(client, HttpMethod.Post, keep);
        Assert.Equal(HttpStatusCode.OK, kept.Status);
        Assert.Equal(kept, await Send(client, HttpMethod.Post, keep));
        var itemId = Json(kept.Body).GetProperty("itemId").GetString()!;
        Assert.DoesNotContain(itemId, (await Send(client, HttpMethod.Get, "/api/queue")).Body);
        var skip = $"/api/research/{id}/suggestions/{suggestions["Paper"]}/skip";
        var skipped = await Send(client, HttpMethod.Post, skip);
        Assert.Equal((HttpStatusCode.NoContent, ""), skipped);
        var refused = await Send(client, HttpMethod.Post, $"/api/research/{id}/suggestions/{suggestions["Paper"]}/keep");
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        output.WriteLine($"POST {keep}\n{(int)kept.Status} {kept.Body}\nPOST {skip}\n{(int)skipped.Status}\nPOST (keep after skip)\n{(int)refused.Status} {refused.Body}");

        var added = await Send(client, HttpMethod.Post, $"/api/research/{id}/questions", """{"text":"What does it cost?"}""");
        var looked = await Send(client, HttpMethod.Post, $"/api/research/{id}/questions/{Json(added.Body).GetProperty("id").GetString()}/look");
        Assert.Equal(HttpStatusCode.Accepted, looked.Status);
        Assert.Equal("looking", Json(looked.Body).GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("POST", "/api/research")]
    [InlineData("PATCH", "/api/research/some-id")]
    [InlineData("POST", "/api/research/some-id/questions")]
    [InlineData("POST", "/api/research/some-id/messages")]
    [InlineData("POST", "/api/research/some-id/messages/some-mid/keep")]
    [InlineData("POST", "/api/research/some-id/questions/some-qid/look")]
    [InlineData("POST", "/api/research/some-id/suggestions/some-sid/keep")]
    [InlineData("POST", "/api/research/some-id/suggestions/some-sid/skip")]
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
