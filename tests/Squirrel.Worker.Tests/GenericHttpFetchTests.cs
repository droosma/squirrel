using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class GenericHttpFetchTests
{
    private static readonly FetchOptions Fast = new() { MinInterval = TimeSpan.Zero, MaxRetryAfter = TimeSpan.FromMilliseconds(10), MaxBytes = 1000 };

    private static (GenericHttpFetch Handler, StubHttp Http) Fetch(Func<HttpRequestMessage, HttpResponseMessage> respond, FetchOptions? options = null)
    {
        var http = new StubHttp(respond);
        return (new GenericHttpFetch(new HttpClient(http), options ?? Fast, TimeProvider.System), http);
    }

    private static PipelineContext Context(string url = "https://example.com/a") => new(Items.New("a", url: url));

    private static string Result(StepOutcome outcome) => JsonSerializer.Serialize(outcome.Result);

    [Fact]
    public async Task Sends_one_get_with_the_honest_user_agent_and_no_cookies()
    {
        var (handler, http) = Fetch(_ => StubHttp.Html("<p>hi</p>"));

        await handler.RunAsync(Context(), CancellationToken.None);

        var request = Assert.Single(http.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Matches(@"^Squirrel/\d+\.\d+\.\d+ \(\+personal archiver\)$", request.Headers.UserAgent.ToString());
        Assert.DoesNotContain("Mozilla", request.Headers.UserAgent.ToString());
        Assert.False(request.Headers.Contains("Cookie"));
    }

    [Fact]
    public void The_http_handler_limits_redirects_and_uses_no_cookies()
    {
        using var handler = GenericHttpFetch.CreateHttpHandler(new FetchOptions { MaxRedirects = 3 });

        Assert.Equal((true, 3, false), (handler.AllowAutoRedirect, handler.MaxAutomaticRedirections, handler.UseCookies));
    }

    [Fact]
    public async Task An_html_page_is_done_and_passed_to_the_next_step()
    {
        var (handler, _) = Fetch(r => StubHttp.Html("<p>héllo</p>"));
        var context = Context();

        var outcome = await handler.RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("""{"statusCode":200,"finalUrl":"https://example.com/a","contentType":"text/html","length":13}""", Result(outcome));
        Assert.Equal("<p>héllo</p>", context.Page!.Html);
    }

    [Fact]
    public async Task The_charset_of_the_content_type_decodes_the_body()
    {
        var (handler, _) = Fetch(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.Latin1.GetBytes("<p>café</p>")) { Headers = { { "Content-Type", "text/html; charset=iso-8859-1" } } },
        });
        var context = Context();

        await handler.RunAsync(context, CancellationToken.None);

        Assert.Equal("<p>café</p>", context.Page!.Html);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData((HttpStatusCode)451)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task A_blocked_fetch_is_needs_extractor(HttpStatusCode status)
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("blocked", status: status));

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal((StepStatus.NeedsExtractor, $"Blocked: HTTP {(int)status}."), (outcome.Status, outcome.Error));
        Assert.Contains($"\"statusCode\":{(int)status}", Result(outcome));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task A_missing_page_fails(HttpStatusCode status)
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("", status: status));

        Assert.Equal(StepStatus.Failed, (await handler.RunAsync(Context(), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task A_server_error_throws_so_the_worker_retries()
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("", status: HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<HttpRequestException>(() => handler.RunAsync(Context(), CancellationToken.None));
    }

    [Fact]
    public async Task A_429_is_retried_once()
    {
        var calls = 0;
        var (handler, http) = Fetch(_ => ++calls == 1 ? StubHttp.Html("", status: HttpStatusCode.TooManyRequests) : StubHttp.Html("<p>ok</p>"));

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task A_second_429_is_needs_extractor_without_a_third_request()
    {
        var (handler, http) = Fetch(_ => StubHttp.Html("", status: HttpStatusCode.TooManyRequests));

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal((StepStatus.NeedsExtractor, "Blocked: HTTP 429."), (outcome.Status, outcome.Error));
        Assert.Equal(2, http.Requests.Count);
    }

    [Theory]
    [InlineData("https://www.instagram.com/accounts/login/?next=%2Freel%2Fx")]
    [InlineData("https://example.com/login")]
    [InlineData("https://example.com/signin.html")]
    public async Task A_redirect_to_a_login_page_is_needs_extractor(string finalUrl)
    {
        var (handler, _) = Fetch(_ =>
        {
            var response = StubHttp.Html("<form>log in</form>");
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, finalUrl);
            return response;
        });

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("Redirected to a login page", outcome.Error);
    }

    [Fact]
    public async Task A_path_that_only_contains_login_is_not_a_login_page()
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("<p>x</p>"));

        Assert.Equal(StepStatus.Done, (await handler.RunAsync(Context("https://example.com/blog/loginless-design"), CancellationToken.None)).Status);
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("image/jpeg")]
    [InlineData("application/json")]
    public async Task Content_that_is_not_html_is_needs_extractor(string contentType)
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("x", contentType));

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal((StepStatus.NeedsExtractor, $"Content type '{contentType}' is not HTML."), (outcome.Status, outcome.Error));
    }

    [Fact]
    public async Task A_page_larger_than_the_limit_is_needs_extractor()
    {
        var (handler, _) = Fetch(_ => StubHttp.Html(new string('x', 1001)));

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal((StepStatus.NeedsExtractor, "The page is larger than 1000 bytes."), (outcome.Status, outcome.Error));
    }

    [Fact]
    public async Task Requests_keep_the_minimum_interval()
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("<p>x</p>"), new FetchOptions { MinInterval = TimeSpan.FromMilliseconds(300) });
        var clock = Stopwatch.StartNew();

        await handler.RunAsync(Context(), CancellationToken.None);
        await handler.RunAsync(Context(), CancellationToken.None);

        Assert.True(clock.ElapsedMilliseconds >= 250, $"Two requests took {clock.ElapsedMilliseconds} ms.");
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://example.com", true)]
    [InlineData("ftp://example.com", false)]
    public void Can_handle_http_and_https_urls(string url, bool expected) =>
        Assert.Equal(expected, new GenericHttpFetch(new HttpClient(), Fast, TimeProvider.System).CanHandle(Items.New("a", url: url)));
}
