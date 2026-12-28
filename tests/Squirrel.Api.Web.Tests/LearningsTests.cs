using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The /api/learnings routes through the web host with the in-memory stores (capture contract v23).</summary>
public sealed class LearningsTests : IDisposable
{
    private static readonly KnowledgeOwner Me = new("github", "42");
    private readonly WebHostFactory factory = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43"));
    private readonly HttpClient client;

    public LearningsTests() => client = factory.Client();

    public void Dispose() => factory.Dispose();

    private T Service<T>() where T : notnull => factory.Services.GetRequiredService<T>();

    private async Task<(HttpStatusCode Status, JsonElement Body)> Send(HttpMethod method, string path, string? body = null, string? user = "github:42", string? origin = null, string type = "application/json")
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
            request.Content = new StringContent(body, Encoding.UTF8, type);
        }

        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }

    private async Task<string> LearnAsync(string itemId, string text, string? joinId = null, string? askId = null, string user = "42")
    {
        var item = new CaptureItem(itemId, 2, "https://example.com/" + itemId, "Title " + itemId, null, null, "web", "captured",
            "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z")
        { Owner = new ItemOwner("github", user) };
        await Service<ICaptureStore>().CreateIfAbsentAsync(item, default);
        var result = await Service<ILearningStore>().ReplaceForItemAsync(new KnowledgeOwner("github", user), itemId,
            [new LearningEntry(text, "why " + text, null, "quote", 0, joinId, askId)], default);
        return Assert.Single(result.Ids);
    }

    private static string Code(JsonElement body) => body.GetProperty("error").GetString()!;

    private static List<string> Ids(JsonElement list) => [.. list.GetProperty("learnings").EnumerateArray().Select(l => l.GetProperty("id").GetString()!)];

    [Fact]
    public async Task The_list_sorts_by_sources_then_links_then_newest_and_counts_all_ticked_ones()
    {
        var two = await LearnAsync("a", "two sources");
        await LearnAsync("b", "two sources", two);
        var linked = await LearnAsync("c", "two links one source");
        await LearnAsync("d", "two links one source", linked);
        await Service<IKnowledgeStore>().AddLinkAsync(Me, new KnowledgeLink("mentions", "d", "c", "model", "d"), default);
        var older = await LearnAsync("e", "older");
        await Task.Delay(5);
        var newest = await LearnAsync("f", "newest");
        await LearnAsync("g", "theirs", user: "43");
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, $"/api/learnings/{older}", """{"done":true,"extra":1}""")).Status);

        var (status, heard) = await Send(HttpMethod.Get, "/api/learnings?sort=&todo=");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([two, linked, newest, older], Ids(heard));
        Assert.Equal((4, 1), (heard.GetProperty("total").GetInt32(), heard.GetProperty("done").GetInt32()));
        Assert.Equal(6, heard.GetProperty("links").GetInt32());
        Assert.Equal(JsonValueKind.Null, heard.GetProperty("continuationToken").ValueKind);
        Assert.Equal(["createdAt", "done", "how", "id", "links", "sources", "text", "why"],
            heard.GetProperty("learnings")[1].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal((2, 1), (heard.GetProperty("learnings")[1].GetProperty("links").GetInt32(), heard.GetProperty("learnings")[1].GetProperty("sources").GetInt32()));

        Assert.Equal(newest, Ids((await Send(HttpMethod.Get, "/api/learnings?sort=newest")).Body)[0]);
        var (_, todo) = await Send(HttpMethod.Get, "/api/learnings?todo=true");
        Assert.Equal([two, linked, newest], Ids(todo));
        Assert.Equal((4, 1), (todo.GetProperty("total").GetInt32(), todo.GetProperty("done").GetInt32()));
    }

    [Fact]
    public async Task A_second_page_has_the_rest_and_the_same_counts()
    {
        for (var i = 0; i < 51; i++)
        {
            await LearnAsync($"p{i}", $"learning {i}");
        }

        var (_, first) = await Send(HttpMethod.Get, "/api/learnings");
        var token = first.GetProperty("continuationToken").GetString()!;
        var (status, second) = await Send(HttpMethod.Get, "/api/learnings?continuationToken=" + token);
        var (otherStatus, other) = await Send(HttpMethod.Get, "/api/learnings?sort=newest&continuationToken=" + token);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((50, 1), (Ids(first).Count, Ids(second).Count));
        Assert.Equal((51, 51), (first.GetProperty("total").GetInt32(), second.GetProperty("total").GetInt32()));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-continuation-token"), (otherStatus, Code(other)));
    }

    [Theory]
    [InlineData("sort=oldest", "invalid-filter")]
    [InlineData("todo=yes", "invalid-filter")]
    [InlineData("continuationToken=nonsense", "invalid-continuation-token")]
    public async Task A_bad_query_gives_400(string query, string code)
    {
        var (status, body) = await Send(HttpMethod.Get, "/api/learnings?" + query);

        Assert.Equal((HttpStatusCode.BadRequest, code), (status, Code(body)));
    }

    [Fact]
    public async Task A_topic_filters_the_list_and_the_counts_and_another_users_topic_is_empty()
    {
        var inside = await LearnAsync("a", "inside");
        await LearnAsync("b", "outside");
        await LearnAsync("c", "theirs", user: "43");
        var knowledge = Service<IKnowledgeStore>();
        var topic = (await knowledge.CreateTopicAsync(Me, "Mine", "topic", "active", null, null, default))!;
        await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", topic.Id, "owner"), default);
        var them = new KnowledgeOwner("github", "43");
        var theirs = (await knowledge.CreateTopicAsync(them, "Theirs", "topic", "active", null, null, default))!;
        await knowledge.AddLinkAsync(them, new KnowledgeLink("item-topic", "c", theirs.Id, "owner"), default);

        var (_, mine) = await Send(HttpMethod.Get, "/api/learnings?topicId=" + topic.Id);
        Assert.Equal([inside], Ids(mine));
        Assert.Equal(1, mine.GetProperty("total").GetInt32());
        foreach (var other in new[] { theirs.Id, "nope", "%00" })
        {
            var (status, body) = await Send(HttpMethod.Get, "/api/learnings?topicId=" + other);
            Assert.Equal((HttpStatusCode.OK, 0), (status, body.GetProperty("total").GetInt32()));
            Assert.Empty(Ids(body));
        }
    }

    [Fact]
    public async Task One_learning_has_its_sources_with_item_and_creator_and_its_questions()
    {
        var other = await LearnAsync("z", "other idea");
        var id = await LearnAsync("a", "the idea");
        await LearnAsync("b", "the same idea", id, other);
        var knowledge = Service<IKnowledgeStore>();
        var maker = await knowledge.UpsertEntityAsync(Me, "person", "Maker", [], default);
        await knowledge.AddLinkAsync(Me, new KnowledgeLink("created-by", "b", maker.Id, "model", "b"), default);
        await knowledge.AddLinkAsync(Me, new KnowledgeLink("mentions", "b", "a", "model", "b"), default);
        await Service<ICaptureStore>().UpdatePipelineAsync("a", i => i with { DisplayTitle = "Shown" }, default);

        var (status, body) = await Send(HttpMethod.Get, $"/api/learnings/{id}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((id, "the idea", 2), (body.GetProperty("id").GetString(), body.GetProperty("text").GetString(), body.GetProperty("links").GetInt32()));
        var sources = body.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(["a", "b"], sources.Select(s => s.GetProperty("itemId").GetString()));
        Assert.Equal(("Shown", "https://example.com/a", "web", true),
            (sources[0].GetProperty("title").GetString(), sources[0].GetProperty("url").GetString(), sources[0].GetProperty("sourceType").GetString(), sources[0].GetProperty("original").GetBoolean()));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (sources[0].GetProperty("creator").ValueKind, sources[0].GetProperty("about").ValueKind));
        Assert.Equal(("Title b", "Maker", "a", "the same idea", "quote", false),
            (sources[1].GetProperty("title").GetString(), sources[1].GetProperty("creator").GetString(), sources[1].GetProperty("about").GetString(),
             sources[1].GetProperty("text").GetString(), sources[1].GetProperty("quote").GetString(), sources[1].GetProperty("original").GetBoolean()));
        var ask = Assert.Single(body.GetProperty("asks").EnumerateArray());
        Assert.Equal((other, "other idea", "why other idea"), (ask.GetProperty("id").GetString(), ask.GetProperty("text").GetString(), ask.GetProperty("why").GetString()));
    }

    [Fact]
    public async Task Split_gives_two_learnings_and_answer_same_removes_the_other()
    {
        var id = await LearnAsync("a", "idea");
        await LearnAsync("b", "idea again", id);

        var (splitStatus, split) = await Send(HttpMethod.Post, $"/api/learnings/{id}/split", """{"itemId":"b"}""");
        var otherId = split.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.OK, splitStatus);
        Assert.Equal(1, (await Send(HttpMethod.Get, $"/api/learnings/{id}")).Body.GetProperty("links").GetInt32());
        Assert.Equal("idea again", (await Send(HttpMethod.Get, $"/api/learnings/{otherId}")).Body.GetProperty("text").GetString());

        var (lastStatus, last) = await Send(HttpMethod.Post, $"/api/learnings/{id}/split", """{"itemId":"a"}""");
        Assert.Equal((HttpStatusCode.Conflict, "last-source"), (lastStatus, Code(last)));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/learnings/{id}/split", """{"itemId":"b"}""")).Status);

        var apart = await Send(HttpMethod.Post, $"/api/learnings/{id}/answer", $$"""{"otherId":"{{otherId}}","same":false}""");
        Assert.Equal((HttpStatusCode.OK, id), (apart.Status, apart.Body.GetProperty("id").GetString()));

        for (var time = 0; time < 2; time++)
        {
            var (status, body) = await Send(HttpMethod.Post, $"/api/learnings/{id}/answer", $$"""{"otherId":"{{otherId}}","same":true}""");
            Assert.Equal(time == 0 ? HttpStatusCode.OK : HttpStatusCode.NotFound, status);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/learnings/{otherId}")).Status);
        Assert.Equal(2, (await Send(HttpMethod.Get, $"/api/learnings/{id}")).Body.GetProperty("links").GetInt32());
    }

    [Theory]
    [InlineData("PATCH", "", "[]")]
    [InlineData("PATCH", "", "{\"done\":\"true\"}")]
    [InlineData("PATCH", "", "{")]
    [InlineData("POST", "/split", "{}")]
    [InlineData("POST", "/split", "{\"itemId\":1}")]
    [InlineData("POST", "/split", "{\"itemId\":\"\\ud800\"}")]
    [InlineData("POST", "/answer", "{\"otherId\":\"x\"}")]
    [InlineData("POST", "/answer", "{\"same\":true}")]
    [InlineData("POST", "/answer", "{\"otherId\":\"nope\",\"same\":true}")]
    public async Task A_bad_body_gives_400_before_the_lookup(string method, string route, string body)
    {
        var (status, error) = await Send(new HttpMethod(method), "/api/learnings/nope" + route, body);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-body"), (status, Code(error)));
    }

    [Fact]
    public async Task Another_user_and_an_unknown_id_get_404_and_change_nothing()
    {
        var id = await LearnAsync("a", "mine");
        await LearnAsync("b", "mine too", id);
        var theirs = await LearnAsync("c", "theirs", user: "43");

        foreach (var (learning, user) in new[] { (id, "github:43"), ("nope", "github:42") })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/api/learnings/{learning}", user: user)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Patch, $"/api/learnings/{learning}", """{"done":true}""", user)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/learnings/{learning}/split", """{"itemId":"b"}""", user)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/learnings/{learning}/answer", $$"""{"otherId":"{{theirs}}","same":true}""", user)).Status);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/learnings/{id}/answer", $$"""{"otherId":"{{theirs}}","same":true}""")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/learnings/{id}/split", """{"itemId":"c"}""")).Status);
        Assert.Equal([theirs], Ids((await Send(HttpMethod.Get, "/api/learnings", user: "github:43")).Body));
        var (_, mine) = await Send(HttpMethod.Get, "/api/learnings");
        Assert.Equal([id], Ids(mine));
        Assert.Equal((0, 2), (mine.GetProperty("done").GetInt32(), mine.GetProperty("learnings")[0].GetProperty("links").GetInt32()));
    }

    [Fact]
    public async Task An_id_with_a_null_character_is_unknown()
    {
        var id = await LearnAsync("a", "mine");

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/learnings/{id}/split", """{"itemId":"a\u0000"}""")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, $"/api/learnings/{id}/answer", """{"otherId":"a\u0000","same":true}""")).Status);
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("GET", "/x")]
    [InlineData("PATCH", "/x")]
    [InlineData("POST", "/x/split")]
    [InlineData("POST", "/x/answer")]
    public async Task Without_a_login_each_route_gives_401_and_an_unlisted_user_gives_403(string method, string route)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(new HttpMethod(method), "/api/learnings" + route, user: null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(new HttpMethod(method), "/api/learnings" + route, user: "github:99")).Status);
    }

    [Theory]
    [InlineData("PATCH", "")]
    [InlineData("POST", "/split")]
    [InlineData("POST", "/answer")]
    public async Task The_write_routes_apply_the_request_checks(string method, string route)
    {
        var path = "/api/learnings/x" + route;

        var foreign = await Send(new HttpMethod(method), path, "{}", origin: "https://evil.example");
        var plain = await Send(new HttpMethod(method), path, "{}", type: "text/plain");
        var large = await Send(new HttpMethod(method), path, new string(' ', 1024 * 1024 + 1));

        Assert.Equal((HttpStatusCode.Forbidden, "forbidden-origin"), (foreign.Status, Code(foreign.Body)));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, plain.Status);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.Status);
    }
}
