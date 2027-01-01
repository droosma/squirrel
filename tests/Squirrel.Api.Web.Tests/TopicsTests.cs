using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET /api/topics and /api/topics/{id} through the web host (docs/capture-contract.md v7).</summary>
public class TopicsTests : IClassFixture<TopicsTests.Host>
{
    public sealed class Host : IDisposable
    {
        public WebHostFactory Factory { get; } = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43"));

        public void Dispose() => Factory.Dispose();
    }

    private static readonly KnowledgeOwner Me = new("github", "42");
    private readonly HttpClient client;
    private readonly IServiceProvider services;

    public TopicsTests(Host host)
    {
        client = host.Factory.Client();
        services = host.Factory.Services;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Get(string path, string? user = "github:42")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }

    private async Task ItemAsync(string id) =>
        _ = await services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, "T" + id, null, null, "web", "captured",
            "2026-11-0" + id + "T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z"), default);

    [Fact]
    public async Task Without_a_login_both_routes_give_401_and_an_unlisted_user_gives_403()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/topics", null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/topics/x", null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/topics", "github:99")).Status);
    }

    [Fact]
    public async Task An_unknown_topic_and_another_owners_topic_give_404_and_a_bad_state_gives_400()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var theirs = (await k.CreateTopicAsync(new KnowledgeOwner("github", "43"), "Theirs", "topic", "active", null, null, default))!;

        Assert.Equal(HttpStatusCode.NotFound, (await Get("/api/topics/nope")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/api/topics/" + theirs.Id)).Status);
        var (badState, error) = await Get("/api/topics?state=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, badState);
        Assert.Equal("invalid-state", error.GetProperty("error").GetString());
        Assert.NotEqual("", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_list_has_item_count_last_item_date_a_200_character_preview_and_the_latest_run()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = (await k.CreateTopicAsync(Me, "Preview", "topic", "active", null, null, default))!;
        await ItemAsync("1");
        await ItemAsync("2");
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "1", topic.Id, "owner"), default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "2", topic.Id, "owner"), default);
        await k.SetDigestAsync(Me, topic.Id, new string('x', 300), "2", 2, default);
        var (run, _) = await k.RequestDigestRunAsync(Me, default);

        var (status, body) = await Get("/api/topics?state=active");
        var entry = body.GetProperty("topics").EnumerateArray().Single(t => t.GetProperty("id").GetString() == topic.Id);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, entry.GetProperty("itemCount").GetInt32());
        Assert.Equal("2026-11-02T00:00:00.000Z", entry.GetProperty("lastItemAt").GetString());
        Assert.Equal(200, entry.GetProperty("digestPreview").GetString()!.Length);
        Assert.Equal((run.Id, "requested"), (body.GetProperty("digestRun").GetProperty("id").GetString(), body.GetProperty("digestRun").GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Two_items_that_name_the_same_repo_give_one_entry_with_both_item_ids()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = (await k.CreateTopicAsync(Me, "Repos", "topic", "active", null, null, default))!;
        foreach (var id in new[] { "3", "4", "5" })
        {
            await ItemAsync(id);
        }

        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "3", topic.Id, "owner"), default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "4", topic.Id, "owner"), default);
        var repo = await k.UpsertEntityAsync(Me, "project", "octo/squirrel", [], default);
        await k.SetEntityCheckAsync(Me, repo.Id, "https://github.com/octo/squirrel", EntityStatus.Confirmed, default);
        await k.AddLinkAsync(Me, new KnowledgeLink("entity-topic", repo.Id, topic.Id, "model"), default);
        foreach (var id in new[] { "3", "4", "5" })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", id, repo.Id, "model"), default);
        }

        var (status, body) = await Get("/api/topics/" + topic.Id);
        var repos = body.GetProperty("entities").GetProperty("project").EnumerateArray().ToList();

        Assert.Equal(HttpStatusCode.OK, status);
        var only = Assert.Single(repos);
        Assert.Equal("https://github.com/octo/squirrel", only.GetProperty("url").GetString());
        Assert.Equal("confirmed", only.GetProperty("status").GetString());
        Assert.Equal(["3", "4"], only.GetProperty("itemIds").EnumerateArray().Select(e => e.GetString()!).Order().ToArray());
        Assert.Equal(["3", "4"], body.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).Order().ToArray());
    }

    private async Task<KnowledgeTopic> TopicWithAsync(string name, int count)
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = (await k.CreateTopicAsync(Me, name, "topic", "active", null, null, default))!;
        for (var i = 0; i < count; i++)
        {
            await JoinAsync(topic, $"{name}-{i:000}");
        }

        return topic;
    }

    private async Task JoinAsync(KnowledgeTopic topic, string id)
    {
        await services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, null, null, null, "web", "captured",
            "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z"), default);
        await services.GetRequiredService<IKnowledgeStore>().AddLinkAsync(Me, new KnowledgeLink("item-topic", id, topic.Id, "owner"), default);
    }

    private static string[] Ids(JsonElement list) => [.. list.EnumerateArray().Select(e => e.GetProperty("id").GetString()!)];

    [Fact]
    public async Task Parts_of_50_give_each_item_once_also_when_one_arrives_between_two_parts()
    {
        var topic = await TopicWithAsync("inparts", 120);
        var path = $"/api/topics/{topic.Id}";

        var (status, first) = await Get(path + "?limit=50");
        await JoinAsync(topic, "inparts-late");
        var (_, second) = await Get($"{path}?limit=50&continuationToken={first.GetProperty("continuationToken").GetString()}");
        var (_, third) = await Get($"{path}?limit=50&continuationToken={second.GetProperty("continuationToken").GetString()}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("inparts-119", Ids(first.GetProperty("items"))[0]);
        Assert.Equal(120, first.GetProperty("itemCount").GetInt32());
        Assert.Equal(121, second.GetProperty("itemCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, third.GetProperty("continuationToken").ValueKind);
        Assert.Equal(Enumerable.Range(0, 120).Select(i => $"inparts-{i:000}").Reverse(),
            new[] { first, second, third }.SelectMany(part => Ids(part.GetProperty("items"))));
        Assert.Empty(second.GetProperty("entities").EnumerateObject());
        Assert.Empty(second.GetProperty("entityCounts").EnumerateObject());

        var (_, whole) = await Get(path);
        Assert.Equal("inparts-000", Ids(whole.GetProperty("items"))[0]);
        Assert.Equal(121, whole.GetProperty("items").GetArrayLength());
        Assert.False(whole.TryGetProperty("itemCount", out _));
        Assert.False(whole.TryGetProperty("continuationToken", out _));
    }

    [Fact]
    public async Task A_limit_above_200_counts_as_200_and_a_wrong_limit_or_token_gives_400()
    {
        var topic = await TopicWithAsync("limits", 201);
        var path = $"/api/topics/{topic.Id}";

        var (_, largest) = await Get(path + "?limit=99999999999999999999");

        Assert.Equal(200, largest.GetProperty("items").GetArrayLength());
        foreach (var (query, code) in new[]
        {
            ("?limit=0", "invalid-limit"), ("?limit=-1", "invalid-limit"), ("?limit=ten", "invalid-limit"), ("?continuationToken=5", "invalid-limit"),
            ("?limit=5&continuationToken=zz", "invalid-continuation-token"), ("/entities", "invalid-type"), ("/entities?type=film", "invalid-type"),
            ("/entities?type=book&limit=0", "invalid-limit"), ("/entities?type=book&continuationToken=%21", "invalid-continuation-token"),
            ("/entities?type=book&continuationToken=eA%3D%3D", "invalid-continuation-token"),
        })
        {
            var (status, error) = await Get(path + query);
            Assert.Equal((query, HttpStatusCode.BadRequest, code), (query, status, error.GetProperty("error").GetString()));
        }

        Assert.Equal(201, (await Get(path + "?limit=")).Body.GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(21)]
    public async Task The_links_of_an_entity_in_a_topic_come_in_parts_of_20(int count)
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = await TopicWithAsync($"links{count}", count + 1);
        var book = await k.UpsertEntityAsync(Me, "book", "linked book", [], default);
        for (var i = 0; i < count; i++)
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", $"links{count}-{i:000}", book.Id, "model"), default);
        }

        // An item of another topic and one of another user name it too.
        await TopicWithAsync($"elsewhere{count}", 1);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", $"elsewhere{count}-000", book.Id, "model"), default);
        var path = $"/api/topics/{topic.Id}/entities/{book.Id}/items";

        var (status, first) = await Get(path);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(count, first.GetProperty("itemCount").GetInt32());
        Assert.Equal(Enumerable.Range(0, count).Reverse().Take(20).Select(i => $"links{count}-{i:000}"), Ids(first.GetProperty("items")));
        var token = first.GetProperty("continuationToken").GetString();
        Assert.Equal(count > 20, token is not null);
        if (token is not null)
        {
            var (_, second) = await Get($"{path}?continuationToken={token}");
            Assert.Equal([$"links{count}-000"], Ids(second.GetProperty("items")));
            var item = second.GetProperty("items")[0];
            Assert.Equal(($"https://example.com/links{count}-000", "2026-11-01T00:00:00.000Z"), (item.GetProperty("url").GetString(), item.GetProperty("capturedAt").GetString()));
            Assert.Equal(item.GetProperty("url").GetString(), item.GetProperty("title").GetString());
        }
    }

    [Fact]
    public async Task The_links_of_a_merged_entity_are_those_of_its_target()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = await TopicWithAsync("merged", 2);
        var from = await k.UpsertEntityAsync(Me, "book", "old name", [], default);
        var into = await k.UpsertEntityAsync(Me, "book", "new name", [], default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "merged-000", from.Id, "model"), default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "merged-001", into.Id, "model"), default);
        await k.MergeEntityAsync(Me, from.Id, into.Id, default);

        var (_, part) = await Get($"/api/topics/{topic.Id}/entities/{from.Id}/items");

        Assert.Equal(["merged-001", "merged-000"], Ids(part.GetProperty("items")));
    }

    [Fact]
    public async Task The_links_of_an_entity_need_a_topic_and_an_entity_of_the_caller_and_a_valid_query()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var them = new KnowledgeOwner("github", "43");
        var topic = await TopicWithAsync("mine", 1);
        var book = await k.UpsertEntityAsync(Me, "book", "my book", [], default);
        var theirTopic = (await k.CreateTopicAsync(them, "Their links", "topic", "active", null, null, default))!;
        var theirBook = await k.UpsertEntityAsync(them, "book", "their book", [], default);
        var path = $"/api/topics/{topic.Id}/entities/{book.Id}/items";

        foreach (var missing in new[] { $"/api/topics/none/entities/{book.Id}/items", $"/api/topics/{topic.Id}/entities/none/items",
            $"/api/topics/{theirTopic.Id}/entities/{book.Id}/items", $"/api/topics/{topic.Id}/entities/{theirBook.Id}/items" })
        {
            var (status, error) = await Get(missing);
            Assert.Equal((missing, HttpStatusCode.NotFound, "not-found"), (missing, status, error.GetProperty("error").GetString()));
        }

        foreach (var (query, code) in new[] { ("?limit=0", "invalid-limit"), ("?continuationToken=zz", "invalid-continuation-token") })
        {
            var (status, error) = await Get(path + query);
            Assert.Equal((query, HttpStatusCode.BadRequest, code), (query, status, error.GetProperty("error").GetString()));
        }

        Assert.Equal(HttpStatusCode.OK, (await Get(path + "?limit=500")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(path, null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(path, "github:99")).Status);
    }

    [Fact]
    public async Task The_parts_routes_need_the_owner_of_the_topic()
    {
        var theirs = (await services.GetRequiredService<IKnowledgeStore>().CreateTopicAsync(new KnowledgeOwner("github", "43"), "Not mine", "topic", "active", null, null, default))!;

        foreach (var path in new[] { $"/api/topics/{theirs.Id}?limit=5", $"/api/topics/{theirs.Id}/entities?type=book" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Get(path)).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Get(path, null)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await Get(path, "github:99")).Status);
        }
    }

    [Fact]
    public async Task A_topic_without_items_gives_an_empty_part()
    {
        var topic = await TopicWithAsync("none", 0);

        var (_, part) = await Get($"/api/topics/{topic.Id}?limit=50");
        var (_, books) = await Get($"/api/topics/{topic.Id}/entities?type=book");

        Assert.Equal(0, part.GetProperty("itemCount").GetInt32());
        Assert.Empty(Ids(part.GetProperty("items")));
        Assert.Equal(JsonValueKind.Null, part.GetProperty("continuationToken").ValueKind);
        Assert.Empty(part.GetProperty("entityCounts").EnumerateObject());
        Assert.Equal(0, books.GetProperty("entityCount").GetInt32());
        Assert.Empty(Ids(books.GetProperty("entities")));
    }

    [Fact]
    public async Task A_part_holds_the_20_entities_with_the_most_items_and_the_entities_route_gives_all()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = await TopicWithAsync("ranked", 30);
        var books = new List<KnowledgeEntity>();
        for (var i = 0; i < 25; i++)
        {
            // Book 00 is named by 25 items, book 24 by one.
            var book = await k.UpsertEntityAsync(Me, "book", $"ranked book {i:00}", [], default);
            books.Add(book);
            for (var item = 0; item < 25 - i; item++)
            {
                await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", $"ranked-{item:000}", book.Id, "model"), default);
            }
        }

        var skill = await k.UpsertEntityAsync(Me, "skill", "ranked skill", [], default);
        await k.AddLinkAsync(Me, new KnowledgeLink("entity-topic", skill.Id, topic.Id, "model"), default);

        var (_, part) = await Get($"/api/topics/{topic.Id}?limit=10");

        var top = part.GetProperty("entities").GetProperty("book");
        Assert.Equal(books.Take(20).Select(b => b.Id), Ids(top));
        Assert.Equal(25, part.GetProperty("entityCounts").GetProperty("book").GetInt32());
        Assert.Equal(1, part.GetProperty("entityCounts").GetProperty("skill").GetInt32());
        Assert.Equal(25, top[0].GetProperty("itemCount").GetInt32());
        Assert.Equal(Enumerable.Range(5, 20).Reverse().Select(i => $"ranked-{i:000}"), top[0].GetProperty("itemIds").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(6, top[19].GetProperty("itemIds").GetArrayLength());
        Assert.Equal(0, part.GetProperty("entities").GetProperty("skill")[0].GetProperty("itemCount").GetInt32());

        var all = new List<string>();
        var token = "";
        do
        {
            var (status, page) = await Get($"/api/topics/{topic.Id}/entities?type=book&limit=10&continuationToken={Uri.EscapeDataString(token)}");
            Assert.Equal((HttpStatusCode.OK, 25), (status, page.GetProperty("entityCount").GetInt32()));
            all.AddRange(Ids(page.GetProperty("entities")));
            token = page.GetProperty("continuationToken").GetString() ?? "";
        }
        while (token.Length > 0);

        Assert.Equal(books.Select(b => b.Id), all);
    }

    [Fact]
    public async Task A_topic_that_fits_in_one_part_has_all_entities_and_ids_in_the_order_without_limit()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = await TopicWithAsync("fits", 25);
        for (var i = 0; i < 60; i++)
        {
            var book = await k.UpsertEntityAsync(Me, "book", $"fits book {i:00}", [], default);
            for (var item = 0; item < (i == 59 ? 25 : 1); item++)
            {
                await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", $"fits-{item:000}", book.Id, "model"), default);
            }
        }

        var (_, part) = await Get($"/api/topics/{topic.Id}?limit=25");
        var (_, whole) = await Get($"/api/topics/{topic.Id}");

        static string Entries(JsonElement body) => string.Join(";", body.GetProperty("entities").GetProperty("book").EnumerateArray()
            .Select(e => e.GetProperty("id").GetString() + ":" + e.GetProperty("itemIds").GetRawText()));
        Assert.Equal(JsonValueKind.Null, part.GetProperty("continuationToken").ValueKind);
        Assert.Equal(60, part.GetProperty("entities").GetProperty("book").GetArrayLength());
        Assert.Equal(Entries(whole), Entries(part));
    }

    [Fact]
    public async Task With_many_entities_in_one_answer_each_one_gets_fewer_ids()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = await TopicWithAsync("many", 20);
        foreach (var type in new[] { "book", "skill", "project", "concept" })
        {
            for (var i = 0; i < 20; i++)
            {
                var entity = await k.UpsertEntityAsync(Me, type, $"many {type} {i:00}", [], default);
                for (var item = 0; item < 20; item++)
                {
                    await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", $"many-{item:000}", entity.Id, "model"), default);
                }
            }
        }

        var (_, part) = await Get($"/api/topics/{topic.Id}?limit=10");

        Assert.All(part.GetProperty("entities").EnumerateObject().SelectMany(t => t.Value.EnumerateArray()),
            e => Assert.Equal((12, 20), (e.GetProperty("itemIds").GetArrayLength(), e.GetProperty("itemCount").GetInt32())));
    }

    [Fact]
    public async Task The_answer_keeps_its_order_and_content_with_merged_entities_and_links_from_the_topic_and_its_items()
    {
        var k = services.GetRequiredService<IKnowledgeStore>();
        var topic = (await k.CreateTopicAsync(Me, "Order", "topic", "active", null, null, default))!;
        foreach (var id in new[] { "6", "7" })
        {
            await ItemAsync(id);
        }

        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "7", topic.Id, "owner"), default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "6", topic.Id, "owner"), default);
        var named = await k.UpsertEntityAsync(Me, "concept", "Named", [], default);
        var old = await k.UpsertEntityAsync(Me, "concept", "Old", [], default);
        var seventh = await k.UpsertEntityAsync(Me, "concept", "Seventh", [], default);
        var sixth = await k.UpsertEntityAsync(Me, "concept", "Sixth", [], default);
        await k.AddLinkAsync(Me, new KnowledgeLink("entity-topic", named.Id, topic.Id, "model"), default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "7", seventh.Id, "model"), default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "6", sixth.Id, "model"), default);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "6", old.Id, "model"), default);
        await k.MergeEntityAsync(Me, old.Id, named.Id, default);

        var (_, body) = await Get("/api/topics/" + topic.Id);

        static string Entry(KnowledgeEntity e, string itemId) => $$"""{"id":"{{e.Id}}","name":"{{e.Name}}","url":null,"status":null,"itemIds":["{{itemId}}"]}""";
        static string Item(string id) => $$"""{"id":"{{id}}","title":"T{{id}}","url":"https://example.com/{{id}}","capturedAt":"2026-11-0{{id}}T00:00:00.000Z"}""";
        Assert.Equal(
            $$"""{"id":"{{topic.Id}}","name":"Order","kind":"topic","state":"active","description":null,"digest":null,"items":[{{Item("7")}},{{Item("6")}}],"entities":{"concept":[{{Entry(named, "6")}},{{Entry(seventh, "7")}},{{Entry(sixth, "6")}}]},"researchId":null,"stoppedResearchId":null}""",
            body.GetRawText());
    }
}
