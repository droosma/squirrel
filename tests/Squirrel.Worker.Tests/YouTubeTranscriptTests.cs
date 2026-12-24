using System.Net;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public sealed class FakeTranscriber(Func<string, string> respond) : ITranscriber
{
    public string Description => "fake";

    public List<(string Path, TimeSpan Timeout)> Calls { get; } = [];

    public Task<string> TranscribeAsync(string wavPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Add((wavPath, timeout));
        return Task.FromResult(respond(wavPath));
    }
}

public sealed class FakeConverter : IAudioConverter
{
    public int Calls { get; private set; }

    public async Task ToWavAsync(string inputPath, string wavPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls++;
        Assert.True(File.Exists(inputPath));
        await File.WriteAllTextAsync(wavPath, "wav", cancellationToken);
    }
}

public class VttParserTests
{
    [Fact]
    public void Manual_captions_give_one_line_per_cue_without_timing_or_markup()
    {
        var vtt = "WEBVTT\nKind: captions\nLanguage: en\n\nNOTE a note\n\n1\n00:00:01.000 --> 00:00:03.000\n<v Ann>Hello &amp; welcome.</v>\n\n00:00:03.000 --> 00:00:05.000\nToday we talk\nabout squirrels.\n";

        Assert.Equal("Hello & welcome. Today we talk about squirrels.", VttParser.ToText(vtt));
    }

    [Fact]
    public void Rolling_auto_captions_are_de_duplicated()
    {
        var vtt = "WEBVTT\r\n\r\n00:00:00.000 --> 00:00:02.000 align:start position:0%\r\nhello<00:00:00.500><c> world</c>\r\n\r\n"
            + "00:00:02.000 --> 00:00:02.010 align:start position:0%\r\nhello world\r\n\r\n"
            + "00:00:02.010 --> 00:00:04.000 align:start position:0%\r\nhello world\r\nthis is<00:00:03.000><c> next</c>\r\n\r\n"
            + "00:00:04.000 --> 00:00:04.010\r\nthis is next\r\n\r\n00:00:04.010 --> 00:00:06.000\r\nthis is next\r\nand the end\r\n";

        Assert.Equal("hello world this is next and the end", VttParser.ToText(vtt));
    }

    [Fact]
    public void A_file_without_cues_gives_empty_text() => Assert.Equal("", VttParser.ToText("WEBVTT\n\n"));
}

public sealed class YouTubeTranscriptTests : IDisposable
{
    private const string Id = "dQw4w9WgXcQ";
    private const string Manual = "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nManual words here.\n";
    private const string Auto = "WEBVTT\n\n00:00:00.000 --> 00:00:02.000\nauto words\n\n00:00:02.000 --> 00:00:02.010\nauto words\n\n00:00:02.010 --> 00:00:04.000\nauto words\nmore words\n";

    private readonly string root = Directory.CreateTempSubdirectory("yt-test-").FullName;
    private readonly PublicAddressProxy proxy = new(new SafeConnect((_, _) => Task.FromResult<IPAddress[]>([]), PublicAddress.IsPublic));
    private readonly FakeConverter converter = new();
    private readonly List<string> folders = [];

    public void Dispose()
    {
        proxy.Dispose();
        Directory.Delete(root, recursive: true);
    }

    private static string Output(IReadOnlyList<string> args) => Path.GetDirectoryName(args[args.ToList().IndexOf("-o") + 1])!;

    /// <summary>A yt-dlp that writes a manual and an auto caption file only for the matching flag, and an audio file for a download.</summary>
    private FakeYtDlp Ytdlp(string? manual = Manual, string? auto = Auto, bool audio = true) => new(args =>
    {
        var folder = Output(args);
        folders.Add(folder);
        if (args.Contains("--write-subs") && manual is not null)
        {
            File.WriteAllText(Path.Combine(folder, "media.en.vtt"), manual);
        }
        else if (args.Contains("--write-auto-subs") && auto is not null)
        {
            File.WriteAllText(Path.Combine(folder, "media.en.vtt"), auto);
        }
        else if (args.Contains("bestaudio") && audio)
        {
            File.WriteAllText(Path.Combine(folder, "media.webm"), "audio");
        }

        return new YtDlpResult(0, "", "");
    });

    private static PipelineContext Context(int duration = 600, string[]? languages = null, string? description = null) => new PipelineContext(Items.New("a", url: "https://youtu.be/" + Id))
    {
        Title = "A talk",
    }.With(Artifacts.VideoJson, VideoJson(duration, languages ?? ["en"], description));

