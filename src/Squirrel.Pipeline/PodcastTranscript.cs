using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Extract step for a podcast item (D85). Reads episode.json and writes the transcript as <c>text</c>. Order:
/// a published transcript (VTT, SRT, JSON or text; every download through the fence), else the enclosure audio through <see cref="ITranscriber"/>,
/// else the show notes. The step result records <c>source</c> (<c>published-transcript</c>, <c>whisper</c> or <c>show-notes</c>), the duration and the transcription time.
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

                (text, source) = (audio.Text, "whisper");
                result["transcriptionSeconds"] = (int)watch.Elapsed.TotalSeconds;
            }
        }
        catch (TimeoutException ex) when (ex.Message.StartsWith("transcription", StringComparison.Ordinal))
        {
            return StepOutcome.Stop(StepStatus.Failed, $"transcription-timeout: {ex.Message}", result);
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

    /// <summary>The first published transcript that gives text, best format first. A link that fails is skipped.</summary>
    private async Task<(string? Text, string? Type)> PublishedAsync(PodcastEpisode episode, CancellationToken cancellationToken)
    {
        foreach (var link in episode.Transcripts.OrderBy(t => Rank(t.Type)))
        {
            var response = await http.GetAsync(new Uri(link.Url), cancellationToken);
            if (response.Body is not { Length: > 0 } body || response.Status is < 200 or > 299)
            {
                continue;
            }

            var raw = System.Text.Encoding.UTF8.GetString(body);
            var kind = Kind(link.Type, response.MediaType, raw);
            var text = kind switch
            {
                "vtt" or "srt" => VttParser.ToText(raw),
                "json" => FromJson(raw),
                "html" => "",
                _ => string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            };
            if (text.Length > 0)
            {
                return (text, kind);
            }
        }

        return (null, null);
    }

    private static int Rank(string type) => Kind(type, "", "") switch { "vtt" => 0, "srt" => 1, "json" => 2, "text" => 3, _ => 4 };

    private static string Kind(string type, string mediaType, string raw)
    {
        var t = (type.Length > 0 ? type : mediaType).ToLowerInvariant();
        return t switch
        {
            _ when t.Contains("vtt") => "vtt",
            _ when t.Contains("subrip") || t.Contains("srt") => "srt",
            _ when t.Contains("json") => "json",
            _ when t.Contains("html") => "html",
            _ when raw.StartsWith("WEBVTT", StringComparison.Ordinal) => "vtt",
            _ => "text",
        };
    }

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
        var folder = YouTubeTranscript.CreateRunFolder(media);
        try
        {
            var path = Path.Combine(folder, "audio" + Extension(episode.EnclosureUrl));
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
                throw new TimeoutException("transcription: " + ex.Message, ex);
            }
        }
        finally
        {
            YouTubeTranscript.TryDelete(folder);
        }
    }

    private static string Extension(string url)
    {
        var ext = Path.GetExtension(new Uri(url).AbsolutePath);
        return ext.Length is > 1 and <= 5 ? ext : ".audio";
    }
}
