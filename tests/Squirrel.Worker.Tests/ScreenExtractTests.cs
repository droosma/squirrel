using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;
using Xunit.Abstractions;

namespace Squirrel.Tests;

public sealed class ScreenExtractTests(ITestOutputHelper output) : IDisposable
{
    private const string PostUrl = "https://www.instagram.com/p/Abcde12345/";
    private const string ReelUrl = "https://www.instagram.com/reel/Abcde12345/";
    private const string NoCaption = """<html><head><meta property="og:title" content="ann on Instagram: &quot;&quot;"></head></html>""";
    private const string LoginPage = """<html><head><title>Instagram</title><meta name="description" content="Welcome back to Instagram. Sign in to see photos."></head></html>""";

    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("squirrel-screen-extract-");

    public void Dispose() => temp.Delete(recursive: true);

    private sealed class Download(Func<string, PostMedia?> download) : IPostMediaDownload
    {
        public int Calls { get; private set; }

        public Task<PostMedia?> DownloadAsync(CaptureItem item, string folder, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(download(folder));
        }
    }

    private sealed class Claude(Func<ClaudeCliResult> screen) : IClaudeCli
    {
        public int Pictures { get; private set; }

        public List<string> Texts { get; } = [];

        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (arguments.Contains("stream-json"))
            {
                Pictures++;
                return Task.FromResult(screen());
            }