    /// <summary>Without a description this is a video.json from before the field existed.</summary>
    private static string VideoJson(int duration, string[] captionLanguages, string? description)
    {
        var video = JsonSerializer.SerializeToNode(new { id = Id, title = "A talk", uploader = "Ann", duration, captionLanguages, isLive = false })!.AsObject();
        if (description is not null)
        {
            video["description"] = description;
        }

        return video.ToJsonString();
    }

    private Task<StepOutcome> Run(FakeYtDlp fake, PipelineContext context, FakeTranscriber? transcriber = null, YouTubeOptions? options = null, MediaOptions? media = null, CancellationToken token = default) =>
        new YouTubeTranscript(fake, proxy, converter, transcriber ?? new FakeTranscriber(_ => "spoken words"), media ?? new MediaOptions { TempRoot = root }, options ?? new YouTubeOptions())
            .RunAsync(context, token);

    private static JsonElement Result(StepOutcome outcome) => JsonSerializer.SerializeToElement(outcome.Result);

    private void AssertCleaned()
    {
        Assert.NotEmpty(folders);
        Assert.All(folders, f => Assert.False(Directory.Exists(f)));
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task Manual_captions_are_the_text_and_no_audio_is_downloaded()
    {
        var fake = Ytdlp();
        var context = Context();

        var outcome = await Run(fake, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("Manual words here.", context.Text);
        Assert.Equal("captions-manual", Result(outcome).GetProperty("source").GetString());
        Assert.Equal(600, Result(outcome).GetProperty("durationSeconds").GetInt32());
        Assert.Equal("2026.11.23", Result(outcome).GetProperty("ytDlpVersion").GetString());
        Assert.Equal(18, Result(outcome).GetProperty("textLength").GetInt32());
        Assert.DoesNotContain(fake.Calls, c => c.Contains("bestaudio"));
        Assert.Contains("--proxy", fake.Calls[0]);
        Assert.Equal("--", fake.Calls[0][^2]);
        Assert.Equal($"https://www.youtube.com/watch?v={Id}", fake.Calls[0][^1]);
        AssertCleaned();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_text_starts_with_the_description(bool captions)
    {
        var context = Context(languages: captions ? ["en"] : [], description: "Code: https://github.com/droosma/squirrel");

        var outcome = await Run(Ytdlp(), context);

        var expected = "Description:\nCode: https://github.com/droosma/squirrel\n\n" + (captions ? "Manual words here." : "spoken words");
        Assert.Equal(expected, context.Text);
        Assert.Equal(expected.Length, Result(outcome).GetProperty("textLength").GetInt32());
        Assert.Equal(expected.Length, Result(outcome).GetProperty("contentLength").GetInt32());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n ")]
    public async Task Without_a_description_the_text_is_the_transcript_only(string? description)
    {
        var context = Context(description: description);

        await Run(Ytdlp(), context);

        Assert.Equal("Manual words here.", context.Text);
    }

    [Fact]
    public async Task A_description_alone_is_not_a_transcript()
    {
        var context = Context(languages: [], description: "https://github.com/droosma/squirrel");

        var outcome = await Run(Ytdlp(manual: null, auto: null), context, new FakeTranscriber(_ => ""));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Null(context.Text);
    }

    [Fact]
    public async Task Auto_captions_are_used_when_there_are_no_manual_ones_and_duplicates_go()
    {
        var context = Context();

        var outcome = await Run(Ytdlp(manual: null), context);

        Assert.Equal("auto words more words", context.Text);
        Assert.Equal("captions-auto", Result(outcome).GetProperty("source").GetString());
        AssertCleaned();
    }

    [Fact]
    public async Task Captions_manual_does_not_try_auto_captions_and_off_tries_neither()
    {
        var manualOnly = Ytdlp(manual: null);
        await Run(manualOnly, Context(), options: new YouTubeOptions { Captions = "manual" }, media: new MediaOptions { TempRoot = root });
        Assert.DoesNotContain(manualOnly.Calls, c => c.Contains("--write-auto-subs"));

        var off = Ytdlp();
        var context = Context();
        var outcome = await Run(off, context, options: new YouTubeOptions { Captions = "off" }, media: new MediaOptions { TempRoot = root });
        Assert.DoesNotContain(off.Calls, c => c.Contains("--write-subs") || c.Contains("--write-auto-subs"));
        Assert.Equal("whisper", Result(outcome).GetProperty("source").GetString());
    }

    [Fact]
    public async Task No_captions_gives_audio_download_a_wav_and_the_transcriber_with_twice_the_duration()
    {
        var transcriber = new FakeTranscriber(path => File.Exists(path) ? "spoken words" : "missing");
        var fake = Ytdlp(manual: null, auto: null);
        var context = Context(duration: 600, languages: []);

        var outcome = await Run(fake, context, transcriber);

        Assert.Equal("spoken words", context.Text);
        Assert.Equal("whisper", Result(outcome).GetProperty("source").GetString());
        Assert.Equal(1, converter.Calls);
        Assert.Equal(TimeSpan.FromSeconds(1200), transcriber.Calls.Single().Timeout);
        Assert.Contains("200M", fake.Calls.Single(c => c.Contains("bestaudio")));
        Assert.DoesNotContain(fake.Calls, c => c.Contains("--write-subs"));
        AssertCleaned();
    }

    [Fact]
    public async Task Captions_in_another_language_fall_back_to_whisper()
    {
        var context = Context();

        var outcome = await Run(Ytdlp(manual: null, auto: null), context);

        Assert.Equal("whisper", Result(outcome).GetProperty("source").GetString());
        AssertCleaned();
    }

    [Fact]
    public async Task Over_the_limit_without_usable_captions_stops_as_needs_extractor_and_downloads_nothing()
    {
        var fake = Ytdlp(manual: null, auto: null);

        var outcome = await Run(fake, Context(duration: 91 * 60, languages: []), media: new MediaOptions { TempRoot = root, MaxDurationMinutes = 90 });

        Assert.Equal((StepStatus.NeedsExtractor, "youtube-too-long: 91 min, limit 90"), (outcome.Status, outcome.Error));
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task Over_the_limit_with_captions_still_gives_the_captions()
    {
        var context = Context(duration: 200 * 60);

        var outcome = await Run(Ytdlp(), context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("Manual words here.", context.Text);
    }

    [Fact]
    public async Task A_transcription_failure_fails_the_step_and_a_limit_needs_an_extractor()
    {
        var failed = await Run(Ytdlp(auto: null, manual: null), Context(languages: []), new FakeTranscriber(_ => throw new TranscriptionException("HTTP 503")));
        var limit = await Run(Ytdlp(auto: null, manual: null), Context(languages: []), new FakeTranscriber(_ => throw new TranscriptionLimitException("over 500 MB")));

        Assert.Equal(StepStatus.Failed, failed.Status);
        Assert.StartsWith("transcription-failed:", failed.Error);
        Assert.Equal(StepStatus.NeedsExtractor, limit.Status);
        Assert.StartsWith("transcription-limit:", limit.Error);
    }

    [Fact]
    public async Task The_result_records_the_transcriber_audio_seconds_and_elapsed_seconds()
    {
        var outcome = await Run(Ytdlp(auto: null, manual: null), Context(duration: 600, languages: []));

        var result = Result(outcome);
        Assert.Equal("fake", result.GetProperty("transcriber").GetString());
        Assert.Equal(600, result.GetProperty("audioSeconds").GetInt32());
        Assert.True(result.TryGetProperty("elapsedSeconds", out _));
    }

    [Fact]
    public async Task The_source_names_the_engine_and_the_content_is_referenced()
    {
        var whisper = Result(await Run(Ytdlp(auto: null, manual: null), Context(languages: [])));
        Assert.Equal("whisper", whisper.GetProperty("source").GetString());
        Assert.Equal(Artifacts.Text, whisper.GetProperty("contentRef").GetString());
        Assert.Equal("spoken words".Length, whisper.GetProperty("contentLength").GetInt32());

        var stub = new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"combinedPhrases":[{"text":"azure words"}],"phrases":[]}""") });
        var azure = new AzureSpeechTranscriber(new HttpClient(stub), new AzureSpeechOptions { Endpoint = "https://x", Key = "k" });
        var handler = new YouTubeTranscript(Ytdlp(auto: null, manual: null), proxy, converter, azure, new MediaOptions { TempRoot = root }, new YouTubeOptions());
        var outcome = await handler.RunAsync(Context(languages: []), CancellationToken.None);
        Assert.Equal("azure-speech", Result(outcome).GetProperty("source").GetString());
        Assert.DoesNotContain("\"k\"", outcome.Result!.ToJsonString());
        Assert.Equal(("YouTubeTranscript", "2"), (handler.Name, handler.Version));
    }

    [Fact]
    public async Task A_transcription_timeout_is_a_final_failed_result_and_the_folder_is_gone()
    {
        var transcriber = new FakeTranscriber(_ => throw new TimeoutException("whisper-cli did not finish"));

        var outcome = await Run(Ytdlp(auto: null, manual: null), Context(languages: []), transcriber);

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("transcription-timeout:", outcome.Error);
        AssertCleaned();
    }

    [Fact]
    public async Task A_failure_in_the_transcriber_throws_and_the_folder_is_gone()
    {
        var transcriber = new FakeTranscriber(_ => throw new InvalidOperationException("whisper.cpp failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ytdlp(manual: null, auto: null), Context(languages: []), transcriber));

        AssertCleaned();
    }

    [Fact]
    public async Task A_cancel_during_transcription_deletes_the_folder()
    {
        using var cts = new CancellationTokenSource();
        var transcriber = new FakeTranscriber(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Ytdlp(manual: null, auto: null), Context(languages: []), transcriber, token: cts.Token));

        AssertCleaned();
    }

    [Fact]
    public async Task A_download_without_a_file_stops_as_needs_extractor()
    {
        var outcome = await Run(Ytdlp(manual: null, auto: null, audio: false), Context(languages: []));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("youtube-extractor-failed: no audio file", outcome.Error);
        AssertCleaned();
    }

    [Fact]
    public async Task A_network_error_of_yt_dlp_throws_so_the_worker_retries()
    {
        var fake = new FakeYtDlp(args =>
        {
            folders.Add(Output(args));
            return new YtDlpResult(1, "", "ERROR: <urlopen error timed out>");
        });

        await Assert.ThrowsAsync<HttpRequestException>(() => Run(fake, Context()));

        AssertCleaned();
    }

    [Fact]
    public async Task An_empty_transcript_stops_as_needs_extractor()
    {
        var outcome = await Run(Ytdlp(manual: null, auto: null), Context(languages: []), new FakeTranscriber(_ => "  "));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
    }

    [Fact]
    public async Task Video_json_with_a_bad_id_stops_and_a_missing_video_json_throws()
    {
        var bad = new PipelineContext(Items.New("a", url: "https://youtu.be/" + Id)).With(Artifacts.VideoJson, """{"id":"--proxy=x","duration":1,"captionLanguages":[]}""");

        Assert.Equal(StepStatus.NeedsExtractor, (await Run(Ytdlp(), bad)).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(Ytdlp(), new PipelineContext(Items.New("a", url: "https://youtu.be/" + Id))));
    }

    [Fact]
    public void It_handles_only_youtube_items_declares_video_json_and_text_and_puts_the_settings_in_the_config()
    {
        var handler = new YouTubeTranscript(Ytdlp(), proxy, converter, new FakeTranscriber(_ => ""), new MediaOptions(), new YouTubeOptions { Captions = "manual" });

        Assert.True(handler.CanHandle(Items.New("a", url: "https://youtu.be/" + Id)));
        Assert.False(handler.CanHandle(Items.New("b")));
        Assert.Equal(PipelineSteps.Extract, handler.Step);
        Assert.Equal([Artifacts.VideoJson], handler.Inputs);
        Assert.Equal([Artifacts.Text], handler.Outputs);
        Assert.Contains("captions=manual", handler.Configuration);
        Assert.Contains("transcriber=fake", handler.Configuration);
    }

    [Fact]
    public void Stale_run_folders_are_deleted_and_fresh_ones_and_other_folders_stay()
    {
        var stale = Directory.CreateDirectory(Path.Combine(root, "squirrel-yt-old"));
        stale.CreationTimeUtc = DateTime.UtcNow.AddHours(-2);
        var fresh = Directory.CreateDirectory(Path.Combine(root, "squirrel-yt-new"));
        var other = Directory.CreateDirectory(Path.Combine(root, "other"));
        other.CreationTimeUtc = DateTime.UtcNow.AddHours(-2);

        YouTubeTranscript.CleanStale(root);

        Assert.Equal(["other", "squirrel-yt-new"], Directory.GetDirectories(root).Select(Path.GetFileName).Order());
    }
}

internal static class ContextExtensions
{
    public static PipelineContext With(this PipelineContext context, string name, string value)
    {
        context.Set(name, value);
        return context;
    }
}
