using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

public sealed class AzureSpeechTranscriberTests : IDisposable
{
    private const string Key = "secret-key-123";
    private readonly string wav = Path.Combine(Path.GetTempPath(), "az-" + Guid.NewGuid().ToString("N") + ".wav");

    public AzureSpeechTranscriberTests() => File.WriteAllBytes(wav, new byte[44 + 32000 * 100]); // 100 s

    public void Dispose() => File.Delete(wav);

    private static string Json(int lastEndSeconds) =>
        $$"""{"durationMilliseconds":100000,"combinedPhrases":[{"channel":0,"text":"hello there world"}],"phrases":[{"offsetMilliseconds":0,"durationMilliseconds":1000,"text":"hello"},{"offsetMilliseconds":{{lastEndSeconds * 1000 - 1000}},"durationMilliseconds":1000,"text":"world"}]}""";

    private static HttpResponseMessage Reply(HttpStatusCode status, string body = "") => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static AzureSpeechTranscriber Make(StubHttp stub) =>
        new(new HttpClient(stub), new AzureSpeechOptions { Endpoint = "https://x.cognitiveservices.azure.com/", Key = Key }) { Backoff = [TimeSpan.Zero] };

    [Fact]
    public async Task A_valid_response_gives_the_joined_text_and_sends_the_key_as_a_header()
    {
        var stub = new StubHttp(_ => Reply(HttpStatusCode.OK, Json(99)));

        var text = await Make(stub).TranscribeAsync(wav, TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal("hello there world", text);
        var request = Assert.Single(stub.Requests);
        Assert.Equal("https://x.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?api-version=2024-11-15", request.RequestUri!.ToString());
        Assert.Equal(Key, request.Headers.GetValues("Ocp-Apim-Subscription-Key").Single());
    }

    [Fact]
    public async Task A_429_is_retried_and_then_succeeds()
    {
        var calls = 0;
        var stub = new StubHttp(_ => ++calls == 1 ? Reply(HttpStatusCode.TooManyRequests) : Reply(HttpStatusCode.OK, Json(99)));

        Assert.Equal("hello there world", await Make(stub).TranscribeAsync(wav, TimeSpan.FromMinutes(1), CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_5xx_after_the_cap_fails_with_the_reason_and_without_the_key()
    {
        var stub = new StubHttp(_ => Reply(HttpStatusCode.ServiceUnavailable, "busy"));

        var error = await Assert.ThrowsAsync<TranscriptionException>(() => Make(stub).TranscribeAsync(wav, TimeSpan.FromMinutes(1), CancellationToken.None));

        Assert.Equal(AzureSpeechTranscriber.Attempts, stub.Requests.Count);
        Assert.Contains("HTTP 503", error.Message);
        Assert.DoesNotContain(Key, error.Message);
    }

    [Fact]
    public async Task A_401_is_not_retried()
    {
        var stub = new StubHttp(_ => Reply(HttpStatusCode.Unauthorized));

        await Assert.ThrowsAsync<TranscriptionException>(() => Make(stub).TranscribeAsync(wav, TimeSpan.FromMinutes(1), CancellationToken.None));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task A_short_last_phrase_trips_the_completeness_guard()
    {
        var stub = new StubHttp(_ => Reply(HttpStatusCode.OK, Json(80))); // 80 s of 100 s

        var error = await Assert.ThrowsAsync<TranscriptionException>(() => Make(stub).TranscribeAsync(wav, TimeSpan.FromMinutes(1), CancellationToken.None));
        Assert.Contains("incomplete", error.Message);
    }

    [Fact]
    public async Task Audio_over_the_size_limit_ends_with_the_limit_reason_and_sends_nothing()
    {
        var big = Path.Combine(Path.GetTempPath(), "az-big-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            await using (var f = File.Create(big))
            {
                f.SetLength(AzureSpeechTranscriber.MaxBytes);
            }

            var stub = new StubHttp(_ => Reply(HttpStatusCode.OK, Json(99)));
            await Assert.ThrowsAsync<TranscriptionLimitException>(() => Make(stub).TranscribeAsync(big, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.Empty(stub.Requests);
        }
        finally
        {
            File.Delete(big);
        }
    }

    private static MediaOptions Options(params (string Key, string Value)[] values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => "Media:" + v.Key, v => (string?)v.Value)).Build();
        return config.GetSection("Media").Get<MediaOptions>() ?? new MediaOptions();
    }

    [Fact]
    public void Whisper_is_the_default() => Assert.IsType<WhisperCppTranscriber>(WorkerSetup.CreateTranscriber(Options()));

    [Fact]
    public void Azure_speech_with_endpoint_and_key_is_chosen() =>
        Assert.IsType<AzureSpeechTranscriber>(WorkerSetup.CreateTranscriber(Options(("Transcriber", "azure-speech"), ("AzureSpeech:Endpoint", "https://x.cognitiveservices.azure.com"), ("AzureSpeech:Key", Key))));

    [Theory]
    [InlineData("", "")]
    [InlineData("https://x.cognitiveservices.azure.com", "")]
    [InlineData("", Key)]
    [InlineData("http://x.example", Key)]
    public void Azure_speech_without_a_usable_endpoint_and_key_fails_at_start(string endpoint, string key)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            WorkerSetup.CreateTranscriber(Options(("Transcriber", "azure-speech"), ("AzureSpeech:Endpoint", endpoint), ("AzureSpeech:Key", key))));
        Assert.DoesNotContain(Key, error.Message);
    }

    [Fact]
    public void An_unknown_transcriber_fails_at_start() =>
        Assert.Throws<InvalidOperationException>(() => WorkerSetup.CreateTranscriber(Options(("Transcriber", "magic"))));
}