            Texts.Add(stdin);
            return Task.FromResult(stdin.Contains("<<<SCREEN-", StringComparison.Ordinal)
                ? QueueClaude.Structured(new
                {
                    things = new[] { "Alpha", "Bravo", "Charlie" }.Select(name => new { kind = "tool", name, maker = "", said = "", rating = "", seen = new[] { "screen" } }),
                })
                : FakeClaudeCli.Success("Three tools on the screen."));
        }
    }

    private static ClaudeCliResult Titles() => PictureClaude.Answer("3 tools", ("Alpha", "", "", ""), ("Bravo", "", "", ""), ("Charlie", "", "", ""));

    private static PostMedia Photo(string folder)
    {
        var path = Path.Combine(folder, "media-1.jpg");
        Ffmpeg.Make("-f", "lavfi", "-i", "color=c=red:s=360x640", "-frames:v", "1", path);
        return new PostMedia(null, [path]);
    }

    private static PostMedia TitleCards(string folder)
    {
        var path = Path.Combine(folder, "media-1.mp4");
        Ffmpeg.Make("-f", "lavfi", "-i", "color=c=red:s=360x640:r=2:d=7", "-f", "lavfi", "-i", "color=c=lime:s=360x640:r=2:d=7",
            "-f", "lavfi", "-i", "color=c=blue:s=360x640:r=2:d=6", "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1[v]", "-map", "[v]",
            "-pix_fmt", "yuv420p", "-c:v", "mpeg4", path);
        return new PostMedia(path, []);
    }

    private IHost Worker(IPostMediaDownload download, IClaudeCli? claude, bool media = true, bool screen = true)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory",
            ["Queue:Provider"] = "InMemory",
            ["Knowledge:Owner"] = "github:1",
            ["Media:Enabled"] = media.ToString(),
            ["Media:Screen"] = screen.ToString(),
            ["Media:TempRoot"] = temp.FullName,
            ["Media:FfmpegPath"] = Ffmpeg.Path,
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.AddSingleton<IPostMediaDownload>(download);
        if (claude is not null)
        {
            builder.Services.AddSingleton(claude);
        }

        builder.Services.AddSingleton<IYtDlpRunner>(new FakeYtDlp(args =>
        {
            var to = args.ToList().IndexOf("-o");
            if (to >= 0)
            {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(args[to + 1])!, "media.m4a"), "audio");
            }

            return new YtDlpResult(0, "{}", "");
        }));
        builder.Services.AddSingleton<IAudioConverter>(new FakeConverter());
        builder.Services.AddSingleton<ITranscriber>(new FakeTranscriber(_ => ""));
        return builder.Build();
    }

    private static PipelineContext Context(string url, string page) =>
        new(Items.New("a", url: url)) { Page = new FetchedPage(new Uri(url), "text/html", page) };

    private static async Task<StepOutcome> ExtractAsync(IHost host, PipelineContext context)
    {
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(context.Item, Ct);
        return await host.Services.GetServices<IHandler>().OfType<InstagramComments>().Single().RunAsync(context, Ct);
    }

    private static async Task<(StepOutcome Summary, StepOutcome Things)> GoOnAsync(IHost host, PipelineContext context, IClaudeCli claude)
    {
        var content = host.Services.GetRequiredService<IContentStore>();
        foreach (var name in new[] { Artifacts.Text, Artifacts.Title, Artifacts.Screen })
        {
            await content.SaveAsync(context.Item.Id, name, context.Get(name)!, Ct);
        }

        var summary = await host.Services.GetServices<IHandler>().Single(h => h.Step == PipelineSteps.Summarise).RunAsync(context, Ct);
        var items = (InMemoryCaptureStore)host.Services.GetRequiredService<ICaptureStore>();
        var things = new ThingsStep(claude,
            [new CaptionReader(content), new SpeechReader(content), host.Services.GetRequiredService<ScreenReader>()],
            [ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]).Single(k => k.Name == ThingKind.Tool)], [], new InMemoryKnowledgeStore(items), items, content,
            new KnowledgeOwner("github", "1"), new ClaudeOptions(), TimeProvider.System, host.Services.GetRequiredService<PostMediaFolder>());
        return (summary, await things.RunAsync(context, Ct));
    }

    private static string[] Names(StepOutcome things) =>
        things.Result!["things"]!.AsArray().Select(t => (string)t!["name"]!).ToArray();

    private static JsonElement Result(StepOutcome outcome) => JsonSerializer.SerializeToElement(outcome.Result);

    private async Task CheckThreeThingsAsync(string url, Func<string, PostMedia> media, string header)
    {
        var claude = new Claude(Titles);
        var download = new Download(media);
        using var host = Worker(download, claude);
        var context = Context(url, NoCaption);

        var extract = await ExtractAsync(host, context);
        Assert.Equal(StepStatus.Done, extract.Status);
        Assert.Equal($"{header}\n\n\n\nOn the screen:\n3 tools\nAlpha |  |  | \nBravo |  |  | \nCharlie |  |  | ", context.Text);
        Assert.Equal("ann: 3 tools", context.Title);
        Assert.True(Result(extract).GetProperty("screen").GetBoolean());
        Assert.Equal(context.Text!.Length, Result(extract).GetProperty("contentLength").GetInt32());

        var (summary, things) = await GoOnAsync(host, context, claude);

        Assert.Equal(StepStatus.Done, summary.Status);
        Assert.Equal("Three tools on the screen.", context.Summary);
        Assert.Contains("Alpha", claude.Texts[0]);
        Assert.Equal(["Alpha", "Bravo", "Charlie"], Names(things));
        Assert.DoesNotContain("<<<CAPTION-", claude.Texts[^1]);
        Assert.Equal(1, claude.Pictures);
        Assert.Equal(1, download.Calls);
        Assert.Empty(temp.GetFileSystemInfos());
    }

    [FfmpegFact]
    public Task A_photo_post_without_a_caption_gives_three_things_and_a_summary() => CheckThreeThingsAsync(PostUrl, Photo, "Instagram post by ann");

    [FfmpegFact]
    public Task A_silent_video_with_three_title_cards_gives_three_things_and_a_summary() => CheckThreeThingsAsync(ReelUrl, TitleCards, "Instagram reel by ann");

    [FfmpegFact]
    public async Task A_short_caption_stays_in_the_title_the_text_and_the_caption_source()
    {
        var claude = new Claude(Titles);
        using var host = Worker(new Download(Photo), claude);
        var context = Context(PostUrl, NoCaption.Replace("&quot;&quot;", "&quot;My favourites&quot;", StringComparison.Ordinal));

        var extract = await ExtractAsync(host, context);
        Assert.Equal(StepStatus.Done, extract.Status);
        Assert.Equal("ann: My favourites", context.Title);
        Assert.Equal("Instagram post by ann\n\nMy favourites\n\nOn the screen:\n3 tools\nAlpha |  |  | \nBravo |  |  | \nCharlie |  |  | ", context.Text);

        await GoOnAsync(host, context, claude);

        var caption = claude.Texts[^1].Split("<<<CAPTION-")[1].Split("<<<")[0];
        Assert.Contains("My favourites", caption);
        Assert.DoesNotContain("On the screen", caption);
        Assert.DoesNotContain("Alpha", caption);
    }

    [FfmpegFact]
    public async Task A_login_page_of_a_post_that_can_be_downloaded_is_read()
    {
        using var host = Worker(new Download(Photo), new Claude(Titles));
        var context = Context(PostUrl, LoginPage);

        var outcome = await ExtractAsync(host, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("3 tools", context.Title);
        Assert.StartsWith("Instagram post\n\n\n\nOn the screen:\n", context.Text);
    }

    [Fact]
    public async Task Stored_blocks_of_the_current_version_are_used_without_a_new_call()
    {
        var download = new Download(_ => null);
        var claude = new Claude(Titles);
        using var host = Worker(download, claude);
        var context = Context(PostUrl, NoCaption);
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(context.Item, Ct);
        await host.Services.GetRequiredService<IContentStore>().SaveAsync(context.Item.Id, Artifacts.Screen,
            JsonSerializer.Serialize(new ScreenBlocks(ScreenReader.Prompt.Version, [new PostBlock(PostSources.Screen, "Dune")]), SquirrelJson.Options), Ct);

        var outcome = await ExtractAsync(host, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("ann: Dune", context.Title);
        Assert.Equal((0, 0), (download.Calls, claude.Pictures));
    }

    [FfmpegFact]
    public async Task A_post_with_nothing_readable_ends_needs_extractor_and_says_that_the_screen_was_tried()
    {
        using var host = Worker(new Download(Photo), new Claude(() => PictureClaude.Answer("")));
        var context = Context(PostUrl, NoCaption);

        var outcome = await ExtractAsync(host, context);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("Thin caption: 0 characters", outcome.Error);
        Assert.False(Result(outcome).GetProperty("screen").GetBoolean());
        Assert.Null(context.Text);
        Assert.Null(context.Get(Artifacts.Screen));
    }

    [Fact]
    public async Task A_failed_download_ends_needs_extractor_with_the_reason()
    {
        using var host = Worker(new Download(_ => throw new InvalidOperationException("the download failed: gone")), new Claude(Titles));

        var outcome = await ExtractAsync(host, Context(PostUrl, NoCaption));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal("the download failed: gone", Result(outcome).GetProperty("screenError").GetString());
        Assert.Empty(temp.GetFileSystemInfos());
    }

    [FfmpegFact]
    public async Task A_usage_limit_blocks_the_step_and_marks_nothing() =>
        await CheckBlockedAsync(StepStatus.BlockedQuota, """{"type":"result","is_error":true,"result":"You've hit your limit"}""");

    [FfmpegFact]
    public async Task A_login_failure_blocks_the_step_and_marks_nothing() =>
        await CheckBlockedAsync(StepStatus.BlockedAuth, """{"type":"result","is_error":true,"api_error_status":401,"result":"no"}""");

    [FfmpegFact]
    public async Task A_usage_limit_blocks_a_post_that_has_text() =>
        await CheckBlockedAsync(StepStatus.BlockedQuota, """{"type":"result","is_error":true,"result":"You've hit your limit"}""", Captioned);

    [FfmpegFact]
    public async Task A_login_failure_blocks_a_post_that_has_text() =>
        await CheckBlockedAsync(StepStatus.BlockedAuth, """{"type":"result","is_error":true,"api_error_status":401,"result":"no"}""", Captioned);

    private async Task CheckBlockedAsync(string status, string answer, string page = NoCaption)
    {
        using var host = Worker(new Download(Photo), new Claude(() => new ClaudeCliResult(1, answer, "")));
        var context = Context(PostUrl, page);

        var outcome = await ExtractAsync(host, context);

        Assert.Equal(status, outcome.Status);
        Assert.Null(outcome.Result);
        Assert.Equal(page == Captioned, context.Text is not null);
        Assert.Null(context.Get(Artifacts.Screen));
        Assert.Empty(temp.GetFileSystemInfos());
    }

    [Fact]
    public async Task The_day_limit_of_the_reader_blocks_the_step_as_a_usage_limit()
    {
        var media = new MediaOptions { TempRoot = temp.FullName };
        var reader = new ScreenReader(new Claude(Titles), new PictureFrames("ffmpeg"), new ScreenBudget(TimeProvider.System, 0), new ClaudeOptions());
        var caption = new InstagramCaptionExtract(new ExtractOptions());
        var handler = new ScreenText(caption, caption, reader, new PostMediaFolder(new Download(_ => null), media), new InMemoryCaptureStore());

        var outcome = await handler.RunAsync(Context(PostUrl, NoCaption), Ct);

        Assert.Equal(StepStatus.BlockedQuota, outcome.Status);
        Assert.True(outcome.StepLimit);
    }

    [Fact]
    public void The_extract_handler_of_the_worker_declares_the_screen_output()
    {
        using var host = Worker(new Download(_ => null), new Claude(Titles));

        Assert.Contains(Artifacts.Screen, host.Services.GetServices<IHandler>().OfType<InstagramComments>().Single().Outputs);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task With_media_or_the_screen_off_nothing_changes(bool media, bool screen)
    {
        var download = new Download(_ => null);
        var claude = new Claude(Titles);
        using var host = Worker(download, claude, media, screen);

        var outcome = await ExtractAsync(host, Context(PostUrl, NoCaption));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.False(Result(outcome).TryGetProperty("screen", out _));
        Assert.Equal((0, 0), (download.Calls, claude.Pictures));
    }

    private const string Captioned = """<html><head><meta property="og:title" content="ann on Instagram: &quot;Ten books that I loved this year and that I would read again on any holiday.&quot;"></head></html>""";

    private async Task<(IHost Host, PipelineContext Context, StepOutcome Extract)> ReadCaptionedAsync(IClaudeCli claude, IPostMediaDownload download, bool screen = true)
    {
        var host = Worker(download, claude, screen: screen);
        var context = Context(PostUrl, Captioned);
        return (host, context, await ExtractAsync(host, context));
    }

    private static async Task<string> SummariseAsync(IHost host, PipelineContext context, Claude claude)
    {
        var content = host.Services.GetRequiredService<IContentStore>();
        foreach (var name in new[] { Artifacts.Text, Artifacts.Screen })
        {
            if (context.Get(name) is { } value)
            {
                await content.SaveAsync(context.Item.Id, name, value, Ct);
            }
        }

        await host.Services.GetServices<IHandler>().Single(h => h.Step == PipelineSteps.Summarise).RunAsync(context, Ct);
        return claude.Texts[^1];
    }

    [FfmpegFact]
    public async Task Names_on_the_screen_of_a_post_with_a_caption_reach_the_summary_without_a_second_picture_call()
    {
        var claude = new Claude(Titles);
        var download = new Download(Photo);
        var (host, context, extract) = await ReadCaptionedAsync(claude, download);
        using var _ = host;

        Assert.Equal(StepStatus.Done, extract.Status);
        Assert.Equal("Instagram post by ann\n\nTen books that I loved this year and that I would read again on any holiday.", context.Text);
        Assert.Equal("ann: Ten books that I loved this year and that I would read again on any holiday.", context.Title);
        Assert.True(Result(extract).GetProperty("screen").GetBoolean());

        var page = (await SummariseAsync(host, context, claude)).Split("<<<PAGE-")[1];
        Assert.Contains("On the screen:\n3 tools\nAlpha", page);

        var (_, things) = await GoOnAsync(host, context, claude);
        Assert.Equal(["Alpha", "Bravo", "Charlie"], Names(things));
        Assert.Equal((1, 1), (claude.Pictures, download.Calls));
        Assert.Empty(temp.GetFileSystemInfos());
    }

    [FfmpegFact]
    public async Task A_post_with_nothing_on_the_screen_keeps_its_caption_and_is_not_read_again()
    {
        var claude = new Claude(() => PictureClaude.Answer(""));
        var download = new Download(Photo);
        var (host, context, extract) = await ReadCaptionedAsync(claude, download);
        using var _ = host;

        Assert.False(Result(extract).GetProperty("screen").GetBoolean());
        Assert.DoesNotContain("On the screen", await SummariseAsync(host, context, claude));

        await GoOnAsync(host, context, claude);
        Assert.Equal((1, 1), (claude.Pictures, download.Calls));
    }

    [Fact]
    public async Task A_post_with_a_caption_goes_on_without_the_screen_when_the_download_fails()
    {
        var claude = new Claude(Titles);
        var (host, context, extract) = await ReadCaptionedAsync(claude, new Download(_ => throw new InvalidOperationException("gone")));
        using var _ = host;

        Assert.Equal(StepStatus.Done, extract.Status);
        Assert.Equal("gone", Result(extract).GetProperty("screenError").GetString());
        Assert.Null(context.Get(Artifacts.Screen));
        Assert.Empty(temp.GetFileSystemInfos());
    }

    [Fact]
    public async Task A_post_with_a_caption_and_the_reader_off_is_not_read()
    {
        var claude = new Claude(Titles);
        var download = new Download(Photo);
        var (host, context, extract) = await ReadCaptionedAsync(claude, download, screen: false);
        using var _ = host;

        Assert.Equal(StepStatus.Done, extract.Status);
        Assert.False(Result(extract).TryGetProperty("screen", out var _));
        Assert.Equal((0, 0), (claude.Pictures, download.Calls));
    }

    private ScreenText Wrapped(IHandler inner, Func<PostMedia?> files, int perDay = ScreenBudget.PostsPerDay, IContentStore? content = null)
    {
        var reader = new ScreenReader(new Claude(Titles), new PictureFrames("ffmpeg"), new ScreenBudget(TimeProvider.System, perDay), new ClaudeOptions());
        return new ScreenText(inner, new InstagramCaptionExtract(new ExtractOptions()), reader,
            new PostMediaFolder(new Download(_ => files()), new MediaOptions { TempRoot = temp.FullName }), content ?? new InMemoryCaptureStore());
    }

    [Fact]
    public async Task The_day_limit_of_the_reader_does_not_stop_a_post_that_has_text()
    {
        var caption = new InstagramCaptionExtract(new ExtractOptions());

        var outcome = await Wrapped(caption, () => null, perDay: 0).RunAsync(Context(PostUrl, Captioned), Ct);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Contains("limit", Result(outcome).GetProperty("screenError").GetString());
    }

    [Theory]
    [InlineData(StepStatus.Done, true)]
    [InlineData(StepStatus.NeedsExtractor, false)]
    public async Task A_youtube_video_is_read_only_when_it_has_text(string status, bool read)
    {
        var inner = new FakeHandler(PipelineSteps.Extract, "YouTubeTranscript", context =>
        {
            context.Text = "A transcript.";
            return status == StepStatus.Done ? StepOutcome.Done([]) : StepOutcome.Stop(status, "no captions", []);
        });
        var context = Context("https://www.youtube.com/shorts/Abcde123456", NoCaption);

        var outcome = await Wrapped(inner, () => new PostMedia(null, [])).RunAsync(context, Ct);

        Assert.Equal(status, outcome.Status);
        Assert.Equal("A transcript.", context.Text);
        Assert.Equal(read, outcome.Result!.ContainsKey(ScreenText.Tried));
        Assert.Equal(read, context.Get(Artifacts.Screen) is not null);
    }

    [FfmpegFact]
    public Task A_usage_limit_blocks_a_youtube_video_that_has_text() =>
        CheckBlockedVideoAsync(StepStatus.BlockedQuota, """{"type":"result","is_error":true,"result":"You've hit your limit"}""");

    [FfmpegFact]
    public Task A_login_failure_blocks_a_youtube_video_that_has_text() =>
        CheckBlockedVideoAsync(StepStatus.BlockedAuth, """{"type":"result","is_error":true,"api_error_status":401,"result":"no"}""");

    private async Task CheckBlockedVideoAsync(string status, string answer)
    {
        var inner = new FakeHandler(PipelineSteps.Extract, "YouTubeTranscript", context =>
        {
            context.Text = "A transcript.";
            return StepOutcome.Done([]);
        });
        using var host = Worker(new Download(_ => null), new Claude(() => new ClaudeCliResult(1, answer, "")));
        var context = Context("https://www.youtube.com/shorts/Abcde123456", NoCaption);
        var files = temp.CreateSubdirectory("files").FullName;

        var outcome = await new ScreenText(inner, new InstagramCaptionExtract(new ExtractOptions()), host.Services.GetRequiredService<ScreenReader>(),
            new PostMediaFolder(new Download(_ => Photo(files)), new MediaOptions { TempRoot = temp.FullName }), new InMemoryCaptureStore()).RunAsync(context, Ct);

        Assert.Equal(status, outcome.Status);
        Assert.Null(context.Get(Artifacts.Screen));
    }

    [Theory]
    [InlineData(true, typeof(ScreenText))]
    [InlineData(false, typeof(YouTubeTranscript))]
    public void The_worker_reads_the_screen_of_a_youtube_video_while_the_reader_is_on(bool screen, Type handler)
    {
        using var host = Worker(new Download(_ => null), new Claude(Titles), screen: screen);

        var extract = host.Services.GetServices<IHandler>().Single(h => h.Name == "YouTubeTranscript");

        Assert.IsType(handler, extract);
    }

    [RealClaudeFact]
    public async Task Real_Claude_reads_a_photo_post_without_a_caption()
    {
        var download = new Download(folder =>
        {
            var path = Path.Combine(folder, "media-1.jpg");
            var titles = new[] { "Tools I use every day", "1. ripgrep", "2. Excalidraw", "3. Syncthing" };
            var draw = string.Join(',', titles.Select((t, i) => $"drawtext=text='{t}':fontsize={(i == 0 ? 44 : 56)}:fontcolor=white:x=40:y={120 + i * 150}"));
            Ffmpeg.Make("-f", "lavfi", "-i", "color=c=navy:s=720x900", "-vf", draw, "-frames:v", "1", path);
            return new PostMedia(null, [path]);
        });
        var cli = new ProcessClaudeCli(new ClaudeOptions().Path);
        using var host = Worker(download, cli);
        var context = Context(PostUrl, NoCaption);

        var extract = await ExtractAsync(host, context);
        output.WriteLine($"extract: {extract.Status}\n{Result(extract)}\n--- text\n{context.Text}\n---");
        var (summary, things) = await GoOnAsync(host, context, cli);

        output.WriteLine($"summarise: {summary.Status}\ntitle: {context.Get(Artifacts.SummaryTitle)}\n{context.Summary}");
        output.WriteLine($"things: {things.Status}\n{things.Result!.ToJsonString()}");
        Assert.Equal(3, Names(things).Length);
    }
}
