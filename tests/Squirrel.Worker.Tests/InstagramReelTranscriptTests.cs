using System.Net;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public sealed class InstagramReelTranscriptTests : IDisposable
{
    private const string ReelUrl = "https://www.instagram.com/reel/Dgkmm3yIXNy/";
    private const string Caption = "Stop prompting, start improving. This agent skill rewrites your components.";
    private const string Page = $$"""<html><head><meta property="og:title" content="ann on Instagram: &quot;{{Caption}}&quot;"></head></html>""";

    private readonly string root = Directory.CreateTempSubdirectory("ig-test-").FullName;
    private readonly PublicAddressProxy proxy = new(new SafeConnect((_, _) => Task.FromResult<IPAddress[]>([]), PublicAddress.IsPublic));

    public void Dispose()
    {
        proxy.Dispose();
        Directory.Delete(root, recursive: true);
    }

    private static PipelineContext Context(string url = ReelUrl) => new(Items.New("a", url: url)) { Page = new FetchedPage(new Uri(url), "text/html", Page) };

    private Task<StepOutcome> Run(FakeYtDlp fake, PipelineContext context) =>
        new InstagramReelTranscript(new InstagramCaptionExtract(new ExtractOptions()), fake, proxy, new FakeConverter(), new FakeTranscriber(_ => "it is openai slash mcpfs"), new MediaOptions { TempRoot = root })
            .RunAsync(context, CancellationToken.None);

    private static FakeYtDlp Ytdlp(int exit = 0, string stderr = "", bool file = true) => new(args =>
    {
        if (file)
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(args[args.ToList().IndexOf("-o") + 1])!, "media.m4a"), "audio");
        }

        return new YtDlpResult(exit, "", stderr);
    });

    [Fact]
    public async Task A_reel_gets_the_caption_then_the_transcript_and_the_folder_is_cleaned()
    {
        var fake = Ytdlp();
        var context = Context();

        var outcome = await Run(fake, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal($"Instagram reel by ann\n\n{Caption}\n\nTranscript:\nit is openai slash mcpfs", context.Text);
        Assert.Equal(context.Text!.Length, JsonSerializer.SerializeToElement(outcome.Result).GetProperty("contentLength").GetInt32());
        Assert.Equal("https://www.instagram.com/reel/Dgkmm3yIXNy/", fake.Calls[0][^1]);
        Assert.Contains("instagram", fake.Calls[0]);
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task A_yt_dlp_failure_keeps_the_caption_and_records_the_reason()
    {
        var context = Context();

        var outcome = await Run(Ytdlp(1, "ERROR: login required\n", file: false), context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal($"Instagram reel by ann\n\n{Caption}", context.Text);
        Assert.Equal("instagram-extractor-failed: ERROR: login required", JsonSerializer.SerializeToElement(outcome.Result).GetProperty("audioError").GetString());
    }

    [Fact]
    public async Task A_network_error_throws_so_the_worker_retries() =>
        await Assert.ThrowsAsync<HttpRequestException>(() => Run(Ytdlp(1, "ERROR: Connection reset by peer", file: false), Context()));

    [Theory]
    [InlineData("instagram", "https://www.instagram.com/reel/Dgkmm3yIXNy/", true)]
    [InlineData("instagram", "https://www.instagram.com/p/AbC/", false)]
    [InlineData("web", "https://example.com/reel/x/", false)]
    public void Only_instagram_reels_are_handled_and_go_to_lane_media(string sourceType, string url, bool reel)
    {
        Assert.Equal(reel, QueueLanes.IsReel(sourceType, url));
        Assert.Equal(reel ? "media" : null, QueueLanes.For(sourceType, url));
    }

    [Fact]
    public void Media_off_registers_no_reel_handler_so_the_caption_handler_runs_alone()
    {
        var registry = new HandlerRegistry([new InstagramCaptionExtract(new ExtractOptions())], [PipelineSteps.Extract]);

        Assert.IsType<InstagramCaptionExtract>(registry.Plan(Items.New("a", url: ReelUrl))[0].Handler);
    }
}
