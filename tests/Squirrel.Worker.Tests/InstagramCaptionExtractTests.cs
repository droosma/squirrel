using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class InstagramCaptionExtractTests
{
    private const string ReelUrl = "https://www.instagram.com/reel/Df75QIqDYcg/";

    private const string Caption = "Stop prompting, start improving. shadcn shipped an 'Improve' agent skill that rewrites your components. #shadcn #agents";

    private const string ReelPage = $$"""
        <html lang="en"><head>
          <meta property="og:title" content="shadcn on Instagram: &quot;{{Caption}}&quot;">
          <meta property="og:description" content="1,204 likes, 31 comments - shadcn on December 1, 2026: &quot;{{Caption}}&quot;.">
        </head><body></body></html>
        """;

    private static PipelineContext Context(string html, string url = ReelUrl) =>
        new(Items.New("a", url: url)) { Page = new FetchedPage(new Uri(url), "text/html", html) };

    private static Task<StepOutcome> Run(PipelineContext context, int? min = null) =>
        new InstagramCaptionExtract(min is null ? new ExtractOptions() : new ExtractOptions { InstagramMinCaptionLength = min.Value }).RunAsync(context, CancellationToken.None);

    [Fact]
    public async Task A_reel_page_gives_the_caption_with_account_and_kind()
    {
        var context = Context(ReelPage);

        var outcome = await Run(context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal($"Instagram reel by shadcn\n\n{Caption}", context.Text);
        Assert.Equal("shadcn: Stop prompting, start improving.", context.Title);
        var result = JsonSerializer.SerializeToElement(outcome.Result);
        Assert.Equal(["shadcn", "reel", "text"], [result.GetProperty("author").GetString()!, result.GetProperty("type").GetString()!, result.GetProperty("contentRef").GetString()!]);
        Assert.Equal(context.Text!.Length, result.GetProperty("contentLength").GetInt32());
    }

    [Fact]
    public async Task A_title_cut_does_not_split_a_surrogate_pair()
    {
        var sentence = new string('a', 79) + "😀 tail.";
        var html = $$"""<html><head><meta property="og:title" content="ann on Instagram: &quot;{{sentence}}&quot;"></head></html>""";
        var context = Context(html, "https://www.instagram.com/p/AbC/");

        await Run(context, min: 1);

        Assert.Equal("ann: " + new string('a', 79), context.Title);
    }

    [Fact]
    public async Task The_description_prefix_is_stripped_when_there_is_no_og_title()
    {
        var html = $$"""<html><head><meta property="og:description" content="5 likes, 0 comments - ann on May 2, 2026: &quot;{{Caption}}&quot;."></head></html>""";
        var context = Context(html, "https://www.instagram.com/p/AbC/");

        await Run(context);

        Assert.Equal($"Instagram post by ann\n\n{Caption}", context.Text);
    }

    [Fact]
    public async Task A_post_with_only_JSON_LD_gives_the_caption_and_the_author()
    {
        var html = $$"""
            <html><head><script type="application/ld+json">{"@type":"SocialMediaPosting","author":{"@type":"Person","name":"bob"},"caption":"{{Caption}}"}</script></head></html>
            """;
        var context = Context(html, "https://www.instagram.com/p/AbC/");

        var outcome = await Run(context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal($"Instagram post by bob\n\n{Caption}", context.Text);
    }

    [Theory]
    [InlineData("""<html><head><meta property="og:title" content="Instagram"><meta property="og:description" content="Create an account or log in to Instagram - Share what you're into with the people who get you."></head></html>""")]
    [InlineData("""<html><head><meta property="og:title" content="shadcn on Instagram: &quot;&quot;"></head></html>""")]
    [InlineData("""<html><head><meta property="og:title" content="shadcn on Instagram: &quot;Nice one&quot;"></head></html>""")]
    [InlineData("<html></html>")]
    public async Task A_login_page_an_empty_caption_or_a_thin_caption_needs_an_extractor(string html)
    {
        var context = Context(html);

        var outcome = await Run(context);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Null(context.Text);
    }

    [Fact]
    public async Task The_minimum_length_is_a_setting()
    {
        Assert.Equal(StepStatus.Done, (await Run(Context(ReelPage), min: Caption.Length)).Status);
        Assert.Equal(StepStatus.NeedsExtractor, (await Run(Context(ReelPage), min: Caption.Length + 1)).Status);
    }

    [Fact]
    public async Task The_handler_needs_a_fetched_page()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new PipelineContext(Items.New("a"))));
    }

    [Fact]
    public void The_registry_gives_instagram_items_this_handler_and_web_items_Readability()
    {
        var options = new ExtractOptions();
        var registry = new HandlerRegistry([new InstagramCaptionExtract(options), new ReadabilityExtract(options)], [PipelineSteps.Extract]);

        Assert.IsType<InstagramCaptionExtract>(registry.Plan(Items.New("a", url: ReelUrl))[0].Handler);
        Assert.IsType<ReadabilityExtract>(registry.Plan(Items.New("b", url: "https://example.com/x"))[0].Handler);
        Assert.Equal(500, options.MinTextLength);
    }
}
