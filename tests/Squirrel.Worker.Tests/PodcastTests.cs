using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>An HTTP handler that never answers, to test timeouts.</summary>
public sealed class HangingHttp : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new HttpResponseMessage();
    }
}

public sealed class PodcastTests : IDisposable
{
    private const string Share = "https://pca.st/episode/88ca1c25-28b8-41c1-b2df-a470070fa1bd";
    private const string PocketCasts = "https://pocketcasts.com/podcast/thoughtworks-technology-podcast/65805520/on-the-psychology-of-software-teams-w-cat-hicks/88ca1c25";
    private const string Mp3 = "https://traffic.libsyn.com/secure/thoughtworks/AHL_Episode.mp3?dest-id=790869";
    private const string ShowPage = "https://thoughtworks.libsyn.com/on-the-psychology-of-software-teams-w-cat-hicks";
    private const string FeedUrl = "http://feeds.libsyn.com/130291/rss";
    private const string Title = "On the psychology of software teams w/ Cat Hicks";

    // The real Pocket Casts page links the file as <a href download> and has og:title; this is a trimmed copy (checked 2026-12-05).
    private const string PocketCastsPage = $"<html><head><title>Pocket Casts Plus</title><meta data-rh=\"true\" property=\"og:title\" content=\"{Title}\"></head><body><a href=\"{Mp3}\" rel=\"noopener\" download=\"\" target=\"_blank\">Download</a></body></html>";
    private const string ShowHtml = $"<html><head><link rel=\"alternate\" type=\"application/rss+xml\" href=\"{FeedUrl}\"><title>{Title}</title></head><body></body></html>";

    private static string Feed(string extra = "", string duration = "46:17", long length = 66745760, string notes = "&lt;p&gt;Show notes about teams.&lt;/p&gt;", string title = Title, string guid = "libsyn-1", string link = ShowPage) => $"""
        <?xml version="1.0"?><rss xmlns:itunes="http://www.itunes.com/dtds/podcast-1.0.dtd" xmlns:content="http://purl.org/rss/1.0/modules/content/" xmlns:podcast="https://podcastindex.org/namespace/1.0" version="2.0"><channel><title>Thoughtworks Technology Podcast</title>
        <item><title>Another episode</title><guid>other</guid><link>https://x.example/other</link><enclosure url="https://traffic.libsyn.com/other.mp3" length="1" type="audio/mpeg"/></item>
        <item><title>{title}</title><guid isPermaLink="false">{guid}</guid><link>{link}</link>
        <description>{notes}</description><itunes:duration>{duration}</itunes:duration>
        <enclosure url="https://traffic.libsyn.com/secure/thoughtworks/AHL_Episode.mp3?dest-id=1" length="{length}" type="audio/mpeg"/>{extra}</item></channel></rss>
        """;

    private readonly string root = Directory.CreateTempSubdirectory("pod-test-").FullName;
    private readonly FakeConverter converter = new();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static HttpResponseMessage Redirect(string to, HttpStatusCode code = HttpStatusCode.Redirect) => new(code) { Headers = { Location = new Uri(to) } };

