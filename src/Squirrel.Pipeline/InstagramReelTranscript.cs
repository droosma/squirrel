using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Extract for an Instagram reel when Media is enabled (D95). Runs <see cref="InstagramCaptionExtract"/>, then downloads the audio
/// with yt-dlp and adds the transcript to <c>text</c> after the caption. Any audio problem keeps the caption-only result
/// and records the reason in <c>audioError</c>: the item does not fail. Only a network error throws, so the worker retries.
/// </summary>
public sealed class InstagramReelTranscript(InstagramCaptionExtract caption, IYtDlpRunner runner, PublicAddressProxy proxy, IAudioConverter converter, ITranscriber transcriber, MediaOptions media) : IHandler
{
    /// <summary>The longest reel that Instagram offers. It sets the audio filter and the transcription timeout.</summary>
    internal const int MaxSeconds = 180;

    private const string FolderPrefix = "squirrel-ig-";
    private const string FlagsVersion = "2";

    public string Step => PipelineSteps.Extract;

    public string Name => "InstagramReelTranscript";

    public string Version => "2";

    public string Configuration => $"{caption.Configuration}\nflags={FlagsVersion}\nmaxAudioMegabytes={media.MaxAudioMegabytes}\ntranscriber={transcriber.Description}";

    public IReadOnlyList<string> Inputs => caption.Inputs;

    public IReadOnlyList<string> Outputs => caption.Outputs;

    public bool CanHandle(CaptureItem item) => QueueLanes.IsReel(item.SourceType, item.Url);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var outcome = await caption.RunAsync(context, cancellationToken);
        // A thin caption (account known, caption short) still gets a transcript; the result then holds the caption.
        var thin = outcome.Status == StepStatus.NeedsExtractor && outcome.Result?["caption"] is JsonValue;
        if ((outcome.Status != StepStatus.Done && !thin) || outcome.Result is null)
        {
            return outcome;
        }

        var result = outcome.Result;
        var page = context.Page ?? throw new InvalidOperationException("The extract step needs a fetched page.");
        // The saved URL is never passed on: the path is rebuilt from the shortcode (D75).
        if (ReelShortcode(page.FinalUrl) is not { } code)
        {
            if (thin)
            {
                outcome.Result.Remove("caption");
                return outcome;
            }

            outcome.Result["audioError"] = "instagram-extractor-failed: no reel shortcode in the URL.";
            return outcome;
        }

        var folder = MediaAudio.CreateRunFolder(media, FolderPrefix);
        try
        {
            var mark = proxy.Mark;
            var (text, error) = await TranscribeAsync(code, folder, cancellationToken);
            if (proxy.BlockedSince(mark) is [var blocked, ..])
            {
                error = blocked;
            }

            if (thin)
            {
                var thinCaption = result["caption"]!.GetValue<string>();
                result.Remove("caption");
                if (string.IsNullOrWhiteSpace(text) || error is not null)
                {
                    return outcome;
                }

                var author = result["author"]!.GetValue<string>();
                context.Title = $"{author}: {CaptureValidator.Truncate(thinCaption.Length > 0 ? thinCaption : "reel", 80)}";
                context.Text = $"Instagram reel by {author}\n\n{thinCaption}";
                result["title"] = context.Title;
                result["contentRef"] = Artifacts.Text;
                outcome = StepOutcome.Done(result);
            }

            if (!string.IsNullOrWhiteSpace(text) && error is null)
            {
                var full = $"{context.Text}\n\nTranscript:\n{text}";
                context.Text = full;
                result["transcriber"] = transcriber.Description;
                result["transcriptLength"] = text.Length;
                result["textLength"] = full.Length;
                result["contentLength"] = full.Length;
            }
            else
            {
                result["audioError"] = error ?? "instagram-extractor-failed: the transcript is empty.";
            }

            return outcome;
        }
        finally
        {
            MediaAudio.TryDelete(folder);
        }
    }

    private static string? ReelShortcode(Uri url)
    {
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(parts, p => p is "reel" or "reels");
        return i >= 0 && i + 1 < parts.Length && parts[i + 1].Length is >= 5 and <= 20 && parts[i + 1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? parts[i + 1] : null;
    }

    private async Task<(string? Text, string? Error)> TranscribeAsync(string code, string folder, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(
        [
            "--ignore-config", "--no-config-locations", "--use-extractors", "instagram", "-4", "--no-playlist", "--sleep-requests", "1",
            "--socket-timeout", "20", "--no-warnings", "--no-cache-dir", "--proxy", $"http://127.0.0.1:{proxy.Port}",
            "-o", Path.Combine(folder, "media.%(ext)s"), "--format", "bestaudio/worst", "--max-filesize", $"{media.MaxAudioMegabytes}M",
            "--match-filter", $"duration<=?{MaxSeconds}", "--", $"https://www.instagram.com/reel/{code}/",
        ], media.DownloadTimeout, cancellationToken);
        if (result.ExitCode != 0 && YouTubeMetadata.NetworkError().IsMatch(result.Stderr))
        {
            throw new HttpRequestException($"yt-dlp network error: {result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()}");
        }

        var audio = Directory.GetFiles(folder, "media.*").FirstOrDefault();
        if (result.ExitCode != 0 || audio is null)
        {
            if (result.ExitCode == 0 && (result.Stdout + result.Stderr).Contains("does not pass filter", StringComparison.Ordinal))
            {
                return (null, $"instagram-extractor-failed: over {MaxSeconds} s");
            }

            var line = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"exit code {result.ExitCode}";
            return (null, $"instagram-extractor-failed: {(result.ExitCode != 0 ? line : "no audio file")}");
        }

        var (text, stop, _) = await MediaAudio.TranscribeAsync(converter, transcriber, media, audio, folder, MaxSeconds, new JsonObject(), cancellationToken);
        return (text, stop?.Error);
    }
}
