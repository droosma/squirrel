using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Gets the video or the photos of a post for the readers (docs/pipeline-contract.md "Screen").</summary>
public interface IPostMediaDownload
{
    Task<PostMedia?> DownloadAsync(CaptureItem item, string folder, CancellationToken cancellationToken);
}

/// <summary>The work folders for the video, the photos and the frames of the <c>things</c> step. The step deletes its folder at its end.</summary>
public sealed class PostMediaFolder(IPostMediaDownload download, MediaOptions media)
{
    private const string Prefix = "squirrel-things-";

    public string Create() => MediaAudio.CreateRunFolder(media, Prefix);

    public Task<PostMedia?> DownloadAsync(CaptureItem item, string folder, CancellationToken cancellationToken) =>
        download.DownloadAsync(item, folder, cancellationToken);

    public static void Delete(string folder) => MediaAudio.TryDelete(folder);

    /// <summary>Deletes work folders older than one hour: a killed worker leaves them. Call once at worker start.</summary>
    public static void CleanStale(string tempRoot)
    {
        var root = tempRoot.Length > 0 ? tempRoot : Path.GetTempPath();
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories(Prefix + "*").Where(d => d.CreationTimeUtc < DateTime.UtcNow.AddHours(-1)))
        {
            Delete(folder.FullName);
        }
    }
}

/// <summary>The download of the <c>extract</c> step again: yt-dlp through the loopback proxy (D75), with the smallest video of at least 640 px height.</summary>
public sealed class YtDlpPostMedia(IYtDlpRunner runner, PublicAddressProxy proxy, MediaOptions media) : IPostMediaDownload
{
    private const string Format = "wv*[height>=640]/w[height>=640]/bv*/b";

    private static readonly string[] VideoExtensions = [".mp4", ".webm", ".mkv", ".mov"];
    private static readonly string[] PhotoExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    public async Task<PostMedia?> DownloadAsync(CaptureItem item, string folder, CancellationToken cancellationToken)
    {
        if (Target(item) is not { } target)
        {
            return null;
        }

        var instagram = item.SourceType == SourceTypes.Instagram;
        List<string> arguments =
        [
            "--ignore-config", "--no-config-locations", "--use-extractors", instagram ? "instagram" : "youtube", "-4", "--sleep-requests", "1",
            "--socket-timeout", "20", "--no-warnings", "--no-cache-dir", "--proxy", $"http://127.0.0.1:{proxy.Port}",
            "-o", Path.Combine(folder, "media-%(playlist_index|1)s.%(ext)s"), "--format", Format, "--max-filesize", $"{media.MaxAudioMegabytes}M",
            "--match-filter", $"duration<=?{PictureFrames.MaxSeconds}",
        ];
        // A photo post has no formats: its photos come as the thumbnails of its entries.
        arguments.AddRange(instagram
            ? ["--ignore-no-formats-error", "--write-thumbnail", "--playlist-items", $"1:{PictureFrames.MaxPhotos}"]
            : ["--js-runtimes", "quickjs", "--no-playlist"]);
        arguments.AddRange(["--", target]);

        var mark = proxy.Mark;
        var result = await runner.RunAsync(arguments, media.DownloadTimeout, cancellationToken);
        if (proxy.BlockedSince(mark) is [var blocked, ..])
        {
            throw new InvalidOperationException(blocked);
        }

        var files = Directory.GetFiles(folder, "media-*").Order(StringComparer.Ordinal).ToList();
        var videos = files.Where(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
        var filmed = videos.Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal);
        var photos = files.Where(f => PhotoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && !filmed.Contains(Path.GetFileNameWithoutExtension(f))).ToList();
        if (result.ExitCode != 0 && videos.Count == 0 && photos.Count == 0)
        {
            var line = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"exit code {result.ExitCode}";
            throw new InvalidOperationException($"the download failed: {line}");
        }

        return new PostMedia(videos.FirstOrDefault(), photos);
    }

    /// <summary>The address is rebuilt from the id of the post: the saved URL is never passed on (D75).</summary>
    private static string? Target(CaptureItem item)
    {
        if (item.SourceType == SourceTypes.YouTube)
        {
            return PageAddress.VideoId(item.Url) is { } id ? $"https://www.youtube.com/watch?v={id}" : null;
        }

        return item.SourceType == SourceTypes.Instagram && Uri.TryCreate(item.Url, UriKind.Absolute, out var url) && InstagramReel.PostCode(url) is { } code
            ? $"https://www.instagram.com/p/{code}/"
            : null;
    }
}
