using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The run folder, the WAV conversion and the transcription that every media handler shares (D76).</summary>
internal static class MediaAudio
{
    public static string CreateRunFolder(MediaOptions media, string prefix)
    {
        var root = media.TempRoot.Length > 0 ? media.TempRoot : Path.GetTempPath();
        var folder = Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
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

    public static void TryDelete(string folder)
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

    /// <summary>Converts the downloaded audio to WAV and transcribes it. A failure is a stop outcome that carries <paramref name="result"/>.</summary>
    public static async Task<(string? Text, StepOutcome? Stop, TimeSpan Elapsed)> TranscribeAsync(
        IAudioConverter converter, ITranscriber transcriber, MediaOptions media, string audio, string folder, int duration, JsonObject result, CancellationToken cancellationToken)
    {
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
            return (null, StepOutcome.Stop(StepStatus.Failed, $"transcription-timeout: {ex.Message}", result), watch.Elapsed);
        }
        catch (TranscriptionLimitException ex)
        {
            return (null, StepOutcome.Stop(StepStatus.NeedsExtractor, $"transcription-limit: {ex.Message}", result), watch.Elapsed);
        }
        catch (TranscriptionException ex)
        {
            return (null, StepOutcome.Stop(StepStatus.Failed, $"transcription-failed: {ex.Message}", result), watch.Elapsed);
        }
    }
}
