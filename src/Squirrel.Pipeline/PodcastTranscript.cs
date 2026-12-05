using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Extract step for a podcast item (D86). Reads episode.json and writes the transcript as <c>text</c>. Order:
/// a published transcript (VTT, SRT, JSON or text; every download through the fence), else the enclosure audio through <see cref="ITranscriber"/>,
/// else the show notes. The step result records <c>source</c> (<c>published-transcript</c>, <c>whisper</c>, <c>azure-speech</c> or <c>show-notes</c>), the duration and the transcription time.
/// The audio lives in a per-run temp folder that is deleted when the step ends. A transcription timeout is a final failed result.
/// </summary>
public sealed class PodcastTranscript(PodcastHttp http, IAudioConverter converter, ITranscriber transcriber, MediaOptions media) : IHandler
{
    public string Step => PipelineSteps.Extract;

    public string Name => "PodcastTranscript";

    public string Version => "1";

    public string Configuration =>
        $"maxDurationMinutes={media.MaxDurationMinutes}\nmaxAudioMegabytes={media.MaxAudioMegabytes}\ntranscriber={transcriber.Description}";

    public IReadOnlyList<string> Inputs => [Artifacts.EpisodeJson];

    public IReadOnlyList<string> Outputs => [Artifacts.Text];

    public bool CanHandle(CaptureItem item) => item.SourceType == SourceTypes.Podcast;

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var episode = JsonSerializer.Deserialize<PodcastEpisode>(
            context.Get(Artifacts.EpisodeJson) ?? throw new InvalidOperationException("The transcript step needs episode.json."), SquirrelJson.Options)
            ?? throw new InvalidOperationException("episode.json is empty.");
        var result = new JsonObject { ["durationSeconds"] = episode.Duration };
        string? text = null;
        var source = "";
        try
        {
            (text, var type) = await PublishedAsync(episode, cancellationToken);
            if (text is { Length: > 0 })
            {
                (source, result["transcriptType"]) = ("published-transcript", type);
            }
            else if (episode.Duration is { } seconds && (int)Math.Ceiling(seconds / 60.0) is var minutes && minutes > media.MaxDurationMinutes)
            {
                return StepOutcome.Stop(StepStatus.NeedsExtractor, $"podcast-too-long: {minutes} min, limit {media.MaxDurationMinutes}", result);
            }
            else
            {
                var watch = Stopwatch.StartNew();
                var audio = await TranscribeAsync(episode, cancellationToken);
                if (audio.Stop is { } stop)
                {
                    return stop with { Result = result };
                }

                (text, source) = (audio.Text, transcriber is AzureSpeechTranscriber ? "azure-speech" : "whisper");
                result["transcriptionSeconds"] = (int)watch.Elapsed.TotalSeconds;
            }
        }
        catch (BlockedAddressException blocked)
        {
            return StepOutcome.Stop(StepStatus.Failed, blocked.Message, result);
        }

        if (string.IsNullOrWhiteSpace(text) && episode.Notes is { Length: > 0 })
        {
            (text, source) = (episode.Notes, "show-notes");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, "podcast-no-text: no transcript, no usable audio and no show notes.", result);
        }

        context.Text = text;
        result["source"] = source;
        result["textLength"] = text.Length;
        result["contentRef"] = Artifacts.Text;
        result["contentLength"] = text.Length;
        return StepOutcome.Done(result);
    }

    private static readonly string[] Kinds = ["vtt", "srt", "json", "text"];

    /// <summary>The first published transcript that gives text, best format first. A link that fails is skipped.</summary>
    private async Task<(string? Text, string? Type)> PublishedAsync(PodcastEpisode episode, CancellationToken cancellationToken)
    {
        foreach (var (link, kind) in episode.Transcripts.Select(t => (Link: t, Kind: Kind(t.Type))).Where(t => t.Kind is not "html").OrderBy(t => Array.IndexOf(Kinds, t.Kind)))
        {
            var response = await http.GetAsync(new Uri(link.Url), cancellationToken);
            if (response.Body is not { Length: > 0 } body || response.Status is < 200 or > 299)
            {
                continue;
            }

            var raw = System.Text.Encoding.UTF8.GetString(body);
            var text = kind switch
            {
                "vtt" or "srt" => VttParser.ToText(raw),
                "json" => FromJson(raw),
                _ => string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            };
            if (text.Length > 0)
            {
                return (text, kind);
            }
        }

        return (null, null);
    }

    /// <summary>The format of a <c>podcast:transcript</c> type: vtt, srt (also x-subrip), json, html (not used) or text.</summary>
    private static string Kind(string type) => type.ToLowerInvariant() switch
    {
        var t when t.Contains("vtt") => "vtt",
        var t when t.Contains("subrip") || t.Contains("srt") => "srt",
        var t when t.Contains("json") => "json",
        var t when t.Contains("html") => "html",
        _ => "text",
    };

    /// <summary>Podcasting 2.0 JSON: <c>segments[].body</c>. Any other shape gives no text.</summary>
    private static string FromJson(string raw)
    {
        try
        {
            return JsonNode.Parse(raw)?["segments"] is JsonArray segments
                ? string.Join(' ', segments.Select(s => s?["body"]?.GetValue<string>()?.Trim()).Where(b => !string.IsNullOrEmpty(b)))
                : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private async Task<(string? Text, StepOutcome? Stop)> TranscribeAsync(PodcastEpisode episode, CancellationToken cancellationToken)
    {
        var folder = CreateRunFolder();
        try
        {
            var path = Path.Combine(folder, "audio");
            var (status, tooLarge) = await http.DownloadAsync(new Uri(episode.EnclosureUrl), path, media.MaxAudioMegabytes * 1024L * 1024L, media.DownloadTimeout, cancellationToken);
            if (tooLarge)
            {
                return (null, StepOutcome.Stop(StepStatus.NeedsExtractor, $"podcast-too-large: the audio is over {media.MaxAudioMegabytes} MB"));
            }

            if (status is < 200 or > 299)
            {
                return (null, null);
            }

            var wav = Path.Combine(folder, "audio.wav");
            await converter.ToWavAsync(path, wav, media.ConvertTimeout, cancellationToken);
            File.Delete(path);
            try
            {
                var timeout = TimeSpan.FromSeconds(Math.Max(60, (episode.Duration ?? media.MaxDurationMinutes * 60) * media.TranscriptionTimeoutFactor));
                return (await transcriber.TranscribeAsync(wav, timeout, cancellationToken), null);
            }
            catch (TimeoutException ex)
            {
                return (null, StepOutcome.Stop(StepStatus.Failed, $"transcription-timeout: {ex.Message}"));
            }
            catch (TranscriptionLimitException ex)
            {
                return (null, StepOutcome.Stop(StepStatus.NeedsExtractor, $"transcription-limit: {ex.Message}"));
            }
            catch (TranscriptionException ex)
            {
                return (null, StepOutcome.Stop(StepStatus.Failed, $"transcription-failed: {ex.Message}"));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // YouTubeTranscript.CleanStale removes the folder at the next worker start.
            }
        }
    }

    /// <summary>A private folder under <c>Media:TempRoot</c>. The prefix is the one that <see cref="YouTubeTranscript.CleanStale"/> removes.</summary>
    private string CreateRunFolder()
    {
        var root = media.TempRoot.Length > 0 ? media.TempRoot : Path.GetTempPath();
        var folder = Path.Combine(root, "squirrel-yt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ChildUser.Share(folder, ChildUser.Media);
        return folder;
    }
}
