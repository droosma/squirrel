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

    private static Task<string> Run(AzureSpeechTranscriber t, string path, TimeSpan? timeout = null) => t.TranscribeAsync(path, timeout ?? TimeSpan.FromMinutes(1), CancellationToken.None);

    [Fact]
    public async Task A_last_phrase_at_exactly_85_percent_passes()
    {
        var stub = new StubHttp(_ => Reply(HttpStatusCode.OK, Json(85)));

        Assert.Equal("hello there world", await Run(Make(stub), wav));
    }

    [Fact]
    public async Task The_request_carries_the_audio_and_the_locales_definition()
    {
        string? body = null;
        var capture = new StubHttp(r =>
        {
            body = r.Content!.ReadAsStringAsync().Result;
            return Reply(HttpStatusCode.OK, Json(99));
        });

        await Run(Make(capture), wav);

        Assert.Contains("name=audio", body);
        Assert.Contains("name=definition", body);
        Assert.Contains("\"locales\":[\"en-US\",\"nl-NL\"]", body);
    }

    [Theory]
    [InlineData(500, 3)]
    [InlineData(400, 1)]
    public async Task Only_429_and_5xx_are_retried(int status, int calls)
    {
        var stub = new StubHttp(_ => Reply((HttpStatusCode)status));

        var error = await Assert.ThrowsAsync<TranscriptionException>(() => Run(Make(stub), wav));
        Assert.StartsWith("azure-speech failed: HTTP " + status, error.Message);
        Assert.Equal(calls, stub.Requests.Count);
    }

    [Fact]
    public async Task A_401_says_the_key_was_refused()
    {
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => Run(Make(new StubHttp(_ => Reply(HttpStatusCode.Forbidden))), wav));
        Assert.Contains("refused the key: HTTP 403", error.Message);
    }

    [Fact]
    public async Task The_backoff_waits_and_uses_the_next_step_for_the_second_retry()
    {
        var time = new RecordingTime();
        var transcriber = new AzureSpeechTranscriber(new HttpClient(new StubHttp(_ => Reply(HttpStatusCode.TooManyRequests))), new AzureSpeechOptions { Endpoint = "https://x", Key = Key })
        {
            Backoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)],
            Time = time,
        };

        await Assert.ThrowsAsync<TranscriptionException>(() => Run(transcriber, wav));

        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)], time.Waits);
    }

    /// <summary>Records each wait and ends it at once.</summary>
    private sealed class RecordingTime : TimeProvider
    {
        public List<TimeSpan> Waits { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waits.Add(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class Hang : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    [Fact]
    public async Task A_slow_service_gives_a_timeout()
    {
        var transcriber = new AzureSpeechTranscriber(new HttpClient(new Hang()), new AzureSpeechOptions { Endpoint = "https://x", Key = Key });

        var error = await Assert.ThrowsAsync<TimeoutException>(() => Run(transcriber, wav, TimeSpan.FromMilliseconds(50)));
        Assert.Contains("azure-speech took longer", error.Message);
    }

    [Fact]
    public async Task A_caller_cancel_is_not_a_timeout()
    {
        var transcriber = new AzureSpeechTranscriber(new HttpClient(new Hang()), new AzureSpeechOptions { Endpoint = "https://x", Key = Key });
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transcriber.TranscribeAsync(wav, TimeSpan.FromMinutes(1), cts.Token));
    }

    [Fact]
    public void The_options_have_defaults_and_the_description_names_the_locales()
    {
        var options = new AzureSpeechOptions();
        Assert.Equal("", options.Endpoint);
        Assert.Equal("", options.Key);
        Assert.Equal("en-US,nl-NL", options.Locales);
        Assert.Equal("azure-speech api=2024-11-15 locales=en-US,nl-NL", new AzureSpeechTranscriber(new HttpClient(), options).Description);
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
            var error = await Assert.ThrowsAsync<TranscriptionLimitException>(() => Make(stub).TranscribeAsync(big, TimeSpan.FromMinutes(1), CancellationToken.None));
            Assert.Equal("azure-speech limit: 500 MB, limit 500 MB.", error.Message);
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
        Assert.Contains("Media:AzureSpeech:Endpoint", error.Message);
    }

    [Fact]
    public void An_unknown_transcriber_fails_at_start() =>
        Assert.Throws<InvalidOperationException>(() => WorkerSetup.CreateTranscriber(Options(("Transcriber", "magic"))));
}
