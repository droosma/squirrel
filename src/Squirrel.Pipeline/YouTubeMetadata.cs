using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Media settings (configuration section Media, D84): download, transcription, limits and paths shared by every audio source.</summary>
public sealed class MediaOptions
{
    /// <summary>Register the media handlers (D71 note). Off until #296 turns it on.</summary>
    public bool Enabled { get; set; }

    /// <summary>The yt-dlp binary (D74).</summary>
    public string YtDlpPath { get; set; } = "yt-dlp";

    /// <summary>A longer video without captions is not processed (needs-extractor, youtube-too-long).</summary>
    public int MaxDurationMinutes { get; set; } = 90;

    public TimeSpan MetadataTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan ConvertTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The transcription timeout is this factor times the audio duration (D76).</summary>
    public double TranscriptionTimeoutFactor { get; set; } = 2;

    public int MaxAudioMegabytes { get; set; } = 200;

    /// <summary>The parent of the per-run temp folders. Empty: the system temp folder. The guest uses /var/lib/squirrel-worker/tmp.</summary>
    public string TempRoot { get; set; } = "";

    public string FfmpegPath { get; set; } = "ffmpeg";

    public string WhisperPath { get; set; } = "whisper-cli";

    public string WhisperModelPath { get; set; } = "";

    /// <summary>The whisper.cpp language: a code such as <c>en</c>, or <c>auto</c>.</summary>
    public string WhisperLanguage { get; set; } = "auto";

    /// <summary><c>whisper</c> (default, D73) or <c>azure-speech</c> (D85).</summary>
    public string Transcriber { get; set; } = "whisper";

    public AzureSpeechOptions AzureSpeech { get; set; } = new();
}

/// <summary>YouTube-only settings (configuration section YouTube).</summary>
public sealed class YouTubeOptions
{
    /// <summary><c>manual-then-auto</c> (default), <c>manual</c> or <c>off</c> (D72).</summary>
    public string Captions { get; set; } = "manual-then-auto";

    /// <summary>The caption language (yt-dlp --sub-langs <c>&lt;value&gt;.*</c>). No caption in this language: audio transcription.</summary>
    public string CaptionLanguage { get; set; } = "en";
}

/// <summary>
/// Fetch step for a youtube item (D71, D75): yt-dlp --dump-single-json, no download, through the loopback proxy.
/// The URL comes from the video id, never from the saved URL. Writes video.json (with the description) and title.
/// Live or upcoming: needs-extractor (youtube-live). Longer than the limit and no captions: needs-extractor (youtube-too-long).
/// A YouTube answer yt-dlp cannot use: needs-extractor (youtube-extractor-failed). The proxy refused a host: failed (blocked-address).
/// A timeout or a network error throws, so the worker retries later.
/// </summary>
public sealed partial class YouTubeMetadata(IYtDlpRunner runner, PublicAddressProxy proxy, MediaOptions options) : IHandler
{
    /// <summary>Raise when the fixed yt-dlp flags change, so the config hash changes.</summary>
    private const string FlagsVersion = "1";

    private const int MaxDescriptionLength = 5000;

    public string Step => PipelineSteps.Fetch;

    public string Name => "YouTubeMetadata";

    public string Version => "2";

    public string Configuration => $"flags={FlagsVersion}\nmaxDurationMinutes={options.MaxDurationMinutes}\ndescriptionCut={MaxDescriptionLength}";

    public IReadOnlyList<string> Outputs => [Artifacts.VideoJson, Artifacts.Title];

    public bool CanHandle(CaptureItem item) => item.SourceType == SourceTypes.YouTube && VideoId(item.Url) is not null;

    /// <summary>The video id of a youtube.com or youtu.be URL (watch, shorts, embed, live, v, youtu.be), or null when there is none or it is not 11 allowed characters.</summary>
    public static string? VideoId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? id;
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            id = segments.FirstOrDefault();
        }
        else if (segments is [("shorts" or "embed" or "live" or "v"), var next, ..])
        {
            id = next;
        }
        else
        {
            id = System.Web.HttpUtility.ParseQueryString(uri.Query)["v"];
        }

        return id is not null && IdPattern().IsMatch(id) ? id : null;
    }

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        if (VideoId(context.Item.Url) is not { } id)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, "youtube-extractor-failed: the URL has no valid video id.");
        }

        var mark = proxy.Mark;
        var result = await runner.RunAsync(
            [
                "--ignore-config", "--no-config-locations", "--use-extractors", "youtube", "--js-runtimes", "quickjs", "-4", "--no-playlist",
                "--sleep-requests", "1", "--socket-timeout", "20", "--no-warnings", "--no-cache-dir", "--skip-download", "--dump-single-json",
                "--proxy", $"http://127.0.0.1:{proxy.Port}", "--", $"https://www.youtube.com/watch?v={id}",
            ],
            options.MetadataTimeout, cancellationToken);

        if (proxy.BlockedSince(mark) is [var blocked, ..])
        {
            return StepOutcome.Stop(StepStatus.Failed, blocked);
        }

        if (result.ExitCode != 0)
        {
            var firstLine = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"exit code {result.ExitCode}";
            if (NetworkError().IsMatch(result.Stderr))
            {
                throw new HttpRequestException($"yt-dlp network error: {firstLine}");
            }

            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"youtube-extractor-failed: {firstLine}");
        }

        JsonNode? json;
        try
        {
            json = JsonNode.Parse(result.Stdout);
        }
        catch (JsonException)
        {
            json = null;
        }

        if (json is not JsonObject info || info["id"]?.GetValue<string>() != id || info["title"]?.GetValue<string>() is not { Length: > 0 } title)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, "youtube-extractor-failed: yt-dlp gave no usable metadata.");
        }

        var isLive = info["is_live"]?.GetValue<bool>() == true || info["live_status"]?.GetValue<string>() is "is_live" or "is_upcoming";
        var duration = info["duration"] is { } d ? (int)Math.Round(d.GetValue<double>()) : 0;
        var captions = new[] { "subtitles", "automatic_captions" }
            .SelectMany(key => info[key] is JsonObject languages ? languages.Select(l => l.Key) : [])
            .Distinct().Order().ToArray();
        var version = await runner.VersionAsync(cancellationToken);
        var stepResult = new JsonObject { ["videoId"] = id, ["durationSeconds"] = duration, ["isLive"] = isLive, ["ytDlpVersion"] = version };

        if (isLive)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, "youtube-live: the video is live or upcoming.", stepResult);
        }

        var minutes = (int)Math.Ceiling(duration / 60.0);
        if (minutes > options.MaxDurationMinutes && captions.Length == 0)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"youtube-too-long: {minutes} min, limit {options.MaxDurationMinutes}", stepResult);
        }

        context.Set(Artifacts.VideoJson, JsonSerializer.Serialize(new
        {
            id,
            title,
            uploader = info["uploader"]?.GetValue<string>() ?? "",
            duration,
            captionLanguages = captions,
            isLive,
            description = CaptureValidator.Truncate(info["description"]?.GetValue<string>() ?? "", MaxDescriptionLength),
        }, SquirrelJson.Options));
        context.Title = title;
        return StepOutcome.Done(stepResult);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"urlopen error|timed out|Temporary failure|Connection (reset|refused)|Network is unreachable|HTTP Error 5\d\d|Name or service not known", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex NetworkError();
}
