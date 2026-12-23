using System.Net;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>Fixture: <c>fixtures/instagram-reel-comments.json</c> (yt-dlp output of a reel, no network).</summary>
public sealed class InstagramCommentsTests : IDisposable
{
    private const string ReelUrl = "https://www.instagram.com/reel/Dgkmm3yIXNy/";
    private const string Caption = "Stop prompting, start improving. This agent skill rewrites your components.";
    private const string Page = $$"""<html><head><meta property="og:title" content="ann on Instagram: &quot;{{Caption}}&quot;"></head></html>""";

    private readonly PublicAddressProxy proxy = new(new SafeConnect((_, _) => Task.FromResult<IPAddress[]>([]), PublicAddress.IsPublic));

    public void Dispose() => proxy.Dispose();

    private static string Fixture(string name = "instagram-reel-comments.json") => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name));

    private async Task<(StepOutcome Outcome, PipelineContext Context)> Run(YtDlpResult result)
    {
        var context = new PipelineContext(Items.New("a", url: ReelUrl)) { Page = new FetchedPage(new Uri(ReelUrl), "text/html", Page) };
        var handler = new InstagramComments(new InstagramCaptionExtract(new ExtractOptions()), new FakeYtDlp(_ => result), proxy);
        return (await handler.RunAsync(context, CancellationToken.None), context);
    }

    [Fact]
    public void Only_author_replies_and_the_pinned_comment_are_kept()
    {
        var kept = InstagramComments.KeepAuthorOnly(
        [
            new("by author", true, false), new("other one", false, false), new("other two", false, false), new("pinned by other", false, true),
        ]);

        Assert.Equal(["by author", "pinned by other"], kept.Select(c => c.Text));
        Assert.True(kept[1].IsPinned);
        Assert.False(kept[1].IsAuthor);
    }

    [Fact]
    public async Task Author_replies_go_into_the_artifact_and_after_the_caption()
    {
        var (outcome, context) = await Run(new YtDlpResult(0, Fixture(), ""));

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal($"Instagram reel by ann\n\n{Caption}\n\nAuthor comments:\n- Repo: https://github.com/example/skill\n- Pinned tip from a fan", context.Text);
        var stored = JsonSerializer.Deserialize<List<CommentRead>>(context.Get(Artifacts.Comments)!, SquirrelJson.Options)!;
        Assert.Equal(2, stored.Count);
        Assert.DoesNotContain(stored, c => c.Text.Contains("spam"));
        Assert.Equal(context.Text!.Length, JsonSerializer.SerializeToElement(outcome.Result).GetProperty("contentLength").GetInt32());
    }

    [Theory]
    [InlineData("https://www.instagram.com/ann/reel/Dgkmm3yIXNy/", true)]
    [InlineData("https://www.instagram.com/ann/p/Dgkmm3yIXNy/", false)]
    public async Task A_p_link_gets_author_comments_only_when_its_og_url_is_a_reel(string ogUrl, bool reel)
    {
        const string url = "https://www.instagram.com/p/Dgkmm3yIXNy/";
        var page = Page.Replace("<head>", $"""<head><meta property="og:url" content="{ogUrl}">""");
        var context = new PipelineContext(Items.New("a", url: url)) { Page = new FetchedPage(new Uri(url), "text/html", page) };
        var fake = new FakeYtDlp(_ => new YtDlpResult(0, Fixture(), ""));
        var handler = new InstagramComments(new InstagramCaptionExtract(new ExtractOptions()), fake, proxy);
        Assert.True(handler.CanHandle(context.Item));

        var outcome = await handler.RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(reel, context.Text!.Contains("Author comments:"));
        Assert.Equal(reel, context.Get(Artifacts.Comments) is not null);
        Assert.Equal(reel ? ["https://www.instagram.com/reel/Dgkmm3yIXNy/"] : [], fake.Calls.Select(c => c[^1]));
    }

    [Fact]
    public async Task A_reel_without_author_replies_gets_an_empty_artifact_and_no_error()
    {
        var (outcome, context) = await Run(new YtDlpResult(0, """{"comments":[{"text":"nice","author_is_uploader":false,"is_pinned":false}]}""", ""));

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("[]", context.Get(Artifacts.Comments));
        Assert.Equal($"Instagram reel by ann\n\n{Caption}", context.Text);
        Assert.False(JsonSerializer.SerializeToElement(outcome.Result).TryGetProperty("commentsError", out _));
    }

    [Fact]
    public async Task A_yt_dlp_failure_keeps_the_caption_and_records_the_reason()
    {
        var (outcome, context) = await Run(new YtDlpResult(1, "", "ERROR: login required"));

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal($"Instagram reel by ann\n\n{Caption}", context.Text);
        Assert.Equal("comments-failed: ERROR: login required", JsonSerializer.SerializeToElement(outcome.Result).GetProperty("commentsError").GetString());
    }
}
