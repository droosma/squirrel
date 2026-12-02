using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class ReadabilityExtractTests
{
    public static readonly string ArticleText = string.Join(" ", Enumerable.Repeat(
        "Rust gives memory safety without a garbage collector through ownership and borrowing, and the compiler checks every reference.", 8));

    public static string Article(string text) => $$"""
        <html><head>
          <title>Plain title</title>
          <meta property="og:title" content="Rust ownership explained">
          <meta property="og:description" content="A short tour of ownership.">
          <meta property="og:image" content="/img/cover.png">
          <meta property="og:site_name" content="Example Blog">
          <link rel="canonical" href="https://example.com/rust-ownership">
        </head><body>
          <nav><a href="/">Home</a> <a href="/about">About</a></nav>
          <article><h1>Rust ownership explained</h1><p>{{text}}</p><p>{{text}}</p></article>
          <footer>Copyright</footer>
        </body></html>
        """;

    private static PipelineContext Context(string html, string url = "https://example.com/post?x=1") =>
        new(Items.New("a", url: url)) { Page = new FetchedPage(new Uri(url), "text/html", html) };

    private static JsonElement Result(StepOutcome outcome) => JsonSerializer.SerializeToElement(outcome.Result);

    [Fact]
    public async Task An_article_gives_the_main_text_as_content_and_the_page_metadata()
    {
        var context = Context(Article(ArticleText));

        var outcome = await new ReadabilityExtract(new ExtractOptions()).RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Contains("memory safety without a garbage collector", context.Text);
        Assert.DoesNotContain("Copyright", context.Text);
        Assert.Equal("Rust ownership explained", context.Title);
        var result = Result(outcome);
        Assert.Equal("Rust ownership explained", result.GetProperty("title").GetString());
        Assert.Equal("A short tour of ownership.", result.GetProperty("description").GetString());
        Assert.Equal("https://example.com/img/cover.png", result.GetProperty("image").GetString());
        Assert.Equal("https://example.com/rust-ownership", result.GetProperty("canonicalUrl").GetString());
        Assert.Equal("Example Blog", result.GetProperty("siteName").GetString());
        Assert.Equal(context.Text!.Length, result.GetProperty("textLength").GetInt32());
        Assert.Equal(("text", context.Text.Length), (result.GetProperty("contentRef").GetString(), result.GetProperty("contentLength").GetInt32()));
    }

    [Fact]
    public async Task Structured_metadata_comes_from_meta_tags_and_JSON_LD()
    {
        var html = """
            <html lang="en"><head>
              <meta property="og:type" content="video.other">
              <meta property="og:video" content="/v/1.mp4">
              <meta property="article:tag" content="rust">
              <meta name="keywords" content="Rust, memory">
              <script type="application/ld+json">not json</script>
              <script type="application/ld+json">{"@graph":[{"@type":"Article","author":[{"@type":"Person","name":"Ann"}],"datePublished":"2026-01-02","keywords":["safety","rust"]}]}</script>
            </head><body></body></html>
            """;

        var outcome = await new ReadabilityExtract(new ExtractOptions()).RunAsync(Context(html), CancellationToken.None);

        var result = Result(outcome);
        Assert.Equal("video.other", result.GetProperty("type").GetString());
        Assert.Equal("Ann", result.GetProperty("author").GetString());
        Assert.Equal("2026-01-02", result.GetProperty("publishedTime").GetString());
        Assert.Equal("https://example.com/v/1.mp4", result.GetProperty("video").GetString());
        Assert.Equal("en", result.GetProperty("language").GetString());
        Assert.Equal(new[] { "rust", "memory", "safety" },
            result.GetProperty("keywords").EnumerateArray().Select(k => k.GetString()));
    }

    [Fact]
    public async Task Thin_content_is_needs_extractor_with_no_text_and_keeps_the_metadata()
    {
        // Like an Instagram reel page for a client without a session: OpenGraph tags, almost no text.
        var html = """
            <html><head><title>Instagram</title>
            <meta property="og:title" content="Someone on Instagram: &quot;a reel&quot;">
            <meta property="og:description" content="1,234 likes - a reel caption">
            </head><body><div id="root"></div><p>Log in to see more.</p></body></html>
            """;
        var context = Context(html, "https://www.instagram.com/reel/abc/");

        var outcome = await new ReadabilityExtract(new ExtractOptions { MinTextLength = 500 }).RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("Thin content:", outcome.Error);
        Assert.Null(context.Text);
        Assert.Equal("1,234 likes - a reel caption", Result(outcome).GetProperty("description").GetString());
        Assert.True(Result(outcome).GetProperty("textLength").GetInt32() < 500);
    }

    [Fact]
    public async Task The_minimum_length_is_a_setting()
    {
        var outcome = await new ReadabilityExtract(new ExtractOptions { MinTextLength = 10_000 }).RunAsync(Context(Article(ArticleText)), CancellationToken.None);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
    }

    [Fact]
    public async Task Without_metadata_the_title_falls_back_to_the_title_tag_and_the_rest_is_null()
    {
        var html = $"<html><head><title> Only a title </title></head><body><article><p>{ArticleText}</p></article></body></html>";

        var outcome = await new ReadabilityExtract(new ExtractOptions()).RunAsync(Context(html), CancellationToken.None);

        var result = Result(outcome);
        Assert.Equal("Only a title", result.GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("description").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("canonicalUrl").ValueKind);
    }

    [Fact]
    public async Task Without_a_fetched_page_it_throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ReadabilityExtract(new ExtractOptions()).RunAsync(new PipelineContext(Items.New("a")), CancellationToken.None));
    }

    [Fact]
    public void Clean_text_removes_control_characters_trims_lines_and_keeps_one_empty_line()
    {
        Assert.Equal("a b\tc\n\nnext\nline", ReadabilityExtract.CleanText("  a\0 b\tc  \n\n\n\r\n  next \nline\u0007\n\n"));
        Assert.Equal("", ReadabilityExtract.CleanText(null));
    }
}
