using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public sealed class PostMediaDownloadTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("squirrel-media-");
    private readonly PublicAddressProxy proxy = new(SafeConnect.For(new FetchOptions()));

    public void Dispose()
    {
        proxy.Dispose();
        folder.Delete(recursive: true);
    }

    private sealed class Runner(YtDlpResult result, params string[] files) : IYtDlpRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<YtDlpResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add(arguments);
            var output = arguments[arguments.ToList().IndexOf("-o") + 1];
            foreach (var file in files)
            {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(output)!, file), "x");
            }

            return Task.FromResult(result);
        }

        public Task<string> VersionAsync(CancellationToken cancellationToken) => Task.FromResult("test");
    }

    private Task<PostMedia?> DownloadAsync(Runner runner, string url, string sourceType) =>
        new YtDlpPostMedia(runner, proxy, new MediaOptions()).DownloadAsync(Items.New("a", url: url) with { SourceType = sourceType }, folder.FullName, CancellationToken.None);

    private static string After(IReadOnlyList<string> arguments, string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];

    [Theory]
    [InlineData("https://www.instagram.com/reels/Abcde12345/?igsh=x")]
    [InlineData("https://www.instagram.com/p/Abcde12345/")]
    public async Task A_reel_gives_its_smallest_video_of_640_px_through_the_proxy(string url)
    {
        var runner = new Runner(new YtDlpResult(0, "", ""), "media-1.mp4", "media-1.jpg");

        var media = await DownloadAsync(runner, url, SourceTypes.Instagram);

        Assert.Equal("media-1.mp4", Path.GetFileName(media!.VideoPath));
        Assert.Empty(media.PhotoPaths);
        var arguments = Assert.Single(runner.Calls);
        Assert.Equal("https://www.instagram.com/p/Abcde12345/", arguments[^1]);
        Assert.Equal("wv*[height>=640]/w[height>=640]/bv*/b", After(arguments, "--format"));
        Assert.Equal("duration<=?180 & !is_live", After(arguments, "--match-filter"));
        Assert.Equal("1:10", After(arguments, "--playlist-items"));
        Assert.Equal($"http://127.0.0.1:{proxy.Port}", After(arguments, "--proxy"));
    }

    [Fact]
    public async Task A_photo_post_gives_its_photos()
    {
        var media = await DownloadAsync(new Runner(new YtDlpResult(0, "", ""), "media-2.jpg", "media-1.webp", "media-3.mp4", "media-3.jpg"),
            "https://www.instagram.com/p/Abcde12345/", SourceTypes.Instagram);

        Assert.Equal(["media-1.webp", "media-2.jpg"], media!.PhotoPaths.Select(Path.GetFileName));
        Assert.Equal("media-3.mp4", Path.GetFileName(media.VideoPath));
    }

    [Fact]
    public async Task A_carousel_with_two_videos_gives_the_first_video_and_the_cover_of_the_second()
    {
        var media = await DownloadAsync(new Runner(new YtDlpResult(0, "", ""), "media-1.mp4", "media-1.jpg", "media-2.mp4", "media-2.jpg"),
            "https://www.instagram.com/p/Abcde12345/", SourceTypes.Instagram);

        Assert.Equal("media-1.mp4", Path.GetFileName(media!.VideoPath));
        Assert.Equal(["media-2.jpg"], media.PhotoPaths.Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_youtube_video_is_asked_by_its_id()
    {
        var runner = new Runner(new YtDlpResult(0, "", ""));

        var media = await DownloadAsync(runner, "https://youtu.be/dQw4w9WgXcQ?si=x", SourceTypes.YouTube);

        Assert.Null(media!.VideoPath);
        var arguments = Assert.Single(runner.Calls);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", arguments[^1]);
        Assert.DoesNotContain("--write-thumbnail", arguments);
    }

    [Fact]
    public async Task An_address_without_a_post_gives_no_media_and_no_request()
    {
        var runner = new Runner(new YtDlpResult(0, "", ""));

        Assert.Null(await DownloadAsync(runner, "https://www.instagram.com/someone/", SourceTypes.Instagram));
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task A_failed_download_says_why()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(
            new Runner(new YtDlpResult(1, "", "ERROR: login required\nmore")), "https://www.instagram.com/reel/Abcde12345/", SourceTypes.Instagram));

        Assert.Equal("the download failed: ERROR: login required", error.Message);
    }

    [Fact]
    public async Task A_failed_video_download_is_an_error_also_when_its_thumbnail_is_there()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(
            new Runner(new YtDlpResult(1, "", "ERROR: HTTP Error 403: Forbidden"), "media-1.jpg"), "https://www.instagram.com/reel/Abcde12345/", SourceTypes.Instagram));

        Assert.Equal("the download failed: ERROR: HTTP Error 403: Forbidden", error.Message);
    }
}
