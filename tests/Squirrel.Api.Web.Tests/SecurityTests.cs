using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>SEC-2 to SEC-5: redirect targets, the /api guards (caller, origin, content type, size) and the security headers.</summary>
public partial class SecurityTests : IClassFixture<SecurityTests.Host>
{
    public sealed class Host : IDisposable
    {
        public WebHostFactory Factory { get; } = new("Development", true, ("Auth:ExtensionOrigins", "chrome-extension://abcdefghijklmnop/, moz-extension://1234"));

        public void Dispose() => Factory.Dispose();
    }

    private readonly HttpClient client;

    public SecurityTests(Host host) => client = host.Factory.Client();

    private static string Capture() =>
        $$"""{"schemaVersion":2,"id":"{{Guid.NewGuid()}}","text":"https://example.com/x","capturedAt":"2026-11-29T10:00:00Z","client":"test/1"}""";

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user, HttpContent? content, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        return client.SendAsync(request);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/note.html?x=1#y", "/note.html?x=1#y")]
    [InlineData("https://localhost/index.html", "/index.html")]
    [InlineData("https://localhost/%2F/evil.example/x", "/%2F/evil.example/x")]
    [InlineData("//evil.example/x", null)]
    [InlineData("/\\evil.example/x", null)]
    [InlineData("https://localhost//evil.example/x", null)]
    [InlineData("https://localhost:443//evil.example", null)]
    [InlineData("https://evil.example/", null)]
    [InlineData("/\t/evil.example", null)]
    public void A_redirect_target_must_be_a_path_on_this_site(string value, string? expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost");

        var ok = SquirrelAuth.TryLocalRedirect(context.Request, value, out var target);

        Assert.Equal(expected is not null, ok);
        if (expected is not null)
        {
            Assert.Equal(expected, target);
        }
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=x")]
    public async Task A_post_body_that_is_not_json_is_415(string contentType)
    {
        var content = new StringContent(Capture());
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);

        var response = await Send(HttpMethod.Post, "/api/captures", "github:42", content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Contains("\"error\":\"unsupported-media-type\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_patch_body_that_is_not_json_is_415_and_an_empty_reprocess_body_needs_no_content_type()
    {
        var patch = await Send(HttpMethod.Patch, "/api/captures/x", "github:42", new StringContent("""{"note":"n"}"""));
        var reprocess = await Send(HttpMethod.Post, "/api/captures/missing/reprocess", "github:42", null);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, patch.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, reprocess.StatusCode);
    }

    [Theory]
    [InlineData("https://localhost", HttpStatusCode.Created)]
    [InlineData("chrome-extension://abcdefghijklmnop", HttpStatusCode.Created)]
    [InlineData("moz-extension://1234", HttpStatusCode.Created)]
    [InlineData("https://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("https://sub.localhost", HttpStatusCode.Forbidden)]
    [InlineData("http://localhost", HttpStatusCode.Forbidden)]
    [InlineData("chrome-extension://otherextension", HttpStatusCode.Forbidden)]
    [InlineData("null", HttpStatusCode.Forbidden)]
    public async Task A_post_needs_this_site_or_a_configured_extension_as_origin(string origin, HttpStatusCode expected)
    {
        var response = await Send(HttpMethod.Post, "/api/captures", "github:42", Json(Capture()), ("Origin", origin));

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Forbidden)
        {
            Assert.Contains("\"error\":\"forbidden-origin\"", await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("same-origin", HttpStatusCode.Created)]
    [InlineData("none", HttpStatusCode.Created)]
    [InlineData("same-site", HttpStatusCode.Forbidden)]
    [InlineData("cross-site", HttpStatusCode.Forbidden)]
    public async Task Without_origin_sec_fetch_site_decides(string site, HttpStatusCode expected)
    {
        var response = await Send(HttpMethod.Post, "/api/captures", "github:42", Json(Capture()), ("Sec-Fetch-Site", site));

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("same-origin", HttpStatusCode.Created)]
    [InlineData("same-site", HttpStatusCode.Forbidden)]
    [InlineData("cross-site", HttpStatusCode.Forbidden)]
    [InlineData(null, HttpStatusCode.Forbidden)]
    public async Task Origin_null_passes_only_with_sec_fetch_site_same_origin(string? site, HttpStatusCode expected)
    {
        (string, string)[] headers = site is null ? [("Origin", "null")] : [("Origin", "null"), ("Sec-Fetch-Site", site)];

        var response = await Send(HttpMethod.Post, "/api/captures", "github:42", Json(Capture()), headers);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Delete_and_patch_check_the_origin_too_and_get_does_not()
    {
        var delete = await Send(HttpMethod.Delete, "/api/captures/x", "github:42", null, ("Origin", "https://evil.example"));
        var patch = await Send(HttpMethod.Patch, "/api/captures/x", "github:42", Json("{}"), ("Origin", "https://evil.example"));
        var get = await Send(HttpMethod.Get, "/api/tags", "github:42", null, ("Origin", "https://evil.example"));

        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, patch.StatusCode);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
    }

    [Fact]
    public async Task The_caller_is_checked_before_origin_content_type_and_size()
    {
        var large = new ByteArrayContent(new byte[RequestGuards.MaxApiBodyBytes + 1]);
        large.Headers.ContentType = new("text/plain");

        var anonymous = await Send(HttpMethod.Post, "/api/captures", null, large, ("Origin", "https://evil.example"));
        var unlisted = await Send(HttpMethod.Post, "/api/captures", "github:43", new StringContent("x"), ("Origin", "https://evil.example"));

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("", await anonymous.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, unlisted.StatusCode);
        Assert.Equal("", await unlisted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_body_larger_than_the_limit_is_413()
    {
        var declared = await Send(HttpMethod.Post, "/api/captures", "github:42", Json(new string(' ', (int)RequestGuards.MaxApiBodyBytes) + Capture()));
        var streamed = await Send(HttpMethod.Post, "/api/captures", "github:42", new UnknownLengthJson(new string(' ', (int)RequestGuards.MaxApiBodyBytes) + Capture()));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);
        Assert.Contains("\"error\":\"body-too-large\"", await declared.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, streamed.StatusCode);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/sw.js")]
    [InlineData("/app.css")]
    [InlineData("/api/captures")]
    [InlineData("/.auth/me")]
    public async Task Every_response_has_the_security_headers(string path)
    {
        var response = await Send(HttpMethod.Get, path, null, null);

        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self';", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.DoesNotContain("unsafe-inline", csp);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("same-origin", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
    }

    /// <summary>The CSP allows no inline script, inline style or event handler attribute, so the PWA's HTML must have none.</summary>
    [Fact]
    public void The_pwa_html_has_no_inline_script_style_or_event_handler()
    {
        var web = Path.Combine(AppContext.BaseDirectory, "../../../../../web");
        var pages = Directory.GetFiles(web, "*.html");
        Assert.NotEmpty(pages);
        foreach (var page in pages)
        {
            var html = File.ReadAllText(page);
            Assert.DoesNotMatch(InlineScript(), html);
            Assert.DoesNotMatch(InlineStyle(), html);
        }
    }

    [GeneratedRegex(@"<script(?![^>]*\bsrc=)[^>]*>|\son[a-z]+\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScript();

    [GeneratedRegex(@"<style\b|\sstyle\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineStyle();

    /// <summary>JSON content without a Content-Length, so the host must stop reading at the limit itself.</summary>
    private sealed class UnknownLengthJson : HttpContent
    {
        private readonly byte[] bytes;

        public UnknownLengthJson(string json)
        {
            bytes = Encoding.UTF8.GetBytes(json);
            Headers.ContentType = new("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
