using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The field topics of GET /api/captures/{id} through the web host (capture contract v43).</summary>
public sealed class ItemTopicsTests : IDisposable
{
    private const string Me = "github:42";
    private static readonly KnowledgeOwner Mine = new("github", "42");
    private static readonly KnowledgeOwner Theirs = new("github", "43");
    private readonly WebHostFactory factory = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43"));
    private HttpClient? http;

    public void Dispose() => factory.Dispose();

    private IKnowledgeStore Knowledge => factory.Services.GetRequiredService<IKnowledgeStore>();

    private async Task<JsonElement> Send(HttpMethod method, string path, string? json = null)
    {
        http ??= factory.Client();
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebHostFactory.TestUserHeader, Me);
        var response = await http.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {response.StatusCode}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<string> Capture()
    {
        var id = Guid.NewGuid().ToString();
        await Send(HttpMethod.Post, "/api/captures",
            JsonSerializer.Serialize(new { schemaVersion = 2, id, url = $"https://example.com/{id}", capturedAt = "2026-12-20T10:00:00Z", client = "pwa/1" }));
        return id;
    }

    private async Task<string> Topic(string name, KnowledgeOwner owner, params string[] items)
    {
        var topic = (await Knowledge.CreateTopicAsync(owner, name, "topic", "active", null, null, default))!;
        foreach (var item in items)
        {
            Assert.True(await Knowledge.AddLinkAsync(owner, new KnowledgeLink("item-topic", item, topic.Id, "model", item), default));
        }

        return topic.Id;
    }

    private async Task<string> Topics(string id) => (await Send(HttpMethod.Get, $"/api/captures/{id}")).GetProperty("topics").GetRawText();

    private static string Json(params (string Id, string Name)[] topics) =>
        JsonSerializer.Serialize(topics.Select(t => new { id = t.Id, name = t.Name }));

    [Fact]
    public async Task The_item_has_the_topics_of_the_caller_that_hold_it_in_the_order_of_the_topic_list()
    {
        var none = await Capture();
        var one = await Capture();
        var three = await Capture();
        var zoo = await Topic("Zoo", Mine, three);
        var bees = await Topic("bees", Mine, one, three);
        var ants = await Topic("Ants", Mine, three);
        await Topic("Theirs", Theirs, one, three);

        Assert.Equal("[]", await Topics(none));
        Assert.Equal(Json((bees, "bees")), await Topics(one));
        Assert.Equal(Json((ants, "Ants"), (bees, "bees"), (zoo, "Zoo")), await Topics(three));
        var listed = (await Send(HttpMethod.Get, "/api/topics")).GetProperty("topics").EnumerateArray().Select(t => t.GetProperty("id").GetString());
        Assert.Equal([ants, bees, zoo], listed);
    }

    [Fact]
    public async Task An_archived_item_keeps_its_topics_and_the_lists_have_no_topics()
    {
        var id = await Capture();
        var bees = await Topic("bees", Mine, id);

        var patched = await Send(HttpMethod.Patch, $"/api/captures/{id}", """{"archived":true}""");

        Assert.Equal(Json((bees, "bees")), await Topics(id));
        Assert.False(patched.TryGetProperty("topics", out _));
        var listed = (await Send(HttpMethod.Get, "/api/captures?archived=true")).GetProperty("items")[0];
        Assert.False(listed.TryGetProperty("topics", out _));
    }
}
