using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>Fixtures: <c>fixtures/search/</c>, recorded answers of the three places, shortened. No test uses the network.</summary>
public class SourceSearchTests
{
    private const string Hn = "hackernews";
    private const string GitHub = "github";
    private const string Arxiv = "arxiv";

    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
    private readonly LogLines log = new();

    private sealed class LogLines : ILoggerFactory, ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    private sealed class HangingHttp : HttpMessageHandler
    {
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private ISourceSearch Search(string place, HttpMessageHandler http)
    {
        var client = new HttpClient(http);
        return place switch
        {
            Hn => new HackerNewsSearch(client, time, new Logger<HackerNewsSearch>(log)),
            GitHub => new GitHubSearch(client, time, new Logger<GitHubSearch>(log)),
            _ => new ArxivSearch(client, time, new Logger<ArxivSearch>(log)),
        };
    }

    private static string Fixture(string place) => File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "fixtures", "search", place == Arxiv ? "arxiv.xml" : place + ".json"));

    private static StubHttp Answers(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(_ => new(status) { Content = new StringContent(body, Encoding.UTF8) });

    [Theory]
    [InlineData(Hn, 3, "Show HN: SQLite Plugin for Jekyll", "https://github.com/captn3m0/jekyll-sqlite", "I love Jekyll, especially the Datafiles[0] feature, which lets you use CSV/JSON/YAML files")]
    [InlineData(GitHub, 3, "sqlite/sqlite", "https://github.com/sqlite/sqlite", "Official Git mirror of the SQLite source tree")]
    [InlineData(Arxiv, 2, "SQLite is Enough. Lexical, Semantic, and Hybrid Search with scrydb", "https://arxiv.org/abs/2608.24060v1", "This work introduces scrydb")]
    public async Task A_recorded_answer_gives_title_address_and_description(string place, int count, string title, string url, string description)
    {
        var search = Search(place, Answers(Fixture(place)));

        var found = await search.SearchAsync("sqlite", Ct);

        Assert.Equal(place, search.Place);
        Assert.Equal(count, found.Count);
        Assert.Equal((title, url), (found[0].Title, found[0].Url));
        Assert.StartsWith(description, found[0].Description);
        Assert.Empty(log.Lines);
    }

    [Theory]
    [InlineData(Hn, "https://hn.algolia.com/api/v1/search?query=a%26b%20%23c%20%22d%22%0Ae&tags=story&hitsPerPage=10")]
    [InlineData(GitHub, "https://api.github.com/search/repositories?q=a%26b%20%23c%20%22d%22%0Ae&per_page=10")]
    [InlineData(Arxiv, "https://export.arxiv.org/api/query?search_query=all%3Aa%26b%20AND%20all%3A%23c%20AND%20all%3A%22d%22%20AND%20all%3Ae&max_results=10")]
    public async Task The_words_are_encoded_in_one_get_with_the_user_agent_and_no_key(string place, string expected)
    {
        var http = Answers(Fixture(place));

        await Search(place, http).SearchAsync("a&b #c \"d\"\ne", Ct);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(expected, request.RequestUri!.AbsoluteUri);
        Assert.Equal(GenericHttpFetch.UserAgent, request.Headers.UserAgent.ToString());
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains("Cookie"));
    }

    [Fact]
    public async Task Hacker_News_newest_first_asks_by_date_and_gives_the_date_of_each_story()
    {
        var http = Answers("""{"hits":[{"title":"A","url":"https://a.dev/x","created_at":"2026-12-24T12:00:00Z"},{"title":"B","url":"https://b.dev/y","created_at":"soon"}]}""");

        var found = await new HackerNewsSearch(new HttpClient(http), time, NullLogger<HackerNewsSearch>.Instance, newestFirst: true).SearchAsync("a", Ct);

        Assert.Equal("/api/v1/search_by_date", Assert.Single(http.Requests).RequestUri!.AbsolutePath);
        Assert.Equal([new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero), null], found.Select(f => f.Published));
    }

    [Fact]
    public async Task The_words_are_cut_to_100_characters_and_blank_words_make_no_request()
    {
        var http = Answers(Fixture(Hn));
        var search = Search(Hn, http);

        Assert.Empty(await search.SearchAsync(" \n ", Ct));
        Assert.Empty(http.Requests);
        await search.SearchAsync(new string('a', 99) + "😀tail", Ct);

        Assert.Contains($"query={new string('a', 99)}&", Assert.Single(http.Requests).RequestUri!.Query);
    }

    public static TheoryData<string, string, HttpStatusCode> BadAnswers()
    {
        var data = new TheoryData<string, string, HttpStatusCode>();
        foreach (var place in new[] { Hn, GitHub, Arxiv })
        {
            data.Add(place, "", HttpStatusCode.OK);
            data.Add(place, place == Arxiv ? "<feed xmlns=\"http://www.w3.org/2005/Atom\"><entry>" : "{\"hits\":[", HttpStatusCode.OK);
            data.Add(place, place == Arxiv ? "<html><body>busy</body></html>" : "{\"message\":\"busy\"}", HttpStatusCode.OK);
            data.Add(place, Fixture(place), HttpStatusCode.TooManyRequests);
            data.Add(place, Fixture(place), HttpStatusCode.Forbidden);
            data.Add(place, Fixture(place), HttpStatusCode.InternalServerError);
            data.Add(place, Fixture(place) + new string(' ', SourceSearch.MaxBytes), HttpStatusCode.OK);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BadAnswers))]
    public async Task A_bad_answer_gives_an_empty_list_one_line_in_the_log_and_no_retry(string place, string body, HttpStatusCode status)
    {
        var http = Answers(body, status);

        Assert.Empty(await Search(place, http).SearchAsync("sqlite", Ct));

        Assert.Single(http.Requests);
        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.StartsWith($"Source search at {place} failed: ", line.Message);
        Assert.DoesNotContain('\n', line.Message);
    }

    [Theory]
    [InlineData(Hn)]
    [InlineData(GitHub)]
    [InlineData(Arxiv)]
    public async Task No_answer_in_10_seconds_gives_an_empty_list_and_one_line_in_the_log(string place)
    {
        var http = new HangingHttp();
        var search = Search(place, http).SearchAsync("sqlite", Ct);
        await http.Sent.Task;

        time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(search.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.Empty(await search);
        Assert.Contains("no answer within 10 s", Assert.Single(log.Lines).Message);
    }

    [Fact]
    public async Task A_cancellation_by_the_caller_throws()
    {
        var http = new HangingHttp();
        using var stop = new CancellationTokenSource();
        var search = Search(Hn, http).SearchAsync("sqlite", stop.Token);
        await http.Sent.Task;

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task A_place_that_fails_does_not_stop_the_others()
    {
        ISourceSearch[] places = [Search(Hn, Answers(Fixture(Hn))), Search(GitHub, Answers("", HttpStatusCode.InternalServerError)), Search(Arxiv, Answers(Fixture(Arxiv)))];
        var counts = new List<int>();

        foreach (var place in places)
        {
            counts.Add((await place.SearchAsync("sqlite", Ct)).Count);
        }

        Assert.Equal([3, 0, 2], counts);
        Assert.Single(log.Lines);
    }

    [Theory]
    [InlineData("<!DOCTYPE feed [<!ENTITY x SYSTEM \"file:///etc/passwd\">]>", "&x;")]
    [InlineData("<!DOCTYPE feed [<!ENTITY x \"inside\">]>", "&x;")]
    public async Task Xml_with_an_entity_is_refused(string doctype, string title)
    {
        var xml = $"{doctype}<feed xmlns=\"http://www.w3.org/2005/Atom\"><entry><title>{title}</title><link rel=\"alternate\" href=\"https://arxiv.org/abs/1\"/></entry></feed>";

        Assert.Empty(await Search(Arxiv, Answers(xml)).SearchAsync("sqlite", Ct));

        Assert.Contains("DTD", Assert.Single(log.Lines).Message);
    }

    [Fact]
    public async Task A_result_with_no_title_or_no_web_address_is_dropped_and_at_most_10_are_given()
    {
        var bad = new[]
        {
            """{"title":"no address","url":null}""", """{"title":"ftp","url":"ftp://example.com/a"}""", """{"title":"script","url":"javascript:alert(1)"}""",
            """{"title":"relative","url":"/a"}""", """{"title":"  ","url":"https://example.com/blank"}""", "7",
        };
        var good = Enumerable.Range(1, 12).Select(i => $$"""{"title":"good {{i}}","url":"http://example.com/{{i}}"}""");

        var found = await Search(Hn, Answers($$"""{"hits":[{{string.Join(',', bad.Concat(good))}}]}""")).SearchAsync("sqlite", Ct);

        Assert.Equal(Enumerable.Range(1, 10).Select(i => $"good {i}"), found.Select(f => f.Title));
    }

    [Fact]
    public async Task A_long_title_and_description_are_cut_and_made_one_line()
    {
        var json = $$"""{"items":[{"full_name":"a\n\u0000b {{new string('t', 300)}}","html_url":"https://github.com/a/b","description":"{{new string('d', 600)}}"},{"full_name":"c/d","html_url":"https://github.com/c/d","description":null}]}""";

        var found = await Search(GitHub, Answers(json)).SearchAsync("sqlite", Ct);

        Assert.Equal("a b " + new string('t', 196), found[0].Title);
        Assert.Equal(new string('d', 500), found[0].Description);
        Assert.Equal("", found[1].Description);
    }

    [Theory]
    [InlineData(Hn, 1)]
    [InlineData(GitHub, 6)]
    [InlineData(Arxiv, 3)]
    public async Task Two_requests_to_a_place_are_apart(string place, int seconds)
    {
        var http = Answers(Fixture(place));
        var search = Search(place, http);
        await search.SearchAsync("one", Ct);

        var second = search.SearchAsync("two", Ct);
        time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
        Assert.Single(http.Requests);
        time.Advance(TimeSpan.FromMilliseconds(1));
        await second;

        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Every_place_connects_through_safe_connect()
    {
        var hosts = new List<string>();
        var connect = new SafeConnect((host, _) =>
        {
            hosts.Add(host);
            return Task.FromResult(new[] { IPAddress.Loopback });
        }, PublicAddress.IsPublic);

        foreach (var place in SourceSearch.All(new FetchOptions(), TimeProvider.System, log, connect))
        {
            Assert.Empty(await place.SearchAsync("sqlite", Ct));
        }

        Assert.Equal(["hn.algolia.com", "api.github.com", "export.arxiv.org"], hosts);
        Assert.Equal(3, log.Lines.Count);
    }
}
