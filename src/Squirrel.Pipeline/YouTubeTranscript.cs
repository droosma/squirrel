using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Extract step for a youtube item (D72, D76). Reads video.json and writes the transcript as <c>text</c>.
/// Order: manual captions, then auto captions (<c>YouTube:Captions</c>), then audio download, ffmpeg to 16 kHz mono WAV and <see cref="ITranscriber"/>.
/// The audio lives in a per-run temp folder that is deleted when the step ends, also on failure and cancel.
/// Over the duration limit without usable captions: needs-extractor (youtube-too-long). A transcription timeout is a final failed result.
/// A download timeout or a network error throws, so the worker retries later. The proxy refusing a host gives failed (blocked-address).
/// </summary>
public sealed class YouTubeTranscript(IYtDlpRunner runner, PublicAddressProxy proxy, IAudioConverter converter, ITranscriber transcriber, MediaOptions media, YouTubeOptions options) : IHandler
{
    private const string FolderPrefix = "squirrel-yt-";

    /// <summary>Raise when the fixed yt-dlp flags change, so the config hash changes.</summary>
    private const string FlagsVersion = "1";

    public string Step => PipelineSteps.Extract;

    public string Name => "YouTubeTranscript";

    public string Version => "1";

    public string Configuration =>
        $"flags={FlagsVersion}\ncaptions={options.Captions}\ncaptionLanguage={options.CaptionLanguage}\nmaxDurationMinutes={media.MaxDurationMinutes}\nmaxAudioMegabytes={media.MaxAudioMegabytes}\ntranscriber={transcriber.Description}";

    public IReadOnlyList<string> Inputs => [Artifacts.VideoJson];

    public IReadOnlyList<string> Outputs => [Artifacts.Text];

    public bool CanHandle(CaptureItem item) => item.SourceType == SourceTypes.YouTube && YouTubeMetadata.VideoId(item.Url) is not null;

