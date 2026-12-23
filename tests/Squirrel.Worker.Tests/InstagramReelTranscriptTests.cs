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

    private Task<StepOutcome> Run(FakeYtDlp fake, PipelineContext context, Func<string, string>? transcribe = null) =>
        Handler(fake, transcribe).RunAsync(context, CancellationToken.None);

    private InstagramReelTranscript Handler(FakeYtDlp fake, Func<string, string>? transcribe = null) =>
        new(new InstagramCaptionExtract(new ExtractOptions()), fake, proxy, new FakeConverter(), new FakeTranscriber(transcribe ?? (_ => "it is openai slash mcpfs")), new MediaOptions { TempRoot = root });

    private static string? AudioError(StepOutcome outcome) =>
        JsonSerializer.SerializeToElement(outcome.Result).TryGetProperty("audioError", out var e) ? e.GetString() : null;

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
    [InlineData("instagram", "https://www.instagram.com/p/AbC/", true)]
    [InlineData("instagram", "https://www.instagram.com/someone/", false)]
    [InlineData("web", "https://example.com/reel/x/", false)]
    public void Only_instagram_urls_that_may_be_a_reel_are_handled_and_go_to_lane_media(string sourceType, string url, bool reel)
    {
        Assert.Equal(reel, QueueLanes.MayBeReel(sourceType, url));
        Assert.Equal(reel ? "media" : null, QueueLanes.For(sourceType, url));
    }

    [Fact]
    public void Media_off_registers_no_reel_handler_so_the_caption_handler_runs_alone()
    {
        var registry = new HandlerRegistry([new InstagramCaptionExtract(new ExtractOptions())], [PipelineSteps.Extract]);

        Assert.IsType<InstagramCaptionExtract>(registry.Plan(Items.New("a", url: ReelUrl))[0].Handler);
    }

    [Fact]
    public async Task The_download_uses_the_instagram_extractor_the_proxy_and_the_limits()
    {
        var fake = Ytdlp();

        await Run(fake, Context());

        var args = fake.Calls[0];
        Assert.Equal("instagram", args[args.ToList().IndexOf("--use-extractors") + 1]);
        Assert.Equal($"http://127.0.0.1:{proxy.Port}", args[args.ToList().IndexOf("--proxy") + 1]);
        Assert.Equal("200M", args[args.ToList().IndexOf("--max-filesize") + 1]);
        Assert.Equal("duration<=?180", args[args.ToList().IndexOf("--match-filter") + 1]);
        Assert.Equal("--", args[^2]);
        Assert.Contains("--ignore-config", args);
        Assert.Contains("--no-playlist", args);
    }

    [Fact]
    public async Task A_page_without_a_caption_stops_before_any_download()
    {
        var fake = Ytdlp();
        var context = new PipelineContext(Items.New("a", url: ReelUrl)) { Page = new FetchedPage(new Uri(ReelUrl), "text/html", "<html></html>") };

        var outcome = await Run(fake, context);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task A_url_without_a_valid_shortcode_keeps_the_caption_and_downloads_nothing()
    {
        var fake = Ytdlp();
        var url = "https://www.instagram.com/reel/a%20b/";
        var context = new PipelineContext(Items.New("a", url: url)) { Page = new FetchedPage(new Uri(url), "text/html", Page) };

        var outcome = await Run(fake, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("instagram-extractor-failed: no reel shortcode in the URL.", AudioError(outcome));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Exit_zero_without_an_audio_file_records_no_audio()
    {
        var outcome = await Run(Ytdlp(file: false), Context());

        Assert.Equal("instagram-extractor-failed: no audio file", AudioError(outcome));
    }

    [Fact]
    public async Task A_filtered_reel_names_the_duration_limit()
    {
        var fake = new FakeYtDlp(_ => new YtDlpResult(0, "Video by x does not pass filter (duration<=?180), skipping ..", ""));

        var outcome = await Run(fake, Context());

        Assert.Equal("instagram-extractor-failed: over 180 s", AudioError(outcome));
    }

    private const string PostUrl = "https://www.instagram.com/p/DhQYMHcvjAz/";

    private static PipelineContext PostContext(string ogUrl, string caption = Caption) => new(Items.New("a", url: PostUrl))
    {
        Page = new FetchedPage(new Uri(PostUrl), "text/html", $"""<html><head><meta property="og:title" content="ann on Instagram: &quot;{caption}&quot;"><meta property="og:url" content="{ogUrl}"></head></html>"""),
    };

    [Fact]
    public async Task A_p_link_whose_og_url_is_a_reel_gets_the_transcript_from_the_shortcode_only()
    {
        var fake = Ytdlp();
        var context = PostContext("https://elsewhere.example/nick/reel/Dgkmm3yIXNy/?x=1");

        var outcome = await Run(fake, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal($"Instagram reel by ann\n\n{Caption}\n\nTranscript:\nit is openai slash mcpfs", context.Text);
        Assert.Equal("https://www.instagram.com/reel/Dgkmm3yIXNy/", fake.Calls[0][^1]);
    }

    [Theory]
    [InlineData("https://www.instagram.com/ann/p/DhQYMHcvjAz/", Caption, StepStatus.Done)]
    [InlineData("not a url", Caption, StepStatus.Done)]
    [InlineData("https://www.instagram.com/ann/p/DhQYMHcvjAz/", "wow", StepStatus.NeedsExtractor)]
    public async Task A_p_link_to_a_photo_post_stays_a_post_and_downloads_nothing(string ogUrl, string caption, string status)
    {
        var fake = Ytdlp();
        var context = PostContext(ogUrl, caption);

        var outcome = await Run(fake, context);

        Assert.Equal(status, outcome.Status);
        Assert.Equal(status == StepStatus.Done ? $"Instagram post by ann\n\n{caption}" : null, context.Text);
        Assert.Null(AudioError(outcome));
        Assert.False(JsonSerializer.SerializeToElement(outcome.Result).TryGetProperty("caption", out _));
        Assert.Empty(fake.Calls);
    }

    private const string ThinPage = """<html><head><meta property="og:title" content="ann on Instagram: &quot;wow&quot;"></head></html>""";

    private static PipelineContext ThinContext() => new(Items.New("a", url: ReelUrl)) { Page = new FetchedPage(new Uri(ReelUrl), "text/html", ThinPage) };

    [Fact]
    public async Task A_thin_caption_with_a_transcript_is_done_with_caption_and_transcript()
    {
        var context = ThinContext();

        var outcome = await Run(Ytdlp(), context, _ => "hello world this is a reel");

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("Instagram reel by ann\n\nwow\n\nTranscript:\nhello world this is a reel", context.Text);
        Assert.Equal(context.Text!.Length, JsonSerializer.SerializeToElement(outcome.Result).GetProperty("contentLength").GetInt32());
    }

    [Fact]
    public async Task A_thin_caption_with_an_empty_transcript_stays_needs_extractor()
    {
        var outcome = await Run(Ytdlp(), ThinContext(), _ => " ");

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("Thin caption: 3 characters", outcome.Error);
        Assert.False(JsonSerializer.SerializeToElement(outcome.Result).TryGetProperty("caption", out _));
    }

    [Fact]
    public async Task An_empty_transcript_keeps_the_caption_and_records_the_reason()
    {
        var context = Context();

        var outcome = await Run(Ytdlp(), context, _ => "  ");

        Assert.Equal($"Instagram reel by ann\n\n{Caption}", context.Text);
        Assert.Equal("instagram-extractor-failed: the transcript is empty.", AudioError(outcome));
    }

    [Theory]
    [InlineData("timeout", "transcription-timeout: ")]
    [InlineData("limit", "transcription-limit: ")]
    [InlineData("failed", "transcription-failed: ")]
    public async Task A_transcription_failure_keeps_the_caption_and_records_the_reason(string kind, string prefix)
    {
        var context = Context();

        var outcome = await Run(Ytdlp(), context, _ => kind switch
        {
            "timeout" => throw new TimeoutException("slow"),
            "limit" => throw new TranscriptionLimitException("big"),
            _ => throw new TranscriptionException("bad"),
        });

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.StartsWith(prefix, AudioError(outcome));
        Assert.DoesNotContain("Transcript:", context.Text);
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task The_result_reports_the_transcript_and_the_full_text_length()
    {
        var context = Context();

        var outcome = await Run(Ytdlp(), context);

        var result = JsonSerializer.SerializeToElement(outcome.Result);
        Assert.Equal("fake", result.GetProperty("transcriber").GetString());
        Assert.Equal(24, result.GetProperty("transcriptLength").GetInt32());
        Assert.Equal(context.Text!.Length, result.GetProperty("textLength").GetInt32());
        Assert.Null(AudioError(outcome));
    }

    [Fact]
    public void The_handler_describes_itself_for_the_config_hash()
    {
        var handler = Handler(Ytdlp());

        Assert.Equal(PipelineSteps.Extract, handler.Step);
        Assert.Equal("InstagramReelTranscript", handler.Name);
        Assert.Contains("transcriber=fake", handler.Configuration);
        Assert.Contains("maxAudioMegabytes=200", handler.Configuration);
        Assert.Equal([Artifacts.Html, Artifacts.Page], handler.Inputs);
        Assert.Equal([Artifacts.Text, Artifacts.Title], handler.Outputs);
        Assert.True(handler.CanHandle(Items.New("a", url: ReelUrl)));
        Assert.True(handler.CanHandle(Items.New("a", url: "https://www.instagram.com/p/AbCdE/")));
        Assert.False(handler.CanHandle(Items.New("a", url: "https://www.instagram.com/someone/")));
    }
}
