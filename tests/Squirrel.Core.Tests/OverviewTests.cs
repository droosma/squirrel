using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

public class OverviewTests
{
    [Theory]
    [InlineData("captured", "working")]
    [InlineData("processing", "working")]
    [InlineData("blocked-auth", "blocked")]
    [InlineData("blocked-quota", "blocked")]
    [InlineData("failed", "failed")]
    [InlineData("needs-extractor", "failed")]
    [InlineData("summarised", null)]
    [InlineData("processed", null)]
    public void The_state_of_a_status(string status, string? state) => Assert.Equal(state, OverviewState.Of(status));

    [Theory]
    [InlineData("book", "web", "book")]
    [InlineData("tool", "web", "tool")]
    [InlineData("article", "youtube", "article")]
    [InlineData(null, "github", "tool")]
    [InlineData(null, "web", "article")]
    [InlineData(null, "youtube", "mixed")]
    [InlineData("film", "web", "mixed")]
    public void The_kind_of_a_find(string? thingKind, string sourceType, string kind) =>
        Assert.Equal(kind, MadeKind.Of(thingKind, new OverviewNode("a", CaptureClients.Found, "https://example.com/a", sourceType, null, false, "")));

    [Fact]
    public async Task A_post_with_finds_of_two_kinds_is_mixed_and_names_each_find_by_thing_title_or_url()
    {
        var store = new InMemoryCaptureStore();
        var post = new CaptureListItem("post", 2, "https://example.com/post", "Post", null, "instagram", "summarised",
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", null, [], null, "2026-12-01T00:00:00.000Z");
        OverviewNode Find(string id, string sourceType, string? title) =>
            new(id, CaptureClients.Found, "https://example.com/" + id, sourceType, title, false, "2026-12-01T00:00:00.000Z");
        var row = new OverviewRow(post with { Summary = "Three finds. More text." }, null, [Find("book", "web", "Page of the book"), Find("repo", "github", "octo/tool"), Find("bare", "github", null)]);
        var result = JsonSerializer.SerializeToElement(new { found = new[] { new { itemId = "book", kind = "book", name = "The Book" } } });
        store.History.Add(("post", new CaptureStep(PipelineSteps.Found, "FoundItems", "1", StepStatus.Done, null, null, result, null)));
        var service = new CaptureService(store, new FakeProcessingQueue(), TimeProvider.System, new ListLogger<CaptureService>(), store,
            overview: new OneRow(row));

        var answer = await service.OverviewAsync(new OwnerScope(new ItemOwner("test", "a"), IncludeUnowned: false), new CaptureQuery([], [], null, 50), null, CancellationToken.None);

        Assert.Equal("Three finds. More text.", Assert.Single(answer.Items).Summary);
        var made = Assert.Single(answer.Items).Made!;
        Assert.Equal((3, MadeKind.Mixed), (made.Count, made.Kind));
        Assert.Equal(["The Book", "octo/tool", "https://example.com/bare"], made.Names);
    }

    private sealed class OneRow(OverviewRow row) : IOverviewStore
    {
        public Task<OverviewPage> ListAsync(OwnerScope scope, CaptureQuery query, string? via, CancellationToken cancellationToken) =>
            Task.FromResult(new OverviewPage([row], null));
    }
}