    /// <summary>Deletes run folders older than one hour: a killed worker leaves them (D76). Call once at worker start.</summary>
    public static void CleanStale(string tempRoot)
    {
        var root = tempRoot.Length > 0 ? tempRoot : Path.GetTempPath();
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories(FolderPrefix + "*").Where(d => d.CreationTimeUtc < DateTime.UtcNow.AddHours(-1)))
        {
            TryDelete(folder.FullName);
        }
    }

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var video = JsonNode.Parse(context.Get(Artifacts.VideoJson) ?? throw new InvalidOperationException("The transcript step needs video.json.")) as JsonObject
            ?? throw new InvalidOperationException("video.json is not a JSON object.");
        if (YouTubeMetadata.VideoId($"https://www.youtube.com/watch?v={video["id"]?.GetValue<string>()}") is not { } id)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, "youtube-extractor-failed: video.json has no valid video id.");
        }

        var duration = video["duration"]?.GetValue<int>() ?? 0;
        var hasCaptions = video["captionLanguages"] is JsonArray { Count: > 0 };
        var folder = CreateRunFolder(media);
        try
        {
            var mark = proxy.Mark;
            string? text = null;
            var source = "";
            TimeSpan? elapsed = null;
            if (hasCaptions && options.Captions != "off")
            {
                foreach (var (kind, flag) in new[] { ("captions-manual", "--write-subs"), ("captions-auto", "--write-auto-subs") })
                {
                    if (kind == "captions-auto" && options.Captions == "manual")
                    {
                        break;
                    }

                    text = await ReadCaptionsAsync(id, folder, flag, cancellationToken);
                    if (proxy.BlockedSince(mark) is [var blockedCaption, ..])
                    {
                        return StepOutcome.Stop(StepStatus.Failed, blockedCaption);
                    }

                    if (text is { Length: > 0 })
                    {
                        source = kind;
                        break;
                    }
                }
            }

            if (text is not { Length: > 0 })
            {
                var minutes = (int)Math.Ceiling(duration / 60.0);
                if (minutes > media.MaxDurationMinutes)
                {
                    return StepOutcome.Stop(StepStatus.NeedsExtractor, $"youtube-too-long: {minutes} min, limit {media.MaxDurationMinutes}", Result(duration));
                }

                var outcome = await TranscribeAudioAsync(id, folder, duration, cancellationToken);
                if (proxy.BlockedSince(mark) is [var blocked, ..])
                {
                    return StepOutcome.Stop(StepStatus.Failed, blocked);
                }

                if (outcome.Stop is { } stop)
                {
                    return stop;
                }

                (text, source, elapsed) = (outcome.Text, transcriber is AzureSpeechTranscriber ? "azure-speech" : "whisper", outcome.Elapsed);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return StepOutcome.Stop(StepStatus.NeedsExtractor, "youtube-extractor-failed: the transcript is empty.", Result(duration));
            }

            context.Text = text;
            var result = Result(duration);
            result["source"] = source;
            if (elapsed is { } took)
            {
                result["transcriber"] = transcriber.Description;
                result["audioSeconds"] = duration;
                result["elapsedSeconds"] = (int)took.TotalSeconds;
            }

            result["ytDlpVersion"] = await runner.VersionAsync(cancellationToken);
            result["textLength"] = text.Length;
            result["contentRef"] = Artifacts.Text;
            result["contentLength"] = text.Length;
            return StepOutcome.Done(result);
        }
        finally
        {
            TryDelete(folder);
        }
    }

    private static JsonObject Result(int duration) => new() { ["durationSeconds"] = duration };

    internal static string CreateRunFolder(MediaOptions media)
    {
        var root = media.TempRoot.Length > 0 ? media.TempRoot : Path.GetTempPath();
        var folder = Path.Combine(root, FolderPrefix + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ChildUser.Share(folder, ChildUser.Media);
        }

        return folder;
    }

    internal static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file can stay locked for a moment. CleanStale removes the folder at the next worker start.
        }
    }

    private IEnumerable<string> BaseArguments(string folder) =>
    [
        "--ignore-config", "--no-config-locations", "--use-extractors", "youtube", "--js-runtimes", "quickjs", "-4", "--no-playlist",
        "--sleep-requests", "1", "--socket-timeout", "20", "--no-warnings", "--no-cache-dir", "--proxy", $"http://127.0.0.1:{proxy.Port}",
        "-o", Path.Combine(folder, "media.%(ext)s"),
    ];

    private async Task<YtDlpResult> RunYtDlpAsync(string folder, IEnumerable<string> extra, string id, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync([.. BaseArguments(folder), .. extra, "--", $"https://www.youtube.com/watch?v={id}"], timeout, cancellationToken);
        if (result.ExitCode != 0 && YouTubeMetadata.NetworkError().IsMatch(result.Stderr))
        {
            throw new HttpRequestException($"yt-dlp network error: {FirstLine(result)}");
        }

        return result;
    }

    private static string FirstLine(YtDlpResult result) =>
        result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"exit code {result.ExitCode}";

    /// <summary>The caption text, or null when yt-dlp wrote no caption file in the language. A yt-dlp failure that is not a network error means no captions.</summary>
    private async Task<string?> ReadCaptionsAsync(string id, string folder, string flag, CancellationToken cancellationToken)
    {
        await RunYtDlpAsync(
            folder, ["--skip-download", flag, "--sub-langs", $"{options.CaptionLanguage}.*", "--sub-format", "vtt"], id, media.MetadataTimeout, cancellationToken);
        var files = Directory.GetFiles(folder, "*.vtt").Order().ToList();
        try
        {
            return files.Count == 0 ? null : VttParser.ToText(await File.ReadAllTextAsync(files[0], cancellationToken));
        }
        finally
        {
            files.ForEach(File.Delete);
        }
    }

    private async Task<(string? Text, StepOutcome? Stop, TimeSpan Elapsed)> TranscribeAudioAsync(string id, string folder, int duration, CancellationToken cancellationToken)
    {
        var download = await RunYtDlpAsync(
            folder, ["--format", "bestaudio", "--max-filesize", $"{media.MaxAudioMegabytes}M"], id, media.DownloadTimeout, cancellationToken);
        var audio = Directory.GetFiles(folder, "media.*").FirstOrDefault();
        if (download.ExitCode != 0 || audio is null)
        {
            var reason = download.ExitCode != 0 ? FirstLine(download) : $"no audio file (the audio may be over {media.MaxAudioMegabytes} MB)";
            return (null, StepOutcome.Stop(StepStatus.NeedsExtractor, $"youtube-extractor-failed: {reason}", Result(duration)), TimeSpan.Zero);
        }

        var wav = Path.Combine(folder, "audio.wav");
        await converter.ToWavAsync(audio, wav, media.ConvertTimeout, cancellationToken);
        File.Delete(audio);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return (await transcriber.TranscribeAsync(wav, TimeSpan.FromSeconds(Math.Max(60, duration * media.TranscriptionTimeoutFactor)), cancellationToken), null, watch.Elapsed);
        }
        catch (TimeoutException ex)
        {
            return (null, StepOutcome.Stop(StepStatus.Failed, $"transcription-timeout: {ex.Message}", Result(duration)), watch.Elapsed);
        }
        catch (TranscriptionLimitException ex)
        {
            return (null, StepOutcome.Stop(StepStatus.NeedsExtractor, $"transcription-limit: {ex.Message}", Result(duration)), watch.Elapsed);
        }
        catch (TranscriptionException ex)
        {
            return (null, StepOutcome.Stop(StepStatus.Failed, $"transcription-failed: {ex.Message}", Result(duration)), watch.Elapsed);
        }
    }
}