    private static HttpResponseMessage Xml(string body, string type = "application/rss+xml") => StubHttp.Html(body, type);

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static HttpResponseMessage Audio(int bytes = 3) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[bytes]) { Headers = { { "Content-Type", "audio/mpeg" } } } };

    private static readonly FetchOptions NoDelay = new() { MinInterval = TimeSpan.Zero };

    private static PodcastHttp Http(HttpMessageHandler stub, FetchOptions? options = null) => new(new HttpClient(stub), options ?? NoDelay);

    private static PipelineContext Context(string url = Share) => new(Items.New("a", url: url));

    private static PodcastFeed FeedHandler(HttpMessageHandler stub, MediaOptions? media = null, FetchOptions? fetch = null) =>
        new(Http(stub, fetch ?? NoDelay), media ?? new MediaOptions(), fetch ?? NoDelay, TimeProvider.System);

    private static Task<StepOutcome> Fetch(HttpMessageHandler stub, PipelineContext context, MediaOptions? media = null, FetchOptions? fetch = null) =>
        FeedHandler(stub, media, fetch).RunAsync(context, CancellationToken.None);

    private PodcastTranscript Extractor(HttpMessageHandler stub, ITranscriber? transcriber = null, MediaOptions? media = null) =>
        new(Http(stub), converter, transcriber ?? new FakeTranscriber(_ => "spoken words"), media ?? new MediaOptions { TempRoot = root });

    private Task<StepOutcome> Extract(HttpMessageHandler stub, PipelineContext context, ITranscriber? transcriber = null, MediaOptions? media = null) =>
        Extractor(stub, transcriber, media).RunAsync(context, CancellationToken.None);

    private static JsonElement Result(StepOutcome outcome) => JsonSerializer.SerializeToElement(outcome.Result);

    private static JsonElement Episode(PipelineContext context) => JsonDocument.Parse(context.Get(Artifacts.EpisodeJson)!).RootElement;

    private static PipelineContext WithEpisode(PodcastEpisode episode) => Context().With(Artifacts.EpisodeJson, JsonSerializer.Serialize(episode, SquirrelJson.Options));

    private static PodcastEpisode Ep(string? notes = null, int? duration = 60, params PodcastTranscriptLink[] transcripts) =>
        new(FeedUrl, "g", "T", Mp3, "audio/mpeg", 10, duration, transcripts, [], notes);

    private static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    [Fact]
    public void The_handlers_declare_their_name_version_steps_and_artifacts()
    {
        var feed = FeedHandler(new StubHttp(_ => NotFound()));
        var transcript = Extractor(new StubHttp(_ => NotFound()));

        Assert.Equal(("PodcastFeed", "1", PipelineSteps.Fetch), (feed.Name, feed.Version, feed.Step));
        Assert.Equal([Artifacts.EpisodeJson, Artifacts.Title], feed.Outputs);
        Assert.Equal(("PodcastTranscript", "1", PipelineSteps.Extract), (transcript.Name, transcript.Version, transcript.Step));
        Assert.Equal([Artifacts.EpisodeJson], transcript.Inputs);
        Assert.Equal([Artifacts.Text], transcript.Outputs);
        Assert.Contains("maxHops=5", feed.Configuration);
        Assert.Contains("browserHosts=pocketcasts.com", feed.Configuration);
        Assert.Contains("maxDurationMinutes=90", feed.Configuration);
        Assert.Contains("maxAudioMegabytes=200", feed.Configuration);
        Assert.Contains(GenericHttpFetch.UserAgent, feed.Configuration);
        Assert.Contains("transcriber=fake", transcript.Configuration);
        Assert.Contains("maxDurationMinutes=90", transcript.Configuration);
        Assert.Contains("maxAudioMegabytes=200", transcript.Configuration);
    }

    [Fact]
    public void The_handlers_take_only_podcast_items_with_an_http_url()
    {
        var feed = FeedHandler(new StubHttp(_ => Audio()));
        var transcript = Extractor(new StubHttp(_ => Audio()));

        Assert.True(feed.CanHandle(Items.New("a", url: Share)));
        Assert.True(feed.CanHandle(Items.New("a", url: "http://pca.st/x")));
        Assert.False(feed.CanHandle(Items.New("a", url: "https://example.com/a")));
        Assert.False(feed.CanHandle(Items.New("a", url: "ftp://pca.st/x")));
        Assert.True(transcript.CanHandle(Items.New("a", url: Share)));
        Assert.False(transcript.CanHandle(Items.New("a", url: "https://example.com/a")));
    }

    [Fact]
    public async Task The_pca_st_share_resolves_through_the_redirect_and_the_pocket_casts_page_to_the_audio()
    {
        var stub = new StubHttp(r => r.RequestUri!.Host switch
        {
            "pca.st" => Redirect(PocketCasts),
            "pocketcasts.com" when r.Headers.UserAgent.ToString().StartsWith("Squirrel") => StubHttp.Html("no", status: HttpStatusCode.Forbidden),
            "pocketcasts.com" => StubHttp.Html(PocketCastsPage),
            _ => NotFound(),
        });
        var context = Context();

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(Mp3, Episode(context).GetProperty("enclosureUrl").GetString());
        Assert.Equal(Title, context.Title);
        Assert.Equal(Title, Episode(context).GetProperty("title").GetString());
        Assert.Equal(["redirect: pca.st to pocketcasts.com", $"page: audio enclosure on pocketcasts.com"], Strings(Episode(context).GetProperty("resolvedBy")));
        Assert.Equal(["Squirrel", "Squirrel", "Mozilla"], stub.Requests.Select(r => r.Headers.UserAgent.ToString().Split('/')[0]));
        Assert.Equal(["pca.st", "pocketcasts.com", "pocketcasts.com"], stub.Requests.Select(r => r.RequestUri!.Host));
        Assert.Equal(1, Result(outcome).GetProperty("hops").GetInt32());
        Assert.Equal(PocketCasts, Result(outcome).GetProperty("lastUrl").GetString());
        Assert.Equal(Mp3, Result(outcome).GetProperty("enclosureUrl").GetString());
        Assert.Equal(0, Result(outcome).GetProperty("transcripts").GetInt32());
        Assert.False(Result(outcome).TryGetProperty("durationSeconds", out _));
        Assert.All(stub.Requests, r => Assert.Contains("text/html", r.Headers.Accept.ToString()));
    }

    [Theory]
    [InlineData("pocketcasts.com", true)]
    [InlineData("play.pocketcasts.com", true)]
    [InlineData("thoughtworks.libsyn.com", false)]
    [InlineData("notpocketcasts.com", false)]
    public async Task The_browser_agent_goes_only_to_pocket_casts_after_a_403(string host, bool retried)
    {
        var stub = new StubHttp(_ => StubHttp.Html("no", status: HttpStatusCode.Forbidden));

        var outcome = await Fetch(stub, Context($"https://{host}/x"));

        Assert.Equal(retried ? 2 : 1, stub.Requests.Count);
        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal($"podcast-unresolved: HTTP 403 from {host} at hop 1.", outcome.Error);
    }

    [Fact]
    public async Task A_show_page_resolves_through_the_feed_to_the_enclosure_with_size_duration_and_notes()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri switch
        {
            ShowPage => StubHttp.Html(ShowHtml),
            FeedUrl => Xml(Feed()),
            _ => NotFound(),
        });
        var context = Context(ShowPage);

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        var episode = Episode(context);
        Assert.Equal(FeedUrl, episode.GetProperty("feedUrl").GetString());
        Assert.Equal("libsyn-1", episode.GetProperty("guid").GetString());
        Assert.Equal(Title, episode.GetProperty("title").GetString());
        Assert.Equal("https://traffic.libsyn.com/secure/thoughtworks/AHL_Episode.mp3?dest-id=1", episode.GetProperty("enclosureUrl").GetString());
        Assert.Equal(66745760, episode.GetProperty("enclosureLength").GetInt64());
        Assert.Equal(2777, episode.GetProperty("duration").GetInt32());
        Assert.Equal("audio/mpeg", episode.GetProperty("enclosureType").GetString());
        Assert.Equal("Show notes about teams.", episode.GetProperty("notes").GetString());
        Assert.Equal("Thoughtworks Technology Podcast", episode.GetProperty("show").GetString());
        Assert.Empty(episode.GetProperty("transcripts").EnumerateArray());
        Assert.Equal(["page: feed link on thoughtworks.libsyn.com", "feed: feeds.libsyn.com", "feed: matched item by guid, link or title"], Strings(episode.GetProperty("resolvedBy")));
        Assert.Equal(2, Result(outcome).GetProperty("hops").GetInt32());
        Assert.Equal(FeedUrl, Result(outcome).GetProperty("lastUrl").GetString());
        Assert.Equal(2777, Result(outcome).GetProperty("durationSeconds").GetInt32());
        Assert.Equal(["page: feed link on thoughtworks.libsyn.com", "feed: feeds.libsyn.com", "feed: matched item by guid, link or title"], Strings(Result(outcome).GetProperty("resolvedBy")));
    }

    [Fact]
    public async Task The_pause_between_hops_is_the_fetch_interval()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed()));
        var clock = Stopwatch.StartNew();

        await Fetch(stub, Context(ShowPage), fetch: new FetchOptions { MinInterval = TimeSpan.FromMilliseconds(300) });

        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(250), clock.Elapsed.ToString());
    }

    [Theory]
    [InlineData("enclosure")]
    [InlineData("guid")]
    [InlineData("link")]
    [InlineData("title")]
    public async Task The_feed_item_is_found_by_enclosure_guid_link_or_title(string by)
    {
        // The page knows only the one thing the match uses. The feed has two items: only the right one matches.
        var page = by switch
        {
            "enclosure" => $"<html><head><link rel=\"alternate\" type=\"application/rss+xml\" href=\"{FeedUrl}\"></head><body><a href=\"https://traffic.libsyn.com/secure/thoughtworks/AHL_Episode.mp3?other=1\">x</a></body></html>",
            "title" => $"<html><head><link rel=\"alternate\" type=\"application/rss+xml\" href=\"{FeedUrl}\"><meta property=\"og:title\" content=\"ON THE PSYCHOLOGY OF SOFTWARE TEAMS W/ CAT HICKS\"></head></html>",
            _ => $"<html><head><link rel=\"alternate\" type=\"application/rss+xml\" href=\"{FeedUrl}\"></head></html>",
        };
        var feed = by switch
        {
            "enclosure" => Feed(link: "https://x.example/none", guid: "none").Replace("Cat Hicks</title>", "Nope</title>"),
            "guid" => Feed(link: "https://x.example/none").Replace("Cat Hicks</title>", "Nope</title>"),
            "link" => Feed(guid: "none").Replace("Cat Hicks</title>", "Nope</title>"),
            _ => Feed(link: "https://x.example/none", guid: "none"),
        };
        var url = by switch { "guid" => "https://example.com/e/libsyn-1", "link" => ShowPage.ToUpperInvariant().Replace("HTTPS", "https") + "/", _ => "https://example.com/e" };
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == FeedUrl ? Xml(feed) : StubHttp.Html(page));
        var context = Context(url);

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(by == "guid" ? "libsyn-1" : "none", Episode(context).GetProperty("guid").GetString());
        var expected = by == "enclosure" ? "enclosure" : "guid, link or title";
        Assert.Contains($"feed: matched item by {expected}", Strings(Episode(context).GetProperty("resolvedBy")));
    }

    [Fact]
    public async Task A_feed_without_the_episode_ends_needs_extractor_and_never_guesses()
    {
        var feed = Feed(link: "https://x.example/none", guid: "none", title: "Someone");
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(feed));

        var outcome = await Fetch(stub, Context(ShowPage));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal("podcast-unresolved: the episode is not in the feed (feed: feeds.libsyn.com).", outcome.Error);
    }

    [Theory]
    [InlineData("<meta property=\"og:audio\" content=\"https://cdn.example.com/a.mp3\">", "https://cdn.example.com/a.mp3")]
    [InlineData("<script type=\"application/ld+json\">{\"@type\":\"PodcastEpisode\",\"name\":\"X\",\"associatedMedia\":{\"contentUrl\":\"https://cdn.example.com/b.mp3\"}}</script>", "https://cdn.example.com/b.mp3")]
    [InlineData("<script type=\"application/ld+json\">[{\"@type\":\"WebSite\"},{\"@type\":\"PodcastEpisode\",\"associatedMedia\":{\"contentUrl\":\"https://cdn.example.com/c.mp3\"}}]</script>", "https://cdn.example.com/c.mp3")]
    [InlineData("<audio src=\"/files/d.mp3\"></audio>", "https://show.example.com/files/d.mp3")]
    [InlineData("<audio><source src=\"https://cdn.example.com/e.m4a\"></audio>", "https://cdn.example.com/e.m4a")]
    [InlineData("<a href=\"https://cdn.example.com/f.M4A?x=1\">listen</a>", "https://cdn.example.com/f.M4A?x=1")]
    [InlineData("<a href=\"/g.mp3\">a</a><a href=\"/h.mp3\">b</a>", "https://show.example.com/g.mp3")]
    public async Task A_page_enclosure_is_found_in_the_markup_it_can_use(string markup, string expected)
    {
        var stub = new StubHttp(_ => StubHttp.Html($"<html><head><title>Page title</title>{markup}</head><body></body></html>"));
        var context = Context("https://show.example.com/e/1");

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(expected, Episode(context).GetProperty("enclosureUrl").GetString());
    }

    [Theory]
    [InlineData("<meta property=\"og:title\" content=\"OG\"><script type=\"application/ld+json\">{\"@type\":\"PodcastEpisode\",\"name\":\"LD\"}</script>", "OG")]
    [InlineData("<script type=\"application/ld+json\">{\"@type\":\"PodcastEpisode\",\"name\":\"LD\"}</script>", "LD")]
    [InlineData("", "Page title")]
    public async Task The_title_comes_from_og_title_then_json_ld_then_the_page_title(string markup, string expected)
    {
        var stub = new StubHttp(_ => StubHttp.Html($"<html><head><title> Page title </title>{markup}<meta property=\"og:audio\" content=\"https://cdn.example.com/a.mp3\"></head></html>"));
        var context = Context("https://show.example.com/e/1");

        await Fetch(stub, context);

        Assert.Equal(expected, context.Title);
        Assert.Equal("https://cdn.example.com/a.mp3", Episode(context).GetProperty("enclosureUrl").GetString());
    }

    [Fact]
    public async Task A_broken_json_ld_block_is_skipped_and_the_next_one_is_used()
    {
        var stub = new StubHttp(_ => StubHttp.Html("<html><head><script type=\"application/ld+json\">{oops</script><script type=\"application/ld+json\">{\"@type\":\"PodcastEpisode\",\"associatedMedia\":{\"contentUrl\":\"https://cdn.example.com/a.mp3\"}}</script></head></html>"));
        var context = Context("https://show.example.com/e/1");

        Assert.Equal(StepStatus.Done, (await Fetch(stub, context)).Status);
        Assert.Equal("https://cdn.example.com/a.mp3", Episode(context).GetProperty("enclosureUrl").GetString());
    }

    [Fact]
    public async Task A_page_links_to_the_show_episode_page_on_another_host_which_has_the_feed()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri switch
        {
            "https://pocketcasts.com/e/1" => StubHttp.Html($"<html><head><link rel=\"canonical\" href=\"{ShowPage}\"></head></html>"),
            ShowPage => StubHttp.Html(ShowHtml),
            FeedUrl => Xml(Feed()),
            _ => NotFound(),
        });
        var context = Context("https://pocketcasts.com/e/1");

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(3, Result(outcome).GetProperty("hops").GetInt32());
        Assert.Contains("page: show episode page thoughtworks.libsyn.com", Strings(Episode(context).GetProperty("resolvedBy")));
    }

    [Theory]
    [InlineData("<link rel=\"canonical\" href=\"https://other.example.com/e\">")]
    [InlineData("<meta property=\"og:url\" content=\"https://other.example.com/e\">")]
    [InlineData("<script type=\"application/ld+json\">{\"@type\":\"PodcastEpisode\",\"url\":\"https://other.example.com/e\"}</script>")]
    public async Task The_show_page_link_is_read_from_json_ld_canonical_or_og_url(string markup)
    {
        var stub = new StubHttp(r => r.RequestUri!.Host == "other.example.com" ? StubHttp.Html("<html><meta property=\"og:audio\" content=\"https://cdn.example.com/a.mp3\"></html>") : StubHttp.Html($"<html><head>{markup}</head></html>"));
        var context = Context("https://show.example.com/e/1");

        Assert.Equal(StepStatus.Done, (await Fetch(stub, context)).Status);
        Assert.Equal(["page: show episode page other.example.com", "page: audio enclosure on other.example.com"], Strings(Episode(context).GetProperty("resolvedBy")));
    }

    [Fact]
    public async Task A_canonical_link_to_the_same_host_is_no_new_page()
    {
        var stub = new StubHttp(_ => StubHttp.Html("<html><head><link rel=\"canonical\" href=\"https://show.example.com/other\"></head></html>"));

        var outcome = await Fetch(stub, Context("https://show.example.com/e/1"));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task A_feed_link_to_a_page_already_read_is_not_followed_again()
    {
        // The feed has no item for the page, and the page's feed link points to the feed itself: no loop.
        var stub = new StubHttp(_ => StubHttp.Html($"<html><head><link rel=\"alternate\" type=\"application/atom+xml\" href=\"{FeedUrl}\"></head></html>", "text/html"));
        var context = Context(FeedUrl);

        var outcome = await Fetch(stub, context);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Audio_served_directly_is_the_enclosure()
    {
        var context = Context("https://cdn.example.com/files/ep1.mp3");

        var outcome = await Fetch(new StubHttp(_ => Audio()), context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("https://cdn.example.com/files/ep1.mp3", Episode(context).GetProperty("enclosureUrl").GetString());
        Assert.Equal("audio/mpeg", Episode(context).GetProperty("enclosureType").GetString());
        Assert.Equal("ep1.mp3", context.Title);
        Assert.Equal(["direct-audio"], Strings(Episode(context).GetProperty("resolvedBy")));
    }

    [Theory]
    [InlineData("text/xml")]
    [InlineData("text/html")]
    [InlineData("application/octet-stream")]
    public async Task A_feed_is_recognised_by_its_content_when_the_type_is_not_xml(string type)
    {
        var context = Context(ShowPage);

        var outcome = await Fetch(new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml("  " + Feed(), type)), context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("libsyn-1", Episode(context).GetProperty("guid").GetString());
    }

    [Fact]
    public async Task Content_that_is_neither_html_xml_nor_audio_is_a_dead_end()
    {
        var outcome = await Fetch(new StubHttp(_ => StubHttp.Html("{}", "application/json")), Context("https://cdn.example.com/x"));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal("podcast-unresolved: no feed, audio or episode page found at cdn.example.com.", outcome.Error);
    }

    [Fact]
    public async Task A_feed_that_is_not_valid_xml_or_has_a_dtd_is_a_dead_end()
    {
        foreach (var body in new[] { "<rss><channel><item>", "<!DOCTYPE x [<!ENTITY a \"b\">]><rss><channel/></rss>" })
        {
            var outcome = await Fetch(new StubHttp(_ => Xml(body)), Context(FeedUrl));

            Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        }
    }

    [Fact]
    public async Task A_feed_item_without_an_enclosure_is_not_an_episode()
    {
        var feed = Feed().Replace("<enclosure url=\"https://traffic.libsyn.com/secure/thoughtworks/AHL_Episode.mp3?dest-id=1\"", "<x url=\"\"");

        var outcome = await Fetch(new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(feed)), Context(ShowPage));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
    }

    [Fact]
    public async Task Transcript_links_are_resolved_against_the_feed_and_need_an_http_url()
    {
        var transcripts = "<podcast:transcript url=\"/t/1.vtt\" type=\"text/vtt\"/><podcast:transcript url=\"ftp://x/2.vtt\" type=\"text/vtt\"/><podcast:transcript type=\"text/vtt\"/><podcast:transcript url=\"https://cdn.example.com/3\"/>";
        var context = Context(ShowPage);

        await Fetch(new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(transcripts))), context);

        var links = Episode(context).GetProperty("transcripts").EnumerateArray().Select(t => (t.GetProperty("url").GetString(), t.GetProperty("type").GetString())).ToArray();
        Assert.Equal([("http://feeds.libsyn.com/t/1.vtt", "text/vtt"), ("https://cdn.example.com/3", "")], links);
    }

    [Theory]
    [InlineData("3600", 3600)]
    [InlineData("46:17", 2777)]
    [InlineData("1:02:03", 3723)]
    [InlineData("abc", null)]
    [InlineData("1:2:3:4", null)]
    [InlineData("", null)]
    public void The_itunes_duration_is_seconds_or_clock_time(string value, int? expected) => Assert.Equal(expected, PodcastFeed.DurationOf(value));

    [Fact]
    public async Task A_length_of_zero_is_unknown_and_missing_notes_are_null()
    {
        var feed = Feed(length: 0, notes: "");
        var context = Context(ShowPage);

        await Fetch(new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(feed)), context);

        Assert.Equal(JsonValueKind.Null, Episode(context).GetProperty("enclosureLength").ValueKind);
        Assert.Equal(JsonValueKind.Null, Episode(context).GetProperty("notes").ValueKind);
    }

    [Fact]
    public async Task Show_notes_prefer_content_encoded_then_description_and_are_cut_at_20000_characters()
    {
        var encoded = $"<content:encoded><![CDATA[<p>Full notes</p>{new string('x', 30000)}]]></content:encoded>";
        var context = Context(ShowPage);

        await Fetch(new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(encoded))), context);

        var notes = Episode(context).GetProperty("notes").GetString()!;
        Assert.StartsWith("Full notes", notes);
        Assert.Equal(20000, notes.Length);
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
            _ => NotFound(),
        });
        var context = Context(ShowPage);
        // A published transcript needs no audio, so the duration and size limits do not apply.
        var fetched = await Fetch(stub, context);
        Assert.Equal(StepStatus.Done, fetched.Status);
        Assert.Equal(2, Result(fetched).GetProperty("transcripts").GetInt32());
        stub.Requests.Clear();

        var outcome = await Extract(stub, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("Hello from the transcript.", context.Text);
        Assert.Equal("published-transcript", Result(outcome).GetProperty("source").GetString());
        Assert.Equal("vtt", Result(outcome).GetProperty("transcriptType").GetString());
        Assert.Equal(18000, Result(outcome).GetProperty("durationSeconds").GetInt32());
        Assert.Equal(26, Result(outcome).GetProperty("textLength").GetInt32());
        Assert.Equal("text", Result(outcome).GetProperty("contentRef").GetString());
        Assert.Equal(26, Result(outcome).GetProperty("contentLength").GetInt32());
        Assert.Equal(0, converter.Calls);
        Assert.Equal(["cdn.example.com"], stub.Requests.Select(r => r.RequestUri!.Host));
    }

    [Theory]
    [InlineData("application/json", "{\"version\":\"1.0.0\",\"segments\":[{\"body\":\"One.\"},{\"body\":\" \"},{\"body\":\"Two.\"},{}]}", "One. Two.", "json")]
    [InlineData("application/x-subrip", "1\n00:00:01,000 --> 00:00:02,000\nHello srt.\n", "Hello srt.", "srt")]
    [InlineData("application/srt", "1\n00:00:01,000 --> 00:00:02,000\nHello srt.\n", "Hello srt.", "srt")]
    [InlineData("text/plain", "Plain   words\nover lines.", "Plain words over lines.", "text")]
    [InlineData("", "Plain words.", "Plain words.", "text")]
    [InlineData("TEXT/VTT", "WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nUpper type.\n", "Upper type.", "vtt")]
    public async Task Transcripts_of_every_format_become_plain_text(string type, string body, string expected, string kind)
    {
        var context = WithEpisode(Ep(null, 60, new PodcastTranscriptLink("https://cdn.example.com/t", type)));

        var outcome = await Extract(new StubHttp(_ => StubHttp.Html(body, "application/octet-stream")), context);

        Assert.Equal(expected, context.Text);
        Assert.Equal("published-transcript", Result(outcome).GetProperty("source").GetString());
        Assert.Equal(kind, Result(outcome).GetProperty("transcriptType").GetString());
    }

    [Fact]
    public async Task The_best_format_goes_first_and_a_link_that_fails_is_skipped()
    {
        var links = new[]
        {
            new PodcastTranscriptLink("https://cdn.example.com/text", "text/plain"),
            new PodcastTranscriptLink("https://cdn.example.com/json", "application/json"),
            new PodcastTranscriptLink("https://cdn.example.com/srt", "application/x-subrip"),
            new PodcastTranscriptLink("https://cdn.example.com/vtt", "text/vtt"),
            new PodcastTranscriptLink("https://cdn.example.com/none", "text/vtt"),
        };
        var stub = new StubHttp(r => r.RequestUri!.AbsolutePath switch
        {
            "/vtt" => StubHttp.Html("WEBVTT\n\n", "text/vtt"),
            "/srt" => StubHttp.Html("1\n00:00:01,000 --> 00:00:02,000\nFrom srt.\n"),
            "/json" => StubHttp.Html("{\"segments\":[{\"body\":\"From json.\"}]}"),
            "/text" => StubHttp.Html("From text."),
            _ => NotFound(),
        });
        var context = WithEpisode(Ep(null, 60, links));

        var outcome = await Extract(stub, context);

        // The order is vtt (no cues: no text, next), srt wins.
        Assert.Equal("From srt.", context.Text);
        Assert.Equal(["/vtt", "/none", "/srt"], stub.Requests.Select(r => r.RequestUri!.AbsolutePath).Where(p => p != "/none" || true).Distinct().Take(3).Select(p => p == "/none" ? "/none" : p).OrderBy(p => p == "/vtt" ? 0 : p == "/none" ? 1 : 2));
        Assert.Equal("srt", Result(outcome).GetProperty("transcriptType").GetString());
    }

    [Fact]
    public async Task An_empty_transcript_body_and_an_html_transcript_fall_through_to_the_audio()
    {
        var links = new[] { new PodcastTranscriptLink("https://cdn.example.com/empty", "text/plain"), new PodcastTranscriptLink("https://cdn.example.com/page", "text/html") };
        var stub = new StubHttp(r => r.RequestUri!.AbsolutePath switch { "/empty" => StubHttp.Html(""), "/page" => StubHttp.Html("<p>no</p>"), _ => Audio() });
        var context = WithEpisode(Ep(null, 60, links));

        var outcome = await Extract(stub, context);

        Assert.Equal("whisper", Result(outcome).GetProperty("source").GetString());
        Assert.DoesNotContain(stub.Requests, r => r.RequestUri!.AbsolutePath == "/page");
    }

    [Fact]
    public async Task Without_a_transcript_the_audio_is_transcribed_and_the_temp_folder_is_removed()
    {
        var context = WithEpisode(Ep("Notes.", 2777));
        var stub = new StubHttp(_ => Audio());
        var transcriber = new FakeTranscriber(_ => "whisper words");

        var outcome = await Extract(stub, context, transcriber);

        Assert.Equal("whisper words", context.Text);
        Assert.Equal("whisper", Result(outcome).GetProperty("source").GetString());
        Assert.Equal(2777, Result(outcome).GetProperty("durationSeconds").GetInt32());
        Assert.True(Result(outcome).TryGetProperty("transcriptionSeconds", out _));
        Assert.False(Result(outcome).TryGetProperty("transcriptType", out _));
        Assert.Equal(1, converter.Calls);
        Assert.Equal(TimeSpan.FromSeconds(2777 * 2), transcriber.Calls[0].Timeout);
        Assert.Equal("audio.wav", Path.GetFileName(transcriber.Calls[0].Path));
        Assert.Contains("audio/*", stub.Requests[0].Headers.Accept.ToString());
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task The_transcription_timeout_has_a_minimum_of_one_minute_and_a_default_from_the_duration_limit()
    {
        var transcriber = new FakeTranscriber(_ => "x");
        await Extract(new StubHttp(_ => Audio()), WithEpisode(Ep(null, 10)), transcriber);
        await Extract(new StubHttp(_ => Audio()), WithEpisode(Ep(null, null)), transcriber, new MediaOptions { TempRoot = root, MaxDurationMinutes = 10 });

        Assert.Equal([TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1200)], transcriber.Calls.Select(c => c.Timeout));
    }

    [Fact]
    public async Task A_transcription_timeout_is_a_final_failed_result_and_the_folder_is_removed()
    {
        var transcriber = new ThrowingTranscriber(new TimeoutException("too slow"));

        var outcome = await Extract(new StubHttp(_ => Audio()), WithEpisode(Ep("Notes.")), transcriber);

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("transcription-timeout:", outcome.Error);
        Assert.Empty(Directory.GetDirectories(root));
    }

    private sealed class ThrowingTranscriber(Exception error) : ITranscriber
    {
        public string Description => "throwing";

        public Task<string> TranscribeAsync(string wavPath, TimeSpan timeout, CancellationToken cancellationToken) => throw error;
    }

    [Theory]
    [InlineData("limit", StepStatus.NeedsExtractor, "transcription-limit: too long for the engine")]
    [InlineData("failed", StepStatus.Failed, "transcription-failed: engine broke")]
    public async Task A_transcription_engine_error_ends_with_its_reason_and_the_folder_is_removed(string kind, string status, string error)
    {
        Exception ex = kind == "limit" ? new TranscriptionLimitException("too long for the engine") : new TranscriptionException("engine broke");

        var outcome = await Extract(new StubHttp(_ => Audio()), WithEpisode(Ep("Notes.")), new ThrowingTranscriber(ex));

        Assert.Equal((status, error), (outcome.Status, outcome.Error));
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task When_the_audio_cannot_be_downloaded_the_show_notes_are_the_text()
    {
        var context = WithEpisode(Ep("Notes."));

        var outcome = await Extract(new StubHttp(_ => NotFound()), context);

        Assert.Equal("Notes.", context.Text);
        Assert.Equal("show-notes", Result(outcome).GetProperty("source").GetString());
        Assert.Equal(0, converter.Calls);
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task When_the_transcriber_gives_nothing_the_show_notes_are_the_text()
    {
        var outcome = await Extract(new StubHttp(_ => Audio()), WithEpisode(Ep("Notes.")), new FakeTranscriber(_ => "  "));

        Assert.Equal("show-notes", Result(outcome).GetProperty("source").GetString());
    }

    [Fact]
    public async Task No_transcript_no_audio_and_no_notes_ends_needs_extractor()
    {
        foreach (var notes in new[] { null, "" })
        {
            var outcome = await Extract(new StubHttp(_ => NotFound()), WithEpisode(Ep(notes)));

            Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
            Assert.Equal("podcast-no-text: no transcript, no usable audio and no show notes.", outcome.Error);
        }
    }

    [Fact]
    public async Task Audio_over_the_size_limit_ends_with_the_limit_reason_by_header_or_by_stream()
    {
        var big = new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(new byte[3 * 1024 * 1024])) });
        var withLength = new StubHttp(_ => Audio(2 * 1024 * 1024 + 1));

        foreach (var stub in new[] { big, withLength })
        {
            var outcome = await Extract(stub, WithEpisode(Ep("Notes.")), media: new MediaOptions { TempRoot = root, MaxAudioMegabytes = 2 });

            Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
            Assert.Equal("podcast-too-large: the audio is over 2 MB", outcome.Error);
            Assert.Equal(0, converter.Calls);
            Assert.Empty(Directory.GetDirectories(root));
        }

        var exact = await Extract(new StubHttp(_ => Audio(2 * 1024 * 1024)), WithEpisode(Ep("Notes.")), media: new MediaOptions { TempRoot = root, MaxAudioMegabytes = 2 });
        Assert.Equal(StepStatus.Done, exact.Status);
    }

    [Fact]
    public async Task The_duration_limit_also_holds_in_the_transcript_step_when_no_transcript_gives_text()
    {
        var stub = new StubHttp(_ => Audio());

        var over = await Extract(stub, WithEpisode(Ep("Notes.", 91 * 60 - 59)));
        var at = await Extract(stub, WithEpisode(Ep("Notes.", 90 * 60)));

        Assert.Equal("podcast-too-long: 91 min, limit 90", over.Error);
        Assert.Equal(StepStatus.Done, at.Status);
    }

    [Fact]
    public async Task A_transcript_link_on_a_blocked_address_ends_failed()
    {
        var stub = new StubHttp(_ => throw new InvalidOperationException("no request expected"));

        var outcome = await Extract(stub, WithEpisode(Ep(null, 60, new PodcastTranscriptLink("http://169.254.169.254/t.vtt", "text/vtt"))));

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("blocked-address:", outcome.Error);
    }

    [Fact]
    public async Task An_enclosure_on_a_blocked_address_ends_failed_and_the_folder_is_removed()
    {
        var stub = new StubHttp(_ => throw new HttpRequestException("x", new BlockedAddressException("internal.example", true)));

        var outcome = await Extract(stub, WithEpisode(Ep("Notes.")));

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("blocked-address:", outcome.Error);
        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task A_download_that_takes_too_long_throws_so_the_worker_retries()
    {
        var media = new MediaOptions { TempRoot = root, DownloadTimeout = TimeSpan.FromMilliseconds(100) };

        await Assert.ThrowsAsync<TimeoutException>(() => Extract(new HangingHttp(), WithEpisode(Ep("Notes.")), media: media));

        Assert.Empty(Directory.GetDirectories(root));
    }

    [Fact]
    public async Task A_page_fetch_that_takes_too_long_throws_so_the_worker_retries()
    {
        var options = new FetchOptions { MinInterval = TimeSpan.Zero, Timeout = TimeSpan.FromMilliseconds(100) };

        await Assert.ThrowsAsync<TimeoutException>(() => Fetch(new HangingHttp(), Context(), fetch: options));
    }

    [Fact]
    public async Task A_cancelled_fetch_is_a_cancellation_and_not_a_timeout()
    {
        using var cancel = new CancellationTokenSource(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FeedHandler(new HangingHttp()).RunAsync(Context(), cancel.Token));
    }

    [Fact]
    public async Task A_page_with_nothing_ends_needs_extractor_with_a_reason()
    {
        var stub = new StubHttp(_ => StubHttp.Html("<html><head><title>A blog</title></head><body>Hello</body></html>"));

        var outcome = await Fetch(stub, Context("https://pca.st/episode/x"));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal("podcast-unresolved: no feed, audio or episode page found at pca.st.", outcome.Error);
        Assert.Null(outcome.Result!["durationSeconds"]);
    }

    [Theory]
    [InlineData(404, "podcast-unresolved: HTTP 404 from pca.st at hop 1.")]
    [InlineData(199, "podcast-unresolved: HTTP 199 from pca.st at hop 1.")]
    [InlineData(300, "podcast-unresolved: HTTP 300 from pca.st at hop 1.")]
    [InlineData(401, "podcast-unresolved: HTTP 401 from pca.st at hop 1.")]
    public async Task A_hop_with_a_non_2xx_status_ends_needs_extractor(int status, string error)
    {
        var outcome = await Fetch(new StubHttp(_ => new HttpResponseMessage((HttpStatusCode)status)), Context("https://pca.st/episode/x"));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal(error, outcome.Error);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(299)]
    public async Task A_2xx_status_is_read(int status)
    {
        var stub = new StubHttp(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("<html><meta property=\"og:audio\" content=\"https://cdn.example.com/a.mp3\"></html>", Encoding.UTF8, "text/html") });

        Assert.Equal(StepStatus.Done, (await Fetch(stub, Context("https://pca.st/episode/x"))).Status);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public async Task A_5xx_answer_throws_so_the_worker_retries(int status)
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(new StubHttp(_ => new HttpResponseMessage((HttpStatusCode)status)), Context("https://pca.st/episode/x")));
    }

    [Fact]
    public async Task A_page_larger_than_the_byte_cap_is_a_dead_end_with_a_reason()
    {
        var stub = new StubHttp(_ => StubHttp.Html(new string('a', 5000)));

        var outcome = await Fetch(stub, Context("https://pca.st/episode/x"), fetch: new FetchOptions { MinInterval = TimeSpan.Zero, MaxBytes = 1000 });

        Assert.Equal("podcast-unresolved: the page at hop 1 is larger than 1000 bytes.", outcome.Error);
    }

    [Fact]
    public async Task A_page_of_exactly_the_byte_cap_is_read()
    {
        var html = "<html><meta property=\"og:audio\" content=\"https://cdn.example.com/a.mp3\">";
        var stub = new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(html))) { Headers = { { "Content-Type", "text/html" } } } });

        var outcome = await Fetch(stub, Context("https://pca.st/episode/x"), fetch: new FetchOptions { MinInterval = TimeSpan.Zero, MaxBytes = html.Length });

        Assert.Equal(StepStatus.Done, outcome.Status);
    }

    [Theory]
    [InlineData("https://pca.st/episode/x", "redirect")]
    [InlineData("http://10.0.0.5/feed", "literal")]
    [InlineData("http://[::1]/feed", "literal")]
    public async Task A_private_address_hop_ends_blocked_address(string url, string kind)
    {
        var stub = new StubHttp(_ => kind == "redirect" ? Redirect("http://192.168.1.10/secret") : throw new InvalidOperationException("no request expected"));

        var outcome = await Fetch(stub, Context(url));

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("blocked-address:", outcome.Error);
    }

    [Fact]
    public async Task A_public_ip_literal_is_allowed_and_a_private_one_is_allowed_only_when_configured()
    {
        var stub = new StubHttp(_ => StubHttp.Html("<html><meta property=\"og:audio\" content=\"https://cdn.example.com/a.mp3\"></html>"));

        Assert.Equal(StepStatus.Done, (await Fetch(stub, Context("http://93.184.216.34/e"))).Status);
        Assert.Equal(StepStatus.Done, (await Fetch(stub, Context("http://10.0.0.5/e"), fetch: new FetchOptions { MinInterval = TimeSpan.Zero, AllowPrivateAddresses = true })).Status);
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
    public async Task Another_network_error_throws_so_the_worker_retries()
    {
        var stub = new StubHttp(_ => throw new HttpRequestException("connection reset"));

        await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(stub, Context()));
    }

    [Fact]
    public async Task The_redirect_limit_of_one_fetch_holds_and_a_redirect_without_a_usable_target_is_final()
    {
        var chain = new StubHttp(r => Redirect($"https://pca.st/{r.RequestUri!.AbsolutePath.Length}x"));

        var outcome = await Fetch(chain, Context("https://pca.st/a"), fetch: new FetchOptions { MinInterval = TimeSpan.Zero, MaxRedirects = 2 });

        Assert.Equal(3, chain.Requests.Count);
        Assert.Equal("podcast-unresolved: HTTP 302 from pca.st at hop 1.", outcome.Error);

        var ftp = new StubHttp(_ => Redirect("ftp://example.com/x"));
        var final = await Fetch(ftp, Context("https://pca.st/a"));
        Assert.Single(ftp.Requests);
        Assert.Equal("podcast-unresolved: HTTP 302 from pca.st at hop 1.", final.Error);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task Every_redirect_status_is_followed(int code)
    {
        var stub = new StubHttp(r => r.RequestUri!.Host == "pca.st" ? Redirect("https://show.example.com/e", (HttpStatusCode)code) : StubHttp.Html("<html><meta property=\"og:audio\" content=\"https://cdn.example.com/a.mp3\"></html>"));

        Assert.Equal(StepStatus.Done, (await Fetch(stub, Context("https://pca.st/x"))).Status);
    }

    [Fact]
    public async Task The_hop_cap_holds()
    {
        var count = 0;
        var stub = new StubHttp(_ => StubHttp.Html($"<html><head><link rel=\"canonical\" href=\"https://h{count++}.example.com/e\"></head></html>"));

        var outcome = await Fetch(stub, Context());

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Equal(5, stub.Requests.Count);
        Assert.Equal(5, Result(outcome).GetProperty("hops").GetInt32());
        Assert.Equal("podcast-unresolved: no episode found within 5 hops.", outcome.Error);
    }

    [Fact]
    public async Task An_episode_over_the_duration_limit_without_a_transcript_ends_with_the_limit_reason()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(duration: "5401")));

        var over = await Fetch(stub, Context(ShowPage));
        var at = await Fetch(stub, Context(ShowPage).With("x", "y"), media: new MediaOptions { MaxDurationMinutes = 91 });

        Assert.Equal(StepStatus.NeedsExtractor, over.Status);
        Assert.Equal("podcast-too-long: 91 min, limit 90", over.Error);
        Assert.Equal(StepStatus.Done, at.Status);
    }

    [Fact]
    public async Task An_episode_over_the_size_limit_without_a_transcript_ends_with_the_limit_reason()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(length: 200L * 1024 * 1024 + 1)));
        var exact = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(length: 200L * 1024 * 1024)));

        var over = await Fetch(stub, Context(ShowPage));

        Assert.Equal(StepStatus.NeedsExtractor, over.Status);
        Assert.Equal("podcast-too-large: 200 MB, limit 200", over.Error);
        Assert.Equal(StepStatus.Done, (await Fetch(exact, Context(ShowPage))).Status);
    }

    [Fact]
    public async Task The_fetch_step_stops_on_limits_but_stores_nothing()
    {
        var stub = new StubHttp(r => r.RequestUri!.AbsoluteUri == ShowPage ? StubHttp.Html(ShowHtml) : Xml(Feed(duration: "3:00:00")));
        var context = Context(ShowPage);

        await Fetch(stub, context);

        Assert.Null(context.Get(Artifacts.EpisodeJson));
        Assert.Null(context.Title);
    }
}
