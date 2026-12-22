using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Squirrel.Pipeline;

/// <summary>The engine could not give a usable transcript. The step ends failed with this message (D85).</summary>
public class TranscriptionException(string message) : Exception(message);

/// <summary>The audio is over a documented limit of the engine. The step ends needs-extractor (D85).</summary>
public sealed class TranscriptionLimitException(string message) : TranscriptionException(message);

/// <summary>Azure AI Speech settings (Media:AzureSpeech, D85). The key comes from the worker env file only.</summary>
public sealed class AzureSpeechOptions
{
    public string Endpoint { get; set; } = "";

    public string Key { get; set; } = "";

    /// <summary>Comma-separated candidate locales.</summary>
    public string Locales { get; set; } = "en-US,nl-NL";
}

/// <summary>
/// Azure AI Speech fast transcription (D85), api-version 2024-11-15, key auth. Sends the WAV to the owner's own resource.
/// Retries 429 and 5xx with backoff. Fails when the last phrase ends before 85% of the audio (an incomplete transcript).
/// </summary>
public sealed class AzureSpeechTranscriber(HttpClient http, AzureSpeechOptions options) : ITranscriber
{
    public const string ApiVersion = "2024-11-15";
    public const int Attempts = 3;

    /// <summary>Documented limits: less than 500 MB and less than 5 hours (Microsoft Learn, fast transcription). 16 kHz mono WAV of 500 MB is 4.5 hours, so the size limit alone covers both.</summary>
    public const long MaxBytes = 500L * 1024 * 1024;

    private const double MinCoverage = 0.85;
    private const int WavHeaderBytes = 44;
    private const int WavBytesPerSecond = 32000; // 16 kHz mono 16-bit, the output of FfmpegConverter

    public TimeSpan[] Backoff { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];

    /// <summary>Runs the backoff waits. A test replaces it to see each wait without the clock.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public string Description => $"azure-speech api={ApiVersion} locales={options.Locales}";

    /// <summary>Fails at worker start with a clear message when the endpoint or key is missing.</summary>
    public static void Validate(AzureSpeechOptions options)
    {
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || options.Key.Length == 0)
        {
            throw new InvalidOperationException("Media:Transcriber is azure-speech: set Media:AzureSpeech:Endpoint (an https URL) and Media:AzureSpeech:Key in the worker env file.");
        }
    }

    public async Task<string> TranscribeAsync(string wavPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var size = new FileInfo(wavPath).Length;
        if (size >= MaxBytes)
        {
            throw new TranscriptionLimitException($"azure-speech limit: {size / 1048576} MB, limit 500 MB.");
        }

        var seconds = Math.Max(0, size - WavHeaderBytes) / (double)WavBytesPerSecond;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            var json = await PostAsync(wavPath, cts.Token);
            return ParseAndGuard(json, seconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"azure-speech took longer than {timeout}.");
        }
    }

    private async Task<string> PostAsync(string wavPath, CancellationToken ct)
    {
        var url = $"{options.Endpoint.TrimEnd('/')}/speechtotext/transcriptions:transcribe?api-version={ApiVersion}";
        var definition = JsonSerializer.Serialize(new { locales = options.Locales.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), profanityFilterMode = "None" });
        for (var attempt = 1; ; attempt++)
        {
            await using var file = File.OpenRead(wavPath);
            using var message = new HttpRequestMessage(HttpMethod.Post, url);
            message.Headers.Add("Ocp-Apim-Subscription-Key", options.Key);
            var audio = new StreamContent(file);
            audio.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            message.Content = new MultipartFormDataContent { { audio, "audio", "audio.wav" }, { new StringContent(definition, System.Text.Encoding.UTF8, "application/json"), "definition" } };

            using var response = await http.SendAsync(message, ct);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return await response.Content.ReadAsStringAsync(ct);
            }

            var code = (int)response.StatusCode;
            if (code is 401 or 403)
            {
                throw new TranscriptionException($"azure-speech refused the key: HTTP {code}.");
            }

            if ((response.StatusCode != HttpStatusCode.TooManyRequests && code < 500) || attempt == Attempts)
            {
                var detail = (await response.Content.ReadAsStringAsync(ct)).Trim();
                throw new TranscriptionException($"azure-speech failed: HTTP {code} {detail[..Math.Min(detail.Length, 300)]}");
            }

            await Task.Delay(Backoff[Math.Min(attempt - 1, Backoff.Length - 1)], Time, ct);
        }
    }

    private static string ParseAndGuard(string json, double audioSeconds)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var lastEnd = root.TryGetProperty("phrases", out var phrases)
            ? phrases.EnumerateArray().Select(p => p.GetProperty("offsetMilliseconds").GetDouble() + p.GetProperty("durationMilliseconds").GetDouble()).DefaultIfEmpty(0).Max() / 1000
            : 0;
        if (lastEnd < audioSeconds * MinCoverage)
        {
            throw new TranscriptionException($"azure-speech transcript is incomplete: the last phrase ends at {lastEnd:0} s of {audioSeconds:0} s.");
        }

        return string.Join(' ', root.GetProperty("combinedPhrases").EnumerateArray().Select(c => c.GetProperty("text").GetString()).Where(t => !string.IsNullOrWhiteSpace(t)));
    }
}
