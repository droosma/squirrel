using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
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
    public void The_http_handler_follows_no_redirects_and_uses_no_cookies_no_proxy_and_the_address_check()
    {
        using var handler = GenericHttpFetch.CreateHttpHandler(new FetchOptions());

        Assert.Equal((false, false, false), (handler.AllowAutoRedirect, handler.UseCookies, handler.UseProxy));
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task A_redirect_is_followed_relative_to_the_current_url()
    {
        var (handler, http) = Fetch(r => r.RequestUri!.AbsolutePath == "/a" ? Redirect("/b?x=1") : StubHttp.Html("<p>b</p>"));
        var context = Context();

        var outcome = await handler.RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(["https://example.com/a", "https://example.com/b?x=1"], http.Requests.Select(r => r.RequestUri!.AbsoluteUri));
        Assert.Contains("\"finalUrl\":\"https://example.com/b?x=1\"", Result(outcome));
        Assert.Equal(new Uri("https://example.com/b?x=1"), context.Page!.FinalUrl);
    }

    [Fact]
    public async Task More_redirects_than_the_limit_is_needs_extractor()
    {
        var count = 0;
        var (handler, http) = Fetch(_ => Redirect($"/r{++count}"), new FetchOptions { MinInterval = TimeSpan.Zero, MaxRedirects = 2 });

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal((StepStatus.NeedsExtractor, "Blocked: HTTP 302."), (outcome.Status, outcome.Error));
        Assert.Equal(3, http.Requests.Count);
    }

    [Fact]
    public async Task A_redirect_to_another_scheme_is_not_followed()
    {
        var (handler, http) = Fetch(_ => Redirect("file:///etc/passwd"));

        Assert.Equal(StepStatus.NeedsExtractor, (await handler.RunAsync(Context(), CancellationToken.None)).Status);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task An_unsupported_charset_falls_back_to_utf8()
    {
        var (handler, _) = Fetch(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("<p>café</p>")) { Headers = { { "Content-Type", "text/html; charset=utf-7" } } },
        });
        var context = Context();

        await handler.RunAsync(context, CancellationToken.None);

        Assert.Equal("<p>café</p>", context.Page!.Html);
    }

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://127.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0177.0.0.1/")]
    [InlineData("http://0x7f000001/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://10.1.2.3/")]
    [InlineData("http://172.16.0.1/")]
    [InlineData("http://192.168.1.1:8080/admin")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://224.0.0.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::]/")]
    [InlineData("http://[fd00::1]/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[ff02::1]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://[::ffff:a9fe:a9fe]/")]
    [InlineData("http://[2002:a00:1::]/")]
    public async Task A_url_with_a_non_public_address_fails_without_a_request(string url)
    {
        var (handler, http) = Fetch(_ => StubHttp.Html("<p>secret</p>"));

        var outcome = await handler.RunAsync(Context(url), CancellationToken.None);

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("blocked-address: ", outcome.Error);
        Assert.Empty(http.Requests);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[::1]:8080/")]
    [InlineData("http://2130706433/")]
    public async Task A_redirect_from_a_public_to_a_non_public_address_fails_after_one_request(string target)
    {
        var (handler, http) = Fetch(_ => Redirect(target));

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.StartsWith("blocked-address: ", outcome.Error);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Allow_private_addresses_fetches_a_private_address()
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("<p>lan</p>"), new FetchOptions { MinInterval = TimeSpan.Zero, AllowPrivateAddresses = true });

        Assert.Equal(StepStatus.Done, (await handler.RunAsync(Context("http://192.168.1.1/"), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task One_timeout_covers_the_body_read()
    {
        var (handler, _) = Fetch(
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = Stalled() },
            new FetchOptions { MinInterval = TimeSpan.Zero, Timeout = TimeSpan.FromMilliseconds(200) });

        var error = await Assert.ThrowsAsync<TimeoutException>(() => handler.RunAsync(Context(), CancellationToken.None));
        Assert.Contains("example.com", error.Message);
    }

    [Fact]
    public async Task Cancellation_by_the_worker_is_not_a_timeout()
    {
        var (handler, _) = Fetch(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = Stalled() });
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.RunAsync(Context(), stop.Token));
        Assert.True(stop.IsCancellationRequested, error.Message);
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
    public async Task A_NUL_character_in_the_body_is_removed()
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("<p>a\0b</p>"));
        var context = Context();

        await handler.RunAsync(context, CancellationToken.None);

        Assert.Equal("<p>ab</p>", context.Page!.Html);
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
    [InlineData("text/html; charset=windows-1252", "3C703E803C2F703E", "<p>€</p>")]
    [InlineData("text/html", "<meta charset=\"shift_jis\">|82A0", "<meta charset=\"shift_jis\">あ")]
    [InlineData("text/html", "<meta http-equiv=\"Content-Type\" content=\"text/html; charset=windows-1251\">|C4", "<meta http-equiv=\"Content-Type\" content=\"text/html; charset=windows-1251\">Д")]
    [InlineData("text/html; charset=utf-8", "<meta charset=latin1>|C3A9", "<meta charset=latin1>é")]
    [InlineData("text/html; charset=windows-1252", "EFBBBFC3A9", "é")]
    public async Task The_header_charset_then_the_meta_charset_decodes_the_body_and_a_bom_wins(string contentType, string body, string expected)
    {
        // body: hex bytes, or "ascii text|hex bytes".
        var parts = body.Split('|');
        byte[] bytes = parts.Length == 2 ? [.. Encoding.ASCII.GetBytes(parts[0]), .. Convert.FromHexString(parts[1])] : Convert.FromHexString(body);
        var (handler, _) = Fetch(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes) { Headers = { { "Content-Type", contentType } } },
        });
        var context = Context();

        await handler.RunAsync(context, CancellationToken.None);

        Assert.Equal(expected, context.Page!.Html);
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
        var (handler, _) = Fetch(r => r.RequestUri!.AbsoluteUri == "https://example.com/a" ? Redirect(finalUrl) : StubHttp.Html("<form>log in</form>"));

        var outcome = await handler.RunAsync(Context(), CancellationToken.None);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("Redirected to a login page", outcome.Error);
    }

    [Fact]
    public async Task A_direct_200_at_a_login_like_path_is_fetched()
    {
        var (handler, _) = Fetch(_ => StubHttp.Html("<p>docs</p>"));

        Assert.Equal(StepStatus.Done, (await handler.RunAsync(Context("https://example.com/docs/login"), CancellationToken.None)).Status);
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
        var time = new FakeTimeProvider();
        var handler = new GenericHttpFetch(new HttpClient(new StubHttp(_ => StubHttp.Html("<p>x</p>"))), new FetchOptions { MinInterval = TimeSpan.FromMilliseconds(300) }, time);

        await handler.RunAsync(Context(), CancellationToken.None);
        var second = handler.RunAsync(Context(), CancellationToken.None);
        time.Advance(TimeSpan.FromMilliseconds(299));
        Assert.False(second.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(1));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://example.com", true)]
    [InlineData("ftp://example.com", false)]
    public void Can_handle_http_and_https_urls(string url, bool expected) =>
        Assert.Equal(expected, new GenericHttpFetch(new HttpClient(), Fast, TimeProvider.System).CanHandle(Items.New("a", url: url)));

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    /// <summary>A body that never ends: the read waits until it is cancelled.</summary>
    private static StreamContent Stalled() => new(new StalledStream()) { Headers = { { "Content-Type", "text/html" } } };

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
