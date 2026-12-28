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

    private static string Nested(int depth) => "<html><body>" + string.Concat(Enumerable.Repeat("<div>", depth)) + "x" + string.Concat(Enumerable.Repeat("</div>", depth)) + "</body></html>";

    [Fact]
    public async Task A_deeply_nested_page_ends_needs_extractor_before_parsing()
    {
        var extract = new ReadabilityExtract(new ExtractOptions());
        var context = Context(Nested(2000));
        var outcome = await extract.RunAsync(context, CancellationToken.None);

        // The fastest of 5 runs after one that does not count: a busy computer makes some runs slow, not all of them.
        var fastest = TimeSpan.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            outcome = await extract.RunAsync(context, CancellationToken.None);
            fastest = watch.Elapsed < fastest ? watch.Elapsed : fastest;
        }

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("extract-too-deep", outcome.Error);
        Assert.True(fastest < TimeSpan.FromSeconds(2), $"took {fastest}");
    }

    [Fact]
    public async Task A_parse_over_the_time_limit_ends_needs_extractor_extract_timeout()
    {
        // Depth 300 passes the cap; the 1 ms limit is far below the parse time. The abandoned thread ends on its own.
        var options = new ExtractOptions { Timeout = TimeSpan.FromMilliseconds(1), MaxDepth = 10_000 };
        var outcome = await new ReadabilityExtract(options).RunAsync(Context(Nested(300)), CancellationToken.None);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("extract-timeout", outcome.Error);
    }

    [Fact]
    public async Task A_metadata_cut_does_not_split_a_surrogate_pair()
    {
        var html = Article(ArticleText).Replace("Rust ownership explained\">", new string('t', 999) + "😀tail\">", StringComparison.Ordinal);
        var context = Context(html);

        await new ReadabilityExtract(new ExtractOptions()).RunAsync(context, CancellationToken.None);

        Assert.Equal(new string('t', 999), context.Title);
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
    public async Task Meta_tags_win_over_JSON_LD_and_the_social_tags_win_over_the_plain_ones()
    {
        var html = """
            <html><head><title>Plain</title>
              <meta property="og:title" content="OG title"><meta name="twitter:title" content="TW title">
              <meta property="og:description" content="OG desc"><meta name="description" content="Plain desc">
              <meta property="og:image" content="/og.png"><meta name="twitter:image" content="/tw.png">
              <link rel="canonical" href="/canon"><meta property="og:url" content="/ogurl">
              <meta property="og:type" content="article"><meta property="article:author" content="Meta Ann">
              <meta property="article:published_time" content="2026-03-04">
              <meta property="og:video" content="/a.mp4"><meta property="og:video:url" content="/b.mp4">
              <script type="application/ld+json">{"@type":"BlogPosting","author":"Ld Bob","datePublished":"2020-01-01"}</script>
            </head><body></body></html>
            """;

        var result = Result(await new ReadabilityExtract(new ExtractOptions()).RunAsync(Context(html), CancellationToken.None));

        string Get(string name) => result.GetProperty(name).GetString()!;
        Assert.Equal(["OG title", "OG desc", "https://example.com/og.png", "https://example.com/canon"],
            [Get("title"), Get("description"), Get("image"), Get("canonicalUrl")]);
        Assert.Equal(["article", "Meta Ann", "2026-03-04", "https://example.com/a.mp4"],
            [Get("type"), Get("author"), Get("publishedTime"), Get("video")]);
    }

    [Fact]
    public async Task Fallback_tags_fill_in_when_the_primary_ones_are_missing()
    {
        var html = """
            <html><head><title>Plain</title>
              <meta name="twitter:title" content="TW title"><meta name="twitter:description" content="TW desc">
              <meta name="twitter:image" content="/tw.png"><meta property="og:url" content="/ogurl">
              <meta property="og:video:url" content="/b.mp4">
              <script type="application/ld+json">[{"name":"no type"},{"@type":["Product","Thing"],"author":{"name":"Ld Bob"},"datePublished":"2020-01-01","keywords":"a, b"}]</script>
            </head><body></body></html>
            """;

        var result = Result(await new ReadabilityExtract(new ExtractOptions()).RunAsync(Context(html), CancellationToken.None));

        string Get(string name) => result.GetProperty(name).GetString()!;
        Assert.Equal(["TW title", "TW desc", "https://example.com/tw.png", "https://example.com/ogurl"],
            [Get("title"), Get("description"), Get("image"), Get("canonicalUrl")]);
        Assert.Equal(["Product", "Ld Bob", "2020-01-01", "https://example.com/b.mp4"],
            [Get("type"), Get("author"), Get("publishedTime"), Get("video")]);
        Assert.Equal(["a", "b"], result.GetProperty("keywords").EnumerateArray().Select(k => k.GetString()));
    }

    [Fact]
    public async Task Json_ld_with_duplicate_keys_is_skipped_not_a_crash()
    {
        var html = """
            <html><head><title>Dup</title>
              <script type="application/ld+json">{"@type":"A","@type":"B"}</script>
              <script type="application/ld+json">{"@type":"Article","author":{"name":"X","name":"Y"}}</script>
              <script type="application/ld+json">{"@type":"BlogPosting","author":"Good"}</script>
            </head><body></body></html>
            """;

        var result = Result(await new ReadabilityExtract(new ExtractOptions()).RunAsync(Context(html), CancellationToken.None));

        Assert.Equal(["BlogPosting", "Good"], [result.GetProperty("type").GetString()!, result.GetProperty("author").GetString()!]);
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
