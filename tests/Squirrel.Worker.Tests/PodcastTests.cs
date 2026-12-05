using System.Net;
using System.Text;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public sealed class PodcastTests : IDisposable
{
    private const string Share = "https://pca.st/episode/88ca1c25-28b8-41c1-b2df-a470070fa1bd";
    private const string PocketCasts = "https://pocketcasts.com/podcast/thoughtworks-technology-podcast/65805520/on-the-psychology-of-software-teams-w-cat-hicks/88ca1c25";
    private const string Mp3 = "https://traffic.libsyn.com/secure/thoughtworks/AHL_Episode.mp3?dest-id=790869";
    private const string ShowPage = "https://thoughtworks.libsyn.com/on-the-psychology-of-software-teams-w-cat-hicks";
    private const string FeedUrl = "http://feeds.libsyn.com/130291/rss";

    private const string PocketCastsPage = $"<html><head><title>On the psychology of software teams</title><meta property=\"og:title\" content=\"On the psychology of software teams w/ Cat Hicks\"></head><body><audio src=\"{Mp3}\"></audio></body></html>";
    private const string ShowHtml = $"<html><head><link rel=\"alternate\" type=\"application/rss+xml\" href=\"{FeedUrl}\"><title>On the psychology of software teams w/ Cat Hicks</title></head><body></body></html>";

    private static string Feed(string extra = "", string duration = "46:17", long length = 66745760) => $"""
        <?xml version="1.0"?><rss xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd" xmlns:podcast="https://podcastindex.org/namespace/1.0" version="2.0"><channel>
        <item><title>Another episode</title><guid>other</guid><enclosure url="https://traffic.libsyn.com/other.mp3" length="1" type="audio/mpeg"/></item>
        <item><title>On the psychology of software teams w/ Cat Hicks</title><guid isPermaLink="false">libsyn-1</guid><link>{ShowPage}</link>
        <description>&lt;p&gt;Show notes about teams.&lt;/p&gt;</description><itunes:duration>{duration}</itunes:duration>
        <enclosure url="https://traffic.libsyn.com/secure/thoughtworks/AHL_Episode.mp3?dest-id=1" length="{length}" type="audio/mpeg"/>{extra}</item></channel></rss>
        """;

    private readonly string root = Directory.CreateTempSubdirectory("pod-test-").FullName;
    private readonly FakeConverter converter = new();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(to) } };

    private static HttpResponseMessage Xml(string body) => StubHttp.Html(body, "application/rss+xml");

    private static HttpResponseMessage Audio() => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { { "Content-Type", "audio/mpeg" } } } };

    private static PodcastHttp Http(StubHttp stub) => new(new HttpClient(stub), new FetchOptions { MinInterval = TimeSpan.Zero });

    private static PipelineContext Context(string url = Share) => new(Items.New("a", url: url));

    private Task<StepOutcome> Fetch(StubHttp stub, PipelineContext context, MediaOptions? media = null) =>
        new PodcastFeed(Http(stub), media ?? new MediaOptions(), new FetchOptions { MinInterval = TimeSpan.Zero }, TimeProvider.System).RunAsync(context, CancellationToken.None);

    private Task<StepOutcome> Extract(StubHttp stub, PipelineContext context, FakeTranscriber? transcriber = null) =>
        new PodcastTranscript(Http(stub), converter, transcriber ?? new FakeTranscriber(_ => "spoken words"), new MediaOptions { TempRoot = root }).RunAsync(context, CancellationToken.None);

    private static JsonElement Result(StepOutcome outcome) => JsonSerializer.SerializeToElement(outcome.Result);

    private static JsonElement Episode(PipelineContext context) => JsonDocument.Parse(context.Get(Artifacts.EpisodeJson)!).RootElement;

    [Fact]
    public async Task The_pca_st_share_resolves_through_the_redirect_and_the_pocket_casts_page_to_the_audio()
    {
        var stub = new StubHttp(r => r.RequestUri!.Host switch
        {
            "pca.st" => Redirect(PocketCasts),
            "pocketcasts.com" when r.Headers.UserAgent.ToString().StartsWith("Squirrel") => StubHttp.Html("no", status: HttpStatusCode.Forbidden),
            "pocketcasts.com" => StubHttp.Html(PocketCastsPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var context = Context();

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(Mp3, Episode(context).GetProperty("enclosureUrl").GetString());
        Assert.Equal("On the psychology of software teams w/ Cat Hicks", context.Title);
        // The browser user agent goes only to pocketcasts.com, after the 403 (D85).
        Assert.Equal(["Squirrel", "Squirrel", "Mozilla"], stub.Requests.Select(r => r.Headers.UserAgent.ToString().Split('/')[0]));
        Assert.Equal(["pca.st", "pocketcasts.com", "pocketcasts.com"], stub.Requests.Select(r => r.RequestUri!.Host));
    }

    [Fact]
    public async Task A_show_page_resolves_through_the_feed_to_the_enclosure_with_size_and_duration()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri switch
        {
            ShowPage => StubHttp.Html(ShowHtml),
            FeedUrl => Xml(Feed()),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var context = Context(ShowPage);

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        var episode = Episode(context);
        Assert.Equal(FeedUrl, episode.GetProperty("feedUrl").GetString());
        Assert.Equal("libsyn-1", episode.GetProperty("guid").GetString());
        Assert.Equal(66745760, episode.GetProperty("enclosureLength").GetInt64());
        Assert.Equal(2777, episode.GetProperty("duration").GetInt32());
        Assert.Equal("audio/mpeg", episode.GetProperty("enclosureType").GetString());
        Assert.Empty(episode.GetProperty("transcripts").EnumerateArray());
        Assert.Equal(2, Result(outcome).GetProperty("hops").GetInt32());
    }

    [Fact]
    public async Task The_feed_item_is_found_by_the_enclosure_of_the_page_ignoring_the_query_string()
    {
        var stub = new StubHttp(r => r.RequestUri!.Host switch
        {
            "pocketcasts.com" => StubHttp.Html(PocketCastsPage.Replace("<audio", $"<link rel=\"alternate\" type=\"application/rss+xml\" href=\"{FeedUrl}\"><audio")),
            _ => Xml(Feed().Replace("<link>" + ShowPage + "</link>", "").Replace("w/ Cat Hicks</title><guid", "x</title><guid")),
        });
        var context = Context(PocketCasts);

        Assert.Equal(StepStatus.Done, (await Fetch(stub, context)).Status);
        Assert.Equal("libsyn-1", Episode(context).GetProperty("guid").GetString());
    }

    [Fact]
    public async Task A_published_transcript_is_used_and_no_audio_is_downloaded()
    {
        var transcript = "<podcast:transcript url=\"https://cdn.example.com/t.vtt\" type=\"text/vtt\"/><podcast:transcript url=\"https://cdn.example.com/t.html\" type=\"text/html\"/>";
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri switch
        {
            ShowPage => StubHttp.Html(ShowHtml),
            FeedUrl => Xml(Feed(transcript, duration: "5:00:00", length: 999_999_999_999)),
            "https://cdn.example.com/t.vtt" => StubHttp.Html("WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nHello from the transcript.\n", "text/vtt"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var context = Context(ShowPage);
        // A published transcript needs no audio, so the duration and size limits do not apply.
        Assert.Equal(StepStatus.Done, (await Fetch(stub, context)).Status);
        stub.Requests.Clear();

        var outcome = await Extract(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("Hello from the transcript.", context.Text);
        Assert.Equal("published-transcript", Result(outcome).GetProperty("source").GetString());
        Assert.Equal("vtt", Result(outcome).GetProperty("transcriptType").GetString());
        Assert.Equal(0, converter.Calls);
        Assert.DoesNotContain(stub.Requests, r => r.RequestUri!.Host == "traffic.libsyn.com");
    }

    [Fact]
    public async Task Json_and_srt_transcripts_become_plain_text()
    {
        foreach (var (type, body, expected) in new[]
        {
            ("application/json", "{\"version\":\"1.0.0\",\"segments\":[{\"body\":\"One.\"},{\"body\":\"Two.\"}]}", "One. Two."),
            ("application/x-subrip", "1\n00:00:01,000 --> 00:00:02,000\nHello srt.\n", "Hello srt."),
        })
        {
            var context = Context().With(Artifacts.EpisodeJson, JsonSerializer.Serialize(
                new PodcastEpisode(FeedUrl, "g", "T", Mp3, "audio/mpeg", 10, 60, [new PodcastTranscriptLink("https://cdn.example.com/t", type)], []), SquirrelJson.Options));

            var outcome = await Extract(new StubHttp(_ => StubHttp.Html(body, type)), context);

            Assert.Equal(expected, context.Text);
            Assert.Equal("published-transcript", Result(outcome).GetProperty("source").GetString());
        }
    }

    [Fact]
    public async Task Without_a_transcript_the_audio_is_transcribed_and_the_temp_folder_is_removed()
    {
        var context = Context().With(Artifacts.EpisodeJson, JsonSerializer.Serialize(
            new PodcastEpisode(FeedUrl, "g", "T", Mp3, "audio/mpeg", 3, 2777, [], [], "Notes."), SquirrelJson.Options));
        var stub = new StubHttp(_ => Audio());
        var transcriber = new FakeTranscriber(_ => "whisper words");

        var outcome = await Extract(stub, context, transcriber);

        Assert.Equal("whisper words", context.Text);
        Assert.Equal("whisper", Result(outcome).GetProperty("source").GetString());
        Assert.Equal(2777, Result(outcome).GetProperty("durationSeconds").GetInt32());
        Assert.True(Result(outcome).TryGetProperty("transcriptionSeconds", out _));
        Assert.Equal(1, converter.Calls);
        Assert.Equal(TimeSpan.FromSeconds(2777 * 2), transcriber.Calls[0].Timeout);
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task When_the_audio_cannot_be_downloaded_the_show_notes_are_the_text()
    {
        var context = Context().With(Artifacts.EpisodeJson, JsonSerializer.Serialize(
            new PodcastEpisode(FeedUrl, "g", "T", Mp3, "audio/mpeg", 3, 60, [], [], "Notes."), SquirrelJson.Options));

        var outcome = await Extract(new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound)), context);

        Assert.Equal("Notes.", context.Text);
        Assert.Equal("show-notes", Result(outcome).GetProperty("source").GetString());
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task A_page_with_nothing_ends_needs_extractor_with_a_reason()
    {
        var stub = new StubHttp(_ => StubHttp.Html("<html><head><title>A blog</title></head><body>Hello</body></html>"));

        var outcome = await Fetch(stub, Context("https://pca.st/episode/x"));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("podcast-unresolved:", outcome.Error);
    }

    [Fact]
    public async Task A_feed_without_the_episode_ends_needs_extractor_and_never_guesses()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed().Replace("Cat Hicks</title>", "Someone</title>").Replace(ShowPage, "https://x.example/")));

        var outcome = await Fetch(stub, Context(ShowPage));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Contains("not in the feed", outcome.Error);
    }

    [Theory]
    [InlineData("https://pca.st/episode/x", "redirect")]
    [InlineData("http://10.0.0.5/feed", "literal")]
    public async Task A_private_address_hop_ends_blocked_address(string url, string kind)
    {
        var stub = new StubHttp(_ => kind == "redirect" ? Redirect("http://192.168.1.10/secret") : throw new InvalidOperationException("no request expected"));

        var outcome = await Fetch(stub, Context(url));

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("blocked-address:", outcome.Error);
    }

    [Fact]
    public async Task A_connection_refused_by_the_fence_ends_blocked_address()
    {
        var stub = new StubHttp(_ => throw new HttpRequestException("x", new BlockedAddressException("internal.example", true)));

        var outcome = await Fetch(stub, Context());

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("blocked-address:", outcome.Error);
    }

    [Fact]
    public async Task The_hop_cap_holds()
    {
        var stub = new StubHttp(r => StubHttp.Html($"<html><head><link rel=\"canonical\" href=\"https://h{stubCount++}.example.com/e\"></head></html>"));
        stubCount = 0;

        var outcome = await Fetch(stub, Context());

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal(5, stub.Requests.Count);
        Assert.Equal(5, Result(outcome).GetProperty("hops").GetInt32());
    }

    private int stubCount;

    [Fact]
    public async Task An_episode_over_the_duration_limit_without_a_transcript_ends_with_the_limit_reason()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(duration: "2:00:00")));

        var outcome = await Fetch(stub, Context(ShowPage));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal("podcast-too-long: 120 min, limit 90", outcome.Error);
    }

    [Fact]
    public async Task An_episode_over_the_size_limit_without_a_transcript_ends_with_the_limit_reason()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(length: 300L * 1024 * 1024)));

        var outcome = await Fetch(stub, Context(ShowPage));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal("podcast-too-large: 300 MB, limit 200", outcome.Error);
    }

    [Fact]
    public void The_handlers_take_only_podcast_items()
    {
        var feed = new PodcastFeed(Http(new StubHttp(_ => Audio())), new MediaOptions(), new FetchOptions(), TimeProvider.System);

        Assert.True(feed.CanHandle(Items.New("a", url: Share)));
        Assert.False(feed.CanHandle(Items.New("a", url: "https://example.com/a")));
    }
}
