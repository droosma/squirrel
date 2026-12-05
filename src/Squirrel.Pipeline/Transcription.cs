namespace Squirrel.Pipeline;

/// <summary>Speech to text (D73): a WAV file in, text out. A fake replaces it in tests.</summary>
public interface ITranscriber
{
    /// <summary>Names the engine and model. It goes into the config hash.</summary>
    string Description { get; }

    /// <summary>Throws <see cref="TimeoutException"/> when it takes longer than <paramref name="timeout"/>.</summary>
    Task<string> TranscribeAsync(string wavPath, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Converts a downloaded audio file to 16 kHz mono 16-bit WAV (the input of whisper.cpp).</summary>
public interface IAudioConverter
{
    Task ToWavAsync(string inputPath, string wavPath, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>ffmpeg as a child process with a cleared environment (D76).</summary>
public sealed class FfmpegConverter(string path) : IAudioConverter
{
    public async Task ToWavAsync(string inputPath, string wavPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await ChildProcess.RunAsync(
            path, ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", inputPath, "-vn", "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", wavPath],
            Path.GetDirectoryName(wavPath)!, timeout, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg failed with exit code {result.ExitCode}: {result.Stderr.Trim()}");
        }
    }
}

/// <summary>whisper.cpp (D73): the pinned binary under <c>nice -n 10</c>, so the web host and the database stay responsive. Plain text on stdout.</summary>
public sealed class WhisperCppTranscriber(string path, string modelPath, string language) : ITranscriber
{
    public string Description => $"whisper.cpp model={Path.GetFileName(modelPath)} language={language}";

    public async Task<string> TranscribeAsync(string wavPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (modelPath.Length == 0)
        {
            throw new InvalidOperationException("YouTube:WhisperModelPath is not set.");
        }

        var result = await ChildProcess.RunAsync(
            "nice", ["-n", "10", path, "-m", modelPath, "-f", wavPath, "-l", language, "-nt", "-np"], Path.GetDirectoryName(wavPath)!, timeout, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"whisper.cpp failed with exit code {result.ExitCode}: {result.Stderr.Trim()}");
        }

        return string.Join(' ', result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
