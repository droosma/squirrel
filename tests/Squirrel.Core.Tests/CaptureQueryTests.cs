using System.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureQueryTests
{
    /// <summary>Parses a query string such as "tag=a&amp;tag=b" the way a host passes it.</summary>
    private static CaptureQuery? Parse(string queryString, out ErrorResponse? error)
    {
        var values = HttpUtility.ParseQueryString(queryString);
        return CaptureQuery.Parse(name => values.GetValues(name) ?? [], out error);
    }

    private static CaptureQuery Parse(string queryString)
    {
        var query = Parse(queryString, out var error);
        Assert.Null(error);
        return query!;
    }

    private static (string, string, string?, int) Scalars(CaptureQuery query) => (string.Join(",", query.Statuses), string.Join(",", query.SourceTypes), query.ContinuationToken, query.PageSize);

    private static CaptureItem Item(string? note = null, string? title = null, string url = "https://example.com/a", string[]? tags = null, string? archivedAt = null) =>
        new("a", 2, url, title, "text is not searched", note, "web", "captured", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [],
            tags ?? [], archivedAt, "2026-11-01T00:00:00.000Z");

    [Fact]
    public void Defaults_to_page_size_50_and_no_filters()
    {
        var query = Parse("");
        Assert.Equal(("", "", null, 50), Scalars(query));
        Assert.Empty(query.Terms);
        Assert.Empty(query.Tags);
        Assert.False(query.Untagged);
        Assert.Equal(ArchivedFilter.NotArchived, query.Archived);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("status=", "")]
    [InlineData("status=failed", "failed")]
    [InlineData("status=failed&status=blocked-auth", "failed,blocked-auth")]
    public void Status_takes_every_non_empty_value(string queryString, string expected) =>
        Assert.Equal(expected, string.Join(",", Parse(queryString).Statuses));

    [Theory]
    [InlineData("status")]
    [InlineData("sourceType")]
    public void More_than_ten_values_are_an_invalid_filter_naming_the_parameter(string name)
    {
        Assert.Null(Parse(string.Join("&", Enumerable.Repeat($"{name}=x", 11)), out var error));
        Assert.Equal("invalid-filter", error!.Code);
        Assert.Contains(name, error.Message);
        Assert.NotNull(Parse(string.Join("&", Enumerable.Repeat($"{name}=x", 10)), out _));
    }

    [Fact]
    public void Empty_values_count_as_absent()
    {
        var query = Parse("status=&sourceType=&continuationToken=&pageSize=&q=&untagged=&archived=");
        Assert.Equal(("", "", null, 50), Scalars(query));
        Assert.Empty(query.Terms);
        Assert.False(query.Untagged);
        Assert.Equal(ArchivedFilter.NotArchived, query.Archived);
    }

    [Fact]
    public void Passes_filters_and_token()
    {
        Assert.Equal(("captured", "github", "tok", 7), Scalars(Parse("status=captured&sourceType=github&continuationToken=tok&pageSize=7")));
    }

    [Fact]
    public void A_repeated_single_value_parameter_uses_the_first_value()
    {
        Assert.Equal("captured", Parse("status=captured&status=failed").Status);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("100", 100)]
    [InlineData("101", 100)]
    [InlineData("5000", 100)]
    public void Page_size_is_capped_at_100(string pageSize, int expected)
    {
        Assert.Equal(expected, Parse("pageSize=" + pageSize).PageSize);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("%205")]
    [InlineData("99999999999")]
    public void Invalid_page_size_is_an_error(string pageSize)
    {
        Assert.Null(Parse("pageSize=" + pageSize, out var error));
        Assert.Equal("invalid-page-size", error!.Error);
        Assert.Contains("100", error.Message);
    }

    [Fact]
    public void Q_splits_on_whitespace_into_terms()
    {
        Assert.Equal(["rust", "50%", "a_b"], Parse("q=" + Uri.EscapeDataString("  rust \t 50%\na_b  ")).Terms);
        Assert.Empty(Parse("q=%20%20%20").Terms);
    }

    [Fact]
    public void Q_of_200_characters_is_valid_and_201_is_invalid_filter()
    {
        Assert.Single(Parse("q=" + new string('a', 200)).Terms);

        Assert.Null(Parse("q=" + new string('a', 201), out var error));
        Assert.Equal("invalid-filter", error!.Error);
        Assert.Contains("q", error.Message);
    }

    [Fact]
    public void Tags_are_normalized_and_kept_in_order()
    {
        Assert.Equal(["machine-learning", "rust"], Parse("tag=%23Machine%20Learning&tag=RUST").Tags);
    }

    [Fact]
    public void Ten_tags_are_valid_and_eleven_are_invalid_filter()
    {
        Assert.Equal(10, Parse(string.Join("&", Enumerable.Range(0, 10).Select(i => $"tag=t{i}"))).Tags.Count);

        Assert.Null(Parse(string.Join("&", Enumerable.Range(0, 11).Select(i => $"tag=t{i}")), out var error));
        Assert.Equal("invalid-filter", error!.Error);
        Assert.Contains("tag", error.Message);
    }

    [Theory]
    [InlineData("tag=")]
    [InlineData("tag=%23%23%23")]
    [InlineData("tag=a&tag=%F0%9F%94%A5")]
    public void A_tag_that_normalizes_to_empty_is_invalid_filter(string queryString)
    {
        Assert.Null(Parse(queryString, out var error));
        Assert.Equal("invalid-filter", error!.Error);
        Assert.Contains("tag", error.Message);
    }

    [Theory]
    [InlineData("untagged=true", true)]
    [InlineData("untagged=false", false)]
    public void Untagged_is_true_or_false(string queryString, bool expected)
    {
        Assert.Equal(expected, Parse(queryString).Untagged);
    }

    [Theory]
    [InlineData("untagged=yes", "untagged")]
    [InlineData("untagged=True", "untagged")]
    [InlineData("untagged=1", "untagged")]
    [InlineData("archived=yes", "archived")]
    [InlineData("archived=ALL", "archived")]
    [InlineData("untagged=true&tag=a", "untagged")]
    public void Other_filter_values_are_invalid_filter_and_name_the_parameter(string queryString, string parameter)
    {
        Assert.Null(Parse(queryString, out var error));
        Assert.Equal("invalid-filter", error!.Error);
        Assert.Contains(parameter, error.Message);
    }

    [Theory]
    [InlineData("archived=false", ArchivedFilter.NotArchived)]
    [InlineData("archived=true", ArchivedFilter.Archived)]
    [InlineData("archived=all", ArchivedFilter.All)]
    public void Archived_is_false_true_or_all(string queryString, ArchivedFilter expected)
    {
        Assert.Equal(expected, Parse(queryString).Archived);
    }

    [Theory]
    [InlineData("q=RUST", true)] // note, case-insensitive
    [InlineData("q=ownership", true)] // title
    [InlineData("q=example.com", true)] // url
    [InlineData("q=rust ownership", true)] // terms in different fields
    [InlineData("q=rust python", false)] // every term must match
    [InlineData("q=searched", false)] // text is not searched
    [InlineData("q=%25", false)] // % is literal
    [InlineData("q=_", false)] // _ is literal
    public void Matches_q_on_note_title_and_url(string queryString, bool expected)
    {
        Assert.Equal(expected, Parse(queryString).Matches(Item(note: "Rust notes", title: "Ownership")));
    }

    [Fact]
    public void Matches_q_literally_and_without_ignoring_accents()
    {
        var item = Item(note: "50% off a_b *x* café");

        Assert.True(Parse("q=50%25").Matches(item));
        Assert.True(Parse("q=a_b").Matches(item));
        Assert.True(Parse("q=*x*").Matches(item));
        Assert.True(Parse("q=CAF%C3%89").Matches(item));
        Assert.False(Parse("q=cafe").Matches(item));
        Assert.False(Parse("q=a%25b").Matches(item));
    }

    [Fact]
    public void Matches_a_missing_note_and_title_as_no_match()
    {
        Assert.False(Parse("q=zz").Matches(Item(url: "https://example.com/zz") with { Url = "https://example.com/" }));
        Assert.True(Parse("q=zz").Matches(Item(url: "https://example.com/zz")));
    }

    [Fact]
    public void Matches_tags_with_and_untagged_and_archived()
    {
        var tagged = Item(tags: ["a", "b"]);
        var untagged = Item();
        var archived = Item(tags: ["a"], archivedAt: "2026-11-02T00:00:00.000Z");

        Assert.True(Parse("tag=a&tag=b").Matches(tagged));
        Assert.False(Parse("tag=a&tag=c").Matches(tagged));
        Assert.True(Parse("untagged=true").Matches(untagged));
        Assert.False(Parse("untagged=true").Matches(tagged));
        Assert.False(Parse("tag=a").Matches(archived));
        Assert.True(Parse("tag=a&archived=true").Matches(archived));
        Assert.False(Parse("archived=true").Matches(tagged));
        Assert.True(Parse("archived=all").Matches(archived));
        Assert.True(Parse("archived=all").Matches(tagged));
    }

    [Fact]
    public void Matches_status_and_source_type()
    {
        Assert.True(Parse("status=captured&sourceType=web").Matches(Item()));
        Assert.False(Parse("status=failed").Matches(Item()));
        Assert.False(Parse("sourceType=github").Matches(Item()));
    }
}
