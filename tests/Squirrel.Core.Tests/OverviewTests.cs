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
    [InlineData("film", "web", "article")]
    public void The_kind_of_a_find(string? thingKind, string sourceType, string kind) =>
        Assert.Equal(kind, MadeKind.Of(thingKind, new OverviewNode("a", CaptureClients.Found, "https://example.com/a", sourceType, null, false)));
}
