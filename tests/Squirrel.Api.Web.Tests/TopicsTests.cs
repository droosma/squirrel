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
