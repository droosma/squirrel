using System.Globalization;
using System.Text.RegularExpressions;

namespace Squirrel.Pipeline;

/// <summary>The pictures that the <c>screen</c> reader sends, made with ffmpeg (docs/pipeline-contract.md "Screen"). All files stay in the work folder of the step.</summary>
public sealed partial class PictureFrames(string ffmpegPath)
{
    public const int MaxSeconds = 180;
    public const int MaxFrames = 36;
    public const int FramesPerSheet = 9;
    public const int FrameWidth = 400;
    public const int MaxPhotos = 10;
    public const int MaxPhotoSize = 1000;

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    /// <summary>The contact sheets of the video in the order of time; empty when the video is longer than <see cref="MaxSeconds"/>.</summary>
    public async Task<(IReadOnlyList<string> Sheets, int Seconds)> SheetsAsync(string video, string folder, CancellationToken cancellationToken)
    {
        var probe = await ChildProcess.RunAsync(
            ffmpegPath, ["-nostdin", "-hide_banner", "-protocol_whitelist", "file", "-i", video], folder, Timeout, cancellationToken);
        if (Duration().Match(probe.Stderr) is not { Success: true } match)
        {
            throw new InvalidOperationException($"ffmpeg gave no duration of the video: {probe.Stderr.Trim()}");
        }

        var seconds = TimeSpan.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture).TotalSeconds;
        if (seconds > MaxSeconds + 1)
        {
            return ([], (int)seconds);
        }

        await RunAsync(folder, cancellationToken,
            "-protocol_whitelist", "file", "-i", video, "-an",
            "-vf", $"select='isnan(prev_selected_t)+gte(t-prev_selected_t,2)+gt(scene,0.3)*gte(t-prev_selected_t,0.5)',scale={FrameWidth}:-2",
            "-fps_mode", "vfr", "-q:v", "3", Path.Combine(folder, "frame-%05d.jpg"));
        var frames = Directory.GetFiles(folder, "frame-*.jpg").Order(StringComparer.Ordinal).ToList();
        var count = Math.Min(frames.Count, MaxFrames);
        if (count == 0)
        {
            return ([], (int)seconds);
        }

        for (var i = 0; i < count; i++)
        {
            var at = count == 1 ? 0 : (int)Math.Round(i * (frames.Count - 1) / (double)(count - 1));
            File.Move(frames[at], Path.Combine(folder, $"pick-{i:00}.jpg"), overwrite: true);
        }

        await RunAsync(folder, cancellationToken,
            "-framerate", "1", "-start_number", "0", "-i", Path.Combine(folder, "pick-%02d.jpg"),
            "-vf", $"tile=3x{FramesPerSheet / 3}", "-fps_mode", "vfr", "-q:v", "3", Path.Combine(folder, "sheet-%02d.jpg"));
        return (Directory.GetFiles(folder, "sheet-*.jpg").Order(StringComparer.Ordinal).ToList(), (int)seconds);
    }

    /// <summary>The first <see cref="MaxPhotos"/> photos, each at most <see cref="MaxPhotoSize"/> px wide and high.</summary>
    public async Task<IReadOnlyList<string>> PhotosAsync(IReadOnlyList<string> photos, string folder, CancellationToken cancellationToken)
    {
        var pictures = new List<string>();
        foreach (var photo in photos.Take(MaxPhotos))
        {
            var picture = Path.Combine(folder, $"photo-{pictures.Count:00}.jpg");
            await RunAsync(folder, cancellationToken,
                "-protocol_whitelist", "file", "-i", photo, "-frames:v", "1",
                "-vf", $"scale=w='min({MaxPhotoSize},iw)':h='min({MaxPhotoSize},ih)':force_original_aspect_ratio=decrease", "-q:v", "3", picture);
            pictures.Add(picture);
        }

        return pictures;
    }

    private async Task RunAsync(string folder, CancellationToken cancellationToken, params string[] arguments)
    {
        var result = await ChildProcess.RunAsync(
            ffmpegPath, ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", .. arguments], folder, Timeout, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg failed with exit code {result.ExitCode}: {result.Stderr.Trim()}");
        }
    }

    [GeneratedRegex(@"Duration: (\d+:\d\d:\d\d(\.\d+)?)")]
    private static partial Regex Duration();
}
