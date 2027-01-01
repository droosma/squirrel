using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The reader <c>screen</c> in the step <c>things</c>: the work folder, the stored blocks and the setting.</summary>
public sealed class ScreenFlowTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly TempFolder temp = new("screen-flow");
    private readonly InMemoryCaptureStore items = new();

    public void Dispose() => temp.Dispose();

    private sealed class Download(Func<string, PostMedia?> download) : IPostMediaDownload
    {
        public List<string> Folders { get; } = [];

        public Task<PostMedia?> DownloadAsync(CaptureItem item, string folder, CancellationToken cancellationToken)
        {
            Folders.Add(folder);
            return Task.FromResult(download(folder));
        }
    }

    private sealed class Screen(Func<string> text) : IPostReader
    {
        public int Calls { get; private set; }

        public string Source => PostSources.Screen;

        public bool CanRead(CaptureItem item) => true;

        public async Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct)
        {
            Calls++;
            var media = await source.Media(ct);
            if (media is null)
            {
                return [];
            }

            Assert.True(File.Exists(media.VideoPath));
            return [new PostBlock(Source, text())];
        }
    }

    private static PostMedia Video(string folder)
    {
        var path = Path.Combine(folder, "media-1.mp4");
        File.WriteAllText(path, "video");
        File.WriteAllText(Path.Combine(folder, "frame-00001.jpg"), "frame");
        return new PostMedia(path, []);
    }

    private async Task<CaptureItem> SaveAsync()
    {
        var item = Items.New("a", url: "https://www.instagram.com/reel/Abcde12345/") with { SourceType = SourceTypes.Instagram };
        await items.CreateIfAbsentAsync(item, Ct);
        await items.SaveAsync(item.Id, Artifacts.Text, "Instagram reel by me\n\nThe caption.", Ct);
        return item;
    }

    private ThingsStep Step(IClaudeCli cli, IPostReader? screen, IPostMediaDownload download) =>
        new(cli, screen is null ? [new CaptionReader(items)] : [new CaptionReader(items), screen], [ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]).Single(k => k.Name == ThingKind.Tool)], [],
            new InMemoryKnowledgeStore(items), items, items, new KnowledgeOwner("github", "1"), new ClaudeOptions(), TimeProvider.System,
            new PostMediaFolder(download, new MediaOptions { TempRoot = temp.FullName }));

    private static QueueClaude Recognises() => new(() => QueueClaude.Structured(new { things = Array.Empty<object>() }));

    private async Task<string?> StoredAsync() => await items.ReadAsync("a", Artifacts.Screen, Ct);

    private Task StoreAsync(int version, string text) => items.SaveAsync("a", Artifacts.Screen,
        new JsonObject { ["version"] = version, ["blocks"] = new JsonArray(new JsonObject { ["source"] = "screen", ["text"] = text }) }.ToJsonString(), Ct);

    [Fact]
    public async Task The_screen_text_is_recognised_stored_and_used_again_without_a_new_call()
    {
        var item = await SaveAsync();
        var screen = new Screen(() => "Dune | Frank Herbert |  | 9/10");
        var download = new Download(Video);
        var cli = Recognises();

        await Step(cli, screen, download).RunAsync(new PipelineContext(item), Ct);

        Assert.Contains("Dune | Frank Herbert", Assert.Single(cli.Calls).Stdin);
        Assert.Contains("<<<SCREEN-", cli.Calls[0].Stdin);
        Assert.Contains("Dune", await StoredAsync());
        Assert.Empty(temp.Info.GetFileSystemInfos());

        var again = Recognises();
        await Step(again, screen, download).RunAsync(new PipelineContext(item), Ct);

        Assert.Contains("Dune", Assert.Single(again.Calls).Stdin);
        Assert.Equal(1, screen.Calls);
        Assert.Single(download.Folders);
    }

    [Fact]
    public async Task A_failed_call_leaves_the_other_readers_and_uses_the_blocks_of_an_older_version()
    {
        var item = await SaveAsync();
        await StoreAsync(0, "old words");
        var cli = Recognises();

        var outcome = await Step(cli, new Screen(() => throw new InvalidOperationException("ffmpeg is missing")), new Download(Video))
            .RunAsync(new PipelineContext(item), Ct);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("screen", (string?)outcome.Result!["readers"]![0]!["source"]);
        Assert.Contains("ffmpeg is missing", (string?)outcome.Result["error"]);
        var stdin = Assert.Single(cli.Calls).Stdin;
        Assert.Contains("The caption.", stdin);
        Assert.Contains("old words", stdin);
        Assert.Contains("old words", await StoredAsync());
        Assert.Empty(temp.Info.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("no media asked")]
    [InlineData("no media found")]
    [InlineData("download failed")]
    public async Task The_screen_text_of_a_run_without_media_is_not_stored(string media)
    {
        var item = await SaveAsync();
        var download = new Download(_ => media == "download failed" ? throw new InvalidOperationException("no network") : null);

        await Step(Recognises(), new Blind(asks: media != "no media asked"), download).RunAsync(new PipelineContext(item), Ct);

        Assert.Null(await StoredAsync());
    }

    /// <summary>A screen reader that gives a block without the video.</summary>
    private sealed class Blind(bool asks) : IPostReader
    {
        public string Source => PostSources.Screen;

        public bool CanRead(CaptureItem item) => true;

        public async Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct)
        {
            if (asks)
            {
                await ((Task)source.Media(ct)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            return [new PostBlock(Source, "Dune")];
        }
    }

    [Theory]
    [InlineData(StepStatus.BlockedAuth)]
    [InlineData(StepStatus.BlockedQuota)]
    public async Task A_login_or_limit_failure_blocks_the_step_and_leaves_no_file(string status)
    {
        var item = await SaveAsync();
        var cli = Recognises();

        var outcome = await Step(cli, new Screen(() => throw new ReaderStoppedException(status, "no")), new Download(Video))
            .RunAsync(new PipelineContext(item), Ct);

        Assert.Equal(status, outcome.Status);
        Assert.Empty(cli.Calls);
        Assert.Null(await StoredAsync());
        Assert.Empty(temp.Info.GetFileSystemInfos());
    }

    [Fact]
    public async Task A_stop_of_the_worker_leaves_no_file()
    {
        var item = await SaveAsync();
        using var stop = new CancellationTokenSource();
        var screen = new Screen(() =>
        {
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return "";
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Step(Recognises(), screen, new Download(Video)).RunAsync(new PipelineContext(item), stop.Token));

        Assert.Empty(temp.Info.GetFileSystemInfos());
    }

    [Fact]
    public async Task Without_media_nothing_is_stored_and_the_stored_blocks_count()
    {
        var item = await SaveAsync();
        await Step(Recognises(), new Screen(() => "x"), new Download(_ => null)).RunAsync(new PipelineContext(item), Ct);
        Assert.Null(await StoredAsync());

        await StoreAsync(0, "old words");
        var withoutMedia = Recognises();
        await Step(withoutMedia, new Screen(() => "x"), new Download(_ => null)).RunAsync(new PipelineContext(item), Ct);
        var withoutReader = Recognises();
        await Step(withoutReader, null, new Download(Video)).RunAsync(new PipelineContext(item), Ct);

        Assert.Contains("old words", Assert.Single(withoutMedia.Calls).Stdin);
        Assert.Contains("old words", Assert.Single(withoutReader.Calls).Stdin);
        Assert.Empty(temp.Info.GetFileSystemInfos());
    }

    [FfmpegFact]
    public async Task The_three_title_cards_of_a_video_reach_the_recognise_call()
    {
        var item = await SaveAsync();
        var download = new Download(folder =>
        {
            var path = Path.Combine(folder, "media-1.mp4");
            Ffmpeg.Make("-f", "lavfi", "-i", "color=c=red:s=360x640:r=2:d=7", "-f", "lavfi", "-i", "color=c=lime:s=360x640:r=2:d=7",
                "-f", "lavfi", "-i", "color=c=blue:s=360x640:r=2:d=6", "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1[v]", "-map", "[v]",
                "-pix_fmt", "yuv420p", "-c:v", "mpeg4", path);
            return new PostMedia(path, []);
        });
        var names = new Dictionary<string, string> { ["red"] = "Dune", ["green"] = "Emma", ["blue"] = "Ulysses" };
        var pictures = new PictureClaude(sheets => PictureClaude.Answer("",
            [.. sheets.SelectMany(Ffmpeg.Tiles).Distinct().Select(c => (names[c], "", "", ""))]));
        var screen = new ScreenReader(pictures, new PictureFrames(Ffmpeg.Path!), new ScreenBudget(TimeProvider.System), new ClaudeOptions());
        var cli = Recognises();

        await Step(cli, screen, download).RunAsync(new PipelineContext(item), Ct);

        var stdin = Assert.Single(cli.Calls).Stdin;
        Assert.All(names.Values, name => Assert.Contains(name, stdin));
        Assert.Empty(temp.Info.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("true", "true", true)]
    [InlineData("true", "false", false)]
    [InlineData("false", "true", false)]
    public async Task The_worker_reads_the_screen_only_with_media_and_screen_on(string enabled, string screen, bool reads)
    {
        var old = temp.Info.CreateSubdirectory("squirrel-things-old");
        old.CreationTimeUtc = DateTime.UtcNow.AddHours(-2);
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory",
            ["Queue:Provider"] = "InMemory",
            ["Knowledge:Owner"] = "github:1",
            ["Media:Enabled"] = enabled,
            ["Media:Screen"] = screen,
            ["Media:TempRoot"] = temp.FullName,
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        var registered = builder.Services.Any(s => s.ServiceType == typeof(IPostMediaDownload));
        var download = new Download(_ => new PostMedia(null, []));
        if (registered)
        {
            builder.Services.AddSingleton<IPostMediaDownload>(download);
        }

        builder.Services.AddSingleton<IClaudeCli>(Recognises());
        using var host = builder.Build();
        await host.Services.GetServices<IHostedService>().OfType<WorkFolderCleanup>().Single().StartingAsync(Ct);
        var item = Items.New("a", url: "https://www.instagram.com/reel/Abcde12345/") with { SourceType = SourceTypes.Instagram };
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(item, Ct);
        await host.Services.GetRequiredService<IContentStore>().SaveAsync(item.Id, Artifacts.Text, "A caption.", Ct);

        await host.Services.GetServices<IHandler>().OfType<ThingsStep>().Single().RunAsync(new PipelineContext(item), Ct);

        Assert.Equal(reads, registered);
        old.Refresh();
        Assert.False(old.Exists);
        Assert.Equal(reads ? 1 : 0, download.Folders.Count);
        Assert.DoesNotContain(temp.Info.GetDirectories("squirrel-things-*"), d => d.Name != old.Name);
    }
}
