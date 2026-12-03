using Squirrel.Core;

namespace Squirrel.Tests;

public class UrlResolverTests
{
    [Fact]
    public void Uses_url_when_it_is_an_absolute_http_url()
    {
        Assert.Equal("https://example.com/a", UrlResolver.Resolve("https://example.com/a", "see https://other.com", "https://title.com"));
    }

    [Fact]
    public void Trims_whitespace_around_url()
    {
        Assert.Equal("http://example.com/a", UrlResolver.Resolve("  http://example.com/a \n", null, null));
    }

    [Fact]
    public void Android_share_with_empty_url_reads_the_url_from_text_with_surrounding_words()
    {
        var text = "Check out this repo https://github.com/owner/repo it is great";
        Assert.Equal("https://github.com/owner/repo", UrlResolver.Resolve("", text, "Some title"));
    }

    [Fact]
    public void Android_share_with_null_url_reads_the_url_from_text()
    {
        Assert.Equal("https://youtu.be/abc?si=xyz", UrlResolver.Resolve(null, "Watch\nhttps://youtu.be/abc?si=xyz", null));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://example.com/file")]
    [InlineData("/relative/path")]
    [InlineData("mailto:a@example.com")]
    [InlineData("https://")]
    [InlineData("http:///path")]
    [InlineData("https://:443/x")]
    public void Falls_back_to_text_when_url_is_not_an_absolute_http_url(string url)
    {
        Assert.Equal("https://example.com/t", UrlResolver.Resolve(url, "x https://example.com/t", null));
    }

    [Fact]
    public void Falls_back_to_title_when_text_has_no_url()
    {
        Assert.Equal("https://example.com/title", UrlResolver.Resolve(null, "no link here", "Title https://example.com/title"));
    }

    [Fact]
    public void Text_wins_over_title()
    {
        Assert.Equal("https://text.example/", UrlResolver.Resolve(null, "https://text.example", "https://title.example"));
    }

    [Fact]
    public void Returns_null_when_no_field_has_a_url()
    {
        Assert.Null(UrlResolver.Resolve(null, "just words", "no link"));
        Assert.Null(UrlResolver.Resolve(null, null, null));
        Assert.Null(UrlResolver.Resolve("", "", ""));
    }

    [Fact]
    public void Takes_the_first_of_several_urls()
    {
        Assert.Equal("https://first.example/1", UrlResolver.FindFirst("a https://first.example/1 b https://second.example/2"));
    }

    [Theory]
    [InlineData("go HTTPS://Example.com/A now")]
    [InlineData("go Https://example.com/A now")]
    [InlineData("go hTtPs://EXAMPLE.COM/A now")]
    public void Matches_the_scheme_case_insensitively(string text)
    {
        Assert.Equal("https://example.com/A", UrlResolver.FindFirst(text));
    }

    [Theory]
    [InlineData("https://... then https://ok.example/")]
    [InlineData("http://[bad then https://ok.example/")]
    [InlineData("https://:80/x https://ok.example/")]
    public void Skips_a_candidate_that_does_not_parse_and_uses_the_next(string text)
    {
        Assert.Equal("https://ok.example/", UrlResolver.FindFirst(text));
    }

    [Theory]
    [InlineData("https://Example.COM", "https://example.com/")]
    [InlineData("HTTP://example.com:80/a", "http://example.com/a")]
    [InlineData("https://example.com:443/a?q=1#frag", "https://example.com/a?q=1#frag")]
    [InlineData("https://example.com/a b", "https://example.com/a%20b")]
    [InlineData("https://example.com/caf\u00e9", "https://example.com/caf%C3%A9")]
    [InlineData("https://example.com/x/../y", "https://example.com/y")]
    [InlineData("https://B\u00fccher.example/", "https://b\u00fccher.example/")]
    public void Url_field_is_stored_in_normalized_form(string url, string expected)
    {
        Assert.Equal(expected, UrlResolver.Resolve(url, null, null));
    }

    [Fact]
    public void Url_from_text_is_stored_in_normalized_form()
    {
        Assert.Equal("https://example.com/caf%C3%A9", UrlResolver.Resolve(null, "see HTTPS://EXAMPLE.com:443/caf\u00e9.", null));
    }

    [Theory]
    [InlineData("Read this: https://example.com/page.", "https://example.com/page")]
    [InlineData("(see https://example.com/page)", "https://example.com/page")]
    [InlineData("https://example.com/page?!", "https://example.com/page")]
    [InlineData("[https://example.com/x]", "https://example.com/x")]
    [InlineData("'https://example.com/q';", "https://example.com/q")]
    [InlineData("https://example.com/a,b", "https://example.com/a,b")]
    [InlineData("https://en.wikipedia.org/wiki/Foo_(bar)", "https://en.wikipedia.org/wiki/Foo_(bar)")]
    [InlineData("\"https://example.com/quoted\"", "https://example.com/quoted")]
    [InlineData("see https://a.com/x). end", "https://a.com/x")]
    [InlineData("see https://a.com/x.) end", "https://a.com/x")]
    [InlineData("(https://a.com/x]).\"", "https://a.com/x")]
    [InlineData("https://a.com/(x)].", "https://a.com/(x)")]
    [InlineData("https://a.com/x[1]", "https://a.com/x[1]")]
    [InlineData("https://a.com/x[1]].", "https://a.com/x[1]")]
    [InlineData("https://a.com/x\tnext", "https://a.com/x")]
    [InlineData("https://a.com/x\u00A0next", "https://a.com/x")]
    [InlineData("<https://example.com/angle>", "https://example.com/angle%3E")]
    public void Strips_trailing_punctuation_until_stable_but_keeps_balanced_brackets(string text, string expected)
    {
        Assert.Equal(expected, UrlResolver.FindFirst(text));
    }

    [Theory]
    [InlineData("https://example.com", "https://example.com/")]
    [InlineData("http://example.com/x", "http://example.com/x")]
    [InlineData("ftp://example.com", null)]
    [InlineData("file:///c:/x", null)]
    [InlineData("example.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normalize(string? value, string? expected)
    {
        Assert.Equal(expected, UrlResolver.Normalize(value));
    }
}
