using Squirrel.Core;

namespace Squirrel.Tests;

public class TagStatisticsTests
{
    [Theory]
    [InlineData("https://www.GitHub.com:443/x", "github.com")]
    [InlineData("https://github.com/x", "github.com")]
    [InlineData("http://example.com:8080/", "example.com")]
    [InlineData("https://www.www.example.com/", "www.example.com")]
    [InlineData("https://wwwexample.com/", "wwwexample.com")]
    [InlineData("https://sub.www.example.com/", "sub.www.example.com")]
    [InlineData("https://bücher.example/", "xn--bcher-kva.example")]
    [InlineData("https://www.Bücher.example/", "xn--bcher-kva.example")]
    [InlineData("https://127.0.0.1:5080/", "127.0.0.1")]
    [InlineData("not a url", "")]
    public void Host_is_ascii_lowercase_without_port_and_one_leading_www(string url, string expected)
    {
        Assert.Equal(expected, TagStatistics.Host(url));
    }

    [Fact]
    public void No_items_give_no_tags()
    {
        Assert.Empty(TagStatistics.Summarize([]));
        Assert.Empty(TagStatistics.Summarize([([], "https://a.example/", "2026-11-01T00:00:00.000Z")]));
    }

    [Fact]
    public void Counts_per_tag_and_per_host_with_the_latest_updated_at()
    {
        IReadOnlyList<string> Tags(params string[] tags) => tags;
        var summary = TagStatistics.Summarize(
        [
            (Tags("rust", "cli"), "https://github.com/a", "2026-11-01T00:00:00.000Z"),
            (Tags("rust"), "https://www.github.com/b", "2026-11-03T00:00:00.000Z"),
            (Tags("rust"), "https://youtube.com/c", "2026-11-02T00:00:00.000Z"),
            (Tags("cli"), "https://example.com/d", "2026-11-05T00:00:00.000Z"),
            (Tags("zig"), "https://example.com/e", "2026-11-04T00:00:00.000Z"),
        ]);

        Assert.Equal(
        [
            new TagSummary("rust", 3, "2026-11-03T00:00:00.000Z", [new HostCount("github.com", 2), new HostCount("youtube.com", 1)]),
            new TagSummary("cli", 2, "2026-11-05T00:00:00.000Z", [new HostCount("example.com", 1), new HostCount("github.com", 1)]),
            new TagSummary("zig", 1, "2026-11-04T00:00:00.000Z", [new HostCount("example.com", 1)]),
        ],
        summary,
        new SummaryComparer());
    }

    [Fact]
    public void Equal_counts_sort_by_tag_ordinal()
    {
        IReadOnlyList<string> Tags(params string[] tags) => tags;
        var summary = TagStatistics.Summarize([(Tags("b", "a", "B", "á"), "https://x.example/", "2026-11-01T00:00:00.000Z")]);

        Assert.Equal(["B", "a", "b", "á"], summary.Select(s => s.Tag));
    }

    private sealed class SummaryComparer : IEqualityComparer<TagSummary>
    {
        public bool Equals(TagSummary? x, TagSummary? y) =>
            x is not null && y is not null && x.Tag == y.Tag && x.Count == y.Count && x.LastUsedAt == y.LastUsedAt && x.Hosts.SequenceEqual(y.Hosts);

        public int GetHashCode(TagSummary obj) => obj.Tag.GetHashCode(StringComparison.Ordinal);
    }
}
