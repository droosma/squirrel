using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Squirrel.Adapters.Postgres;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

public class ApiTests : IClassFixture<ApiTests.Host>
{
    public sealed class Host() : IDisposable
    {
        public WebHostFactory Factory { get; } = new(testAuth: true);

        public void Dispose() => Factory.Dispose();
    }

    private readonly HttpClient client;

    public ApiTests(Host host) => client = host.Factory.Client();

    private static StringContent Body(string id) => new(
        JsonSerializer.Serialize(new { schemaVersion = 1, id, url = "", title = "t", text = "Look https://github.com/o/r", note = "n", capturedAt = "2026-11-27T20:15:30.000Z", client = "pwa/1" }),
        Encoding.UTF8, "application/json");

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user, HttpContent? content = null, (string, string)? header = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        if (header is var (name, value))
        {
            request.Headers.Add(name, value);
        }

        return client.SendAsync(request);
    }

    [Fact]
    public async Task Anonymous_post_is_401_without_location_or_body()
    {
        var response = await Send(HttpMethod.Post, "/api/captures", null, Body(Guid.NewGuid().ToString()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Anonymous_get_is_401_without_location()
    {
        var response = await Send(HttpMethod.Get, "/api/captures", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task Forged_swa_principal_header_is_ignored()
    {
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"identityProvider":"github","userId":"42","userDetails":"x","userRoles":["authenticated"]}"""));

        var response = await Send(HttpMethod.Post, "/api/captures", null, Body(Guid.NewGuid().ToString()), ("x-ms-client-principal", forged));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Logged_in_user_not_on_the_allow_list_is_403()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/captures", "github:43", Body(Guid.NewGuid().ToString()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/captures", "aad:42")).StatusCode);
    }

    [Fact]
    public async Task Allowed_user_creates_then_gets_200_for_a_duplicate_and_finds_it_in_the_list()
    {
        var id = Guid.NewGuid().ToString();

        var created = await Send(HttpMethod.Post, "/api/captures", "github:42", Body(id));
        var duplicate = await Send(HttpMethod.Post, "/api/captures", "github:42", Body(id));
        var list = await Send(HttpMethod.Get, "/api/captures?sourceType=github&pageSize=100", "github:42");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("application/json; charset=utf-8", created.Content.Headers.ContentType!.ToString());
        Assert.Equal($$"""{"id":"{{id}}","status":"captured"}""", await created.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.Equal($$"""{"id":"{{id}}","status":"captured"}""", await duplicate.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var items = JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray();
        Assert.Contains(items, item => item.GetProperty("id").GetString() == id && item.GetProperty("url").GetString() == "https://github.com/o/r");
    }

    [Fact]
    public async Task Invalid_body_and_page_size_are_400()
    {
        var body = await Send(HttpMethod.Post, "/api/captures", "github:42", new StringContent("not json", Encoding.UTF8, "application/json"));
        var pageSize = await Send(HttpMethod.Get, "/api/captures?pageSize=0", "github:42");

        Assert.Equal(HttpStatusCode.BadRequest, body.StatusCode);
        Assert.Contains("invalid-body", await body.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, pageSize.StatusCode);
        Assert.Contains("invalid-page-size", await pageSize.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Me_is_null_when_logged_out()
    {
        var response = await Send(HttpMethod.Get, "/.auth/me", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("""{"clientPrincipal":null}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Me_has_the_swa_shape_when_logged_in()
    {
        var response = await Send(HttpMethod.Get, "/.auth/me", "github:43");

        Assert.Equal(
            """{"clientPrincipal":{"identityProvider":"github","userId":"43","userDetails":"test user","userRoles":["anonymous","authenticated"],"login":{"provider":"github","name":"test user","removed":false}}}""",
            await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/note.html")]
    public async Task App_shell_is_anonymous_html(string path)
    {
        var response = await Send(HttpMethod.Get, path, null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
    }

    [Theory]
    [InlineData("/manifest.webmanifest", "application/manifest+json")]
    [InlineData("/sw.js", "text/javascript")]
    [InlineData("/lib/page.js", "text/javascript")]
    [InlineData("/app.css", "text/css")]
    [InlineData("/icons/icon-192.png", "image/png")]
    [InlineData("/art/1/wood.webp", "image/webp")]
    public async Task Pwa_files_are_anonymous(string path, string mediaType)
    {
        var response = await Send(HttpMethod.Get, path, null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType!.MediaType);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Share_target_without_service_worker_redirects_to_share_lost(string method)
    {
        var response = await Send(new HttpMethod(method), "/share-target", null, method == "POST" ? new FormUrlEncodedContent([new("text", "https://example.com")]) : null);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/index.html?share=lost", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Health_shows_only_the_status_to_an_anonymous_or_unlisted_caller()
    {
        var anonymous = await Send(HttpMethod.Get, "/health", null);
        var unlisted = await Send(HttpMethod.Get, "/health", "github:43");

        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
        Assert.Equal("""{"status":"healthy"}""", await anonymous.Content.ReadAsStringAsync());
        Assert.Equal("""{"status":"healthy"}""", await unlisted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Health_reports_store_queue_and_disk_to_an_allowed_user()
    {
        var response = await Send(HttpMethod.Get, "/health", "github:42");
        var body = await HealthBody.ReadAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("healthy", body.GetProperty("status").GetString());
        Assert.Equal("""{"store":"healthy","queue":"healthy","disk":"healthy"}""", body.GetProperty("checks").GetRawText());
        var disk = body.GetProperty("data").GetProperty("disk");
        Assert.True(disk.GetProperty("freeMegabytes").GetInt64() >= 512);
        Assert.Equal(512, disk.GetProperty("minimumMegabytes").GetInt64());
        Assert.False(body.TryGetProperty("worker", out _));
    }

    [Theory]
    [InlineData("aad")]
    [InlineData("github")]
    [InlineData("google")]
    public async Task Login_with_a_provider_that_is_not_configured_is_404(string provider)
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, $"/.auth/login/{provider}", null)).StatusCode);
    }
}

public class LoginTests
{
    private static WebHostFactory GitHubConfigured(params (string, string?)[] extra) =>
        new("Development", false, [("Auth:GitHub:ClientId", "test-client"), ("Auth:GitHub:ClientSecret", "test-secret"), .. extra]);

    [Fact]
    public async Task Configured_github_login_redirects_to_github_with_the_callback_path()
    {
        using var factory = GitHubConfigured();

        var response = await factory.Client().GetAsync("/.auth/login/github?post_login_redirect_uri=/index.html");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.StartsWith("https://github.com/login/oauth/authorize?", location);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString("https://localhost/signin-github"), location);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Client().GetAsync("/.auth/login/aad")).StatusCode);
    }

    [Theory]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example/")]
    [InlineData("http://localhost/")]
    [InlineData("https://localhost//evil.example/x")]
    public async Task Login_redirect_to_another_origin_is_400(string target)
    {
        using var factory = GitHubConfigured();

        var response = await factory.Client().GetAsync("/.auth/login/github?post_login_redirect_uri=" + Uri.EscapeDataString(target));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    private static async Task<string> Providers(WebHostFactory factory)
    {
        var response = await factory.Client().GetAsync("/.auth/providers");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Providers_lists_github_only()
    {
        using var factory = GitHubConfigured();
        Assert.Equal("""{"providers":["github"]}""", await Providers(factory));
    }

    [Fact]
    public async Task Providers_lists_microsoft_only()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:Microsoft:ClientId", "id"), ("Auth:Microsoft:ClientSecret", "secret"));
        Assert.Equal("""{"providers":["aad"]}""", await Providers(factory));
    }

    [Fact]
    public async Task Providers_lists_both_and_none()
    {
        using var both = GitHubConfigured(("Auth:Microsoft:ClientId", "id"), ("Auth:Microsoft:ClientSecret", "secret"));
        using var none = new WebHostFactory("Production");
        Assert.Equal("""{"providers":["aad","github"]}""", await Providers(both));
        Assert.Equal("""{"providers":[]}""", await Providers(none));
    }

#if DEBUG // a Release build has no fake login (SEC-7)
    [Fact]
    public async Task Providers_lists_both_with_the_fake_login()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:FakeLogin:Enabled", "true"));
        Assert.Equal("""{"providers":["aad","github"]}""", await Providers(factory));
    }
#endif

    [Fact]
    public async Task Configured_microsoft_login_is_enabled()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:Microsoft:ClientId", "id"), ("Auth:Microsoft:ClientSecret", "secret"));
        var schemes = factory.Services.GetRequiredService<IAuthenticationSchemeProvider>();

        Assert.NotNull(await schemes.GetSchemeAsync("aad"));
        Assert.Null(await schemes.GetSchemeAsync("github"));
    }

    [Fact]
    public async Task Provider_needs_both_client_id_and_secret()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:GitHub:ClientId", "id"), ("Auth:Microsoft:ClientSecret", "secret"));

        Assert.Equal(HttpStatusCode.NotFound, (await factory.Client().GetAsync("/.auth/login/github")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Client().GetAsync("/.auth/login/aad")).StatusCode);
    }

    [Fact]
    public async Task Logout_redirects_to_a_local_target_and_rejects_another_origin()
    {
        using var factory = new WebHostFactory();

        var local = await factory.Client().PostAsync("/.auth/logout?post_logout_redirect_uri=/note.html", null);
        var other = await factory.Client().PostAsync("/.auth/logout?post_logout_redirect_uri=https://evil.example/", null);
        var sameHostDoubleSlash = await factory.Client().PostAsync("/.auth/logout?post_logout_redirect_uri=" + Uri.EscapeDataString("https://localhost//evil.example/x"), null);
        var none = await factory.Client().PostAsync("/.auth/logout", null);

        Assert.Equal("/note.html", local.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, sameHostDoubleSlash.StatusCode);
        Assert.Equal("/", none.Headers.Location!.OriginalString);
    }
}

public class FakeLoginTests
{
#if !DEBUG
    [Fact]
    public void A_release_build_has_no_fake_login_and_refuses_the_setting()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:FakeLogin:Enabled", "true"));

        var error = Assert.Throws<InvalidOperationException>(() => factory.Client());
        Assert.Contains("Debug build", error.Message);
        Assert.False(SquirrelAuth.FakeLoginBuilt);
    }
#else
    [Fact]
    public void Fake_login_outside_development_stops_the_app()
    {
        using var factory = new WebHostFactory("Production", false, ("Auth:FakeLogin:Enabled", "true"));

        var error = Assert.Throws<InvalidOperationException>(() => factory.Client());
        Assert.Contains("Auth:FakeLogin:Enabled", error.Message);
    }

    [Fact]
    public async Task Production_without_fake_login_starts_and_has_no_fake_login()
    {
        using var factory = new WebHostFactory("Production");

        Assert.Equal(HttpStatusCode.OK, (await factory.Client().GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Client().GetAsync("/.auth/login/aad")).StatusCode);
    }

    [Fact]
    public async Task Fake_login_sets_a_persistent_secure_cookie_that_the_api_accepts()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:FakeLogin:Enabled", "true"), ("Auth:AllowedUsers", "aad:dev-user"));
        var client = factory.Client();

        var login = await client.GetAsync("/.auth/login/aad?post_login_redirect_uri=/note.html");
        var me = await client.GetStringAsync("/.auth/me");
        var post = await client.PostAsync("/api/captures", new StringContent(
            $$"""{"schemaVersion":1,"id":"{{Guid.NewGuid()}}","text":"https://example.com","capturedAt":"2026-11-28T10:00:00Z","client":"test/1"}""",
            Encoding.UTF8,
            "application/json"));

        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/note.html", login.Headers.Location!.OriginalString);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("squirrel.auth=", cookie);
        Assert.Contains("; secure", cookie);
        Assert.Contains("; samesite=lax", cookie);
        Assert.Contains("; httponly", cookie);
        var expires = DateTimeOffset.Parse(cookie.Split("; expires=")[1].Split(';')[0]);
        Assert.InRange(expires, DateTimeOffset.UtcNow.AddDays(89), DateTimeOffset.UtcNow.AddDays(91));
        Assert.Contains("\"identityProvider\":\"aad\",\"userId\":\"dev-user\",\"userDetails\":\"dev@localhost\"", me);
        Assert.Equal(HttpStatusCode.Created, post.StatusCode);
    }

    [Fact]
    public async Task Fake_login_takes_any_user_and_logout_ends_the_session()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:FakeLogin:Enabled", "true"), ("Auth:AllowedUsers", "aad:dev-user"));
        var client = factory.Client();

        await client.GetAsync("/.auth/login/github?userId=7&userDetails=someone");
        var forbidden = await client.GetAsync("/api/captures");
        var me = await client.GetStringAsync("/.auth/me");
        await client.PostAsync("/.auth/logout", null);
        var afterLogout = await client.GetAsync("/api/captures");

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Contains("\"identityProvider\":\"github\",\"userId\":\"7\",\"userDetails\":\"someone\"", me);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }

    [Fact]
    public async Task Logout_needs_a_post_from_this_site()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:FakeLogin:Enabled", "true"), ("Auth:AllowedUsers", "aad:dev-user"));
        var client = factory.Client();
        await client.GetAsync("/.auth/login/aad");

        var page = await client.GetAsync("/.auth/logout?post_logout_redirect_uri=/note.html");
        var crossSite = new HttpRequestMessage(HttpMethod.Post, "/.auth/logout") { Headers = { { "Origin", "https://evil.example" } } };
        var crossSiteResponse = await client.SendAsync(crossSite);
        var stillIn = await client.GetAsync("/api/captures");
        var sameSite = new HttpRequestMessage(HttpMethod.Post, "/.auth/logout") { Headers = { { "Origin", "https://localhost" } } };
        var sameSiteResponse = await client.SendAsync(sameSite);
        var afterLogout = await client.GetAsync("/api/captures");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("no-store", page.Headers.CacheControl!.ToString());
        Assert.Contains("""<form method="post" action="/.auth/logout?post_logout_redirect_uri=/note.html">""", await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, crossSiteResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stillIn.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, sameSiteResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);
    }
#endif
}

public class HostSetupTests
{
    [Theory]
    [InlineData("Store:Provider", "Sqlite")]
    [InlineData("Store:Provider", null)]
    [InlineData("Queue:Provider", "Kafka")]
    [InlineData("Queue:Provider", null)]
    public void Unknown_or_missing_adapter_stops_the_app(string key, string? value)
    {
        using var factory = new WebHostFactory("Development", false, (key, value));

        var error = Assert.Throws<InvalidOperationException>(() => factory.Client());
        Assert.Contains(key, error.Message);
    }

    [Fact]
    public async Task Health_reports_store_and_queue_to_a_loopback_caller()
    {
        using var factory = new WebHostFactory();

        var (status, body) = await HealthBody.LocalAsync(factory);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("""{"store":"healthy","queue":"healthy","disk":"healthy"}""", body.GetProperty("checks").GetRawText());
    }

    [Fact]
    public async Task Configured_azure_adapters_report_unreachable_as_unhealthy()
    {
        using var factory = new WebHostFactory("Development", false,
            ("Store:Provider", "Cosmos"),
            ("Cosmos:ConnectionString", "AccountEndpoint=https://127.0.0.1:1/;AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw=="),
            ("Cosmos:ConnectionMode", "Gateway"),
            ("Queue:Provider", "StorageQueue"),
            ("Storage:ConnectionString", "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;QueueEndpoint=http://127.0.0.1:1/devstoreaccount1;"));

        var (status, body) = await HealthBody.LocalAsync(factory);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("unhealthy", body.GetProperty("status").GetString());
        Assert.Equal("""{"store":"unhealthy","queue":"unhealthy","disk":"healthy"}""", body.GetProperty("checks").GetRawText());
    }

    [Theory]
    [InlineData("Store:Provider")]
    [InlineData("Queue:Provider")]
    public void Postgres_without_a_connection_string_stops_the_app(string key)
    {
        using var factory = new WebHostFactory("Development", false, (key, "Postgres"));

        var error = Assert.Throws<InvalidOperationException>(() => factory.Client());
        Assert.Contains("'Postgres:ConnectionString'", error.Message);
    }

    [Fact]
    public async Task Configured_postgres_adapters_report_unreachable_as_unhealthy_and_hold_the_data_protection_keys()
    {
        using var factory = new WebHostFactory("Development", false,
            ("Store:Provider", "Postgres"),
            ("Queue:Provider", "Postgres"),
            ("Postgres:ConnectionString", "Host=127.0.0.1;Port=1;Database=squirrel;Timeout=2"),
            ("DataProtection:KeysPath", Path.Combine(Path.GetTempPath(), "squirrel-unused-" + Guid.NewGuid())));

        var (status, body) = await HealthBody.LocalAsync(factory);

        // The worker heartbeat is in the same database, so its check fails too (D37).
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("""{"store":"unhealthy","queue":"unhealthy","migrations":"unhealthy","worker":"unhealthy","disk":"healthy"}""", body.GetProperty("checks").GetRawText());
        Assert.False(body.GetProperty("data").TryGetProperty("queue", out _));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("worker").ValueKind);
        var keys = factory.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        Assert.IsType<EntityFrameworkCoreXmlRepository<SquirrelDbContext>>(keys.XmlRepository);
    }

    [Fact]
    public async Task Disk_below_the_minimum_free_space_is_unhealthy()
    {
        using var factory = new WebHostFactory("Development", false, ("Health:MinimumFreeDiskMegabytes", long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var (status, body) = await HealthBody.LocalAsync(factory);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("unhealthy", body.GetProperty("checks").GetProperty("disk").GetString());
        Assert.Equal(long.MaxValue, body.GetProperty("data").GetProperty("disk").GetProperty("minimumMegabytes").GetInt64());
    }

    [Fact]
    public async Task Data_protection_keys_go_to_the_configured_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "squirrel-keys-" + Guid.NewGuid());
        try
        {
            using var factory = new WebHostFactory("Development", false, ("DataProtection:KeysPath", folder));

            factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("x");

            Assert.NotEmpty(Directory.GetFiles(folder, "key-*.xml"));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}

public class ForwardedHeadersTests
{
    // X-Forwarded-Host decides the app's own origin, so the same-origin check of the logout redirect shows whether the headers counted.
    private static async Task<HttpContext> Logout(WebHostFactory factory, string remoteIp, string target, string? origin = null) =>
        await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
            context.Request.Method = "POST";
            if (origin is not null)
            {
                context.Request.Headers.Origin = origin;
            }

            context.Request.Path = "/.auth/logout";
            context.Request.QueryString = QueryString.Create("post_logout_redirect_uri", target);
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-Host"] = "squirrel.example";
            context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        });

    [Fact]
    public async Task Headers_from_the_known_proxy_count()
    {
        using var factory = new WebHostFactory("Development", false, ("ReverseProxy:KnownProxies:0", "10.0.0.1"));

        var context = await Logout(factory, "10.0.0.1", "https://squirrel.example/list");

        Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.Equal("/list", context.Response.Headers.Location.ToString());
    }

    [Theory]
    [InlineData("https://squirrel.example", StatusCodes.Status302Found)]
    [InlineData("http://localhost", StatusCodes.Status403Forbidden)]
    public async Task The_origin_check_uses_the_forwarded_scheme_and_host(string origin, int expected)
    {
        using var factory = new WebHostFactory("Development", false, ("ReverseProxy:KnownProxies:0", "10.0.0.1"));

        var context = await Logout(factory, "10.0.0.1", "/list", origin);

        Assert.Equal(expected, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("10.0.0.9")]
    [InlineData("::1")]
    [InlineData("127.0.0.1")]
    public async Task Headers_from_an_unknown_address_are_ignored(string remoteIp)
    {
        using var factory = new WebHostFactory("Development", false, ("ReverseProxy:KnownProxies:0", "10.0.0.1"));

        var context = await Logout(factory, remoteIp, "https://squirrel.example/list");

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Without_known_proxies_no_address_is_trusted()
    {
        using var factory = new WebHostFactory();

        var context = await Logout(factory, "127.0.0.1", "https://squirrel.example/list");

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }
}

public class LocalRedirectTests
{
    private static HttpRequest Request()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("squirrel.example");
        return context.Request;
    }

    [Theory]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("/", "/")]
    [InlineData("/note.html?id=1", "/note.html?id=1")]
    [InlineData("https://squirrel.example/list?x=1#top", "/list?x=1#top")]
    [InlineData("https://SQUIRREL.example:443/", "/")]
    public void Same_origin_targets_are_accepted(string? value, string expected)
    {
        Assert.True(SquirrelAuth.TryLocalRedirect(Request(), value, out var target));
        Assert.Equal(expected, target);
    }

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("/\t/evil.example")]
    [InlineData("\\\\evil.example")]
    [InlineData("https://evil.example/")]
    [InlineData("http://squirrel.example/")]
    [InlineData("https://squirrel.example:8443/")]
    [InlineData("https://squirrel.example.evil.example/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("note.html")]
    public void Other_targets_are_rejected(string value)
    {
        Assert.False(SquirrelAuth.TryLocalRedirect(Request(), value, out _));
    }
}

public class MicrosoftUserIdTests
{
    private static System.Security.Claims.ClaimsPrincipal Token(params (string Type, string Value)[] claims) =>
        new(new System.Security.Claims.ClaimsIdentity(claims.Select(c => new System.Security.Claims.Claim(c.Type, c.Value)), "oidc"));

    [Fact]
    public void User_id_is_tenant_id_and_object_id()
    {
        var token = Token(("tid", "9188040d-6c67-4c5b-b112-36a304b66dad"), ("oid", "00000000-0000-0000-0000-000000000001"), ("sub", "pairwise"), ("preferred_username", "me@example.com"));

        Assert.Equal("9188040d-6c67-4c5b-b112-36a304b66dad:00000000-0000-0000-0000-000000000001", SquirrelAuth.MicrosoftUserId(token));
    }

    [Fact]
    public void Missing_tenant_or_object_id_gives_no_user_id()
    {
        Assert.Null(SquirrelAuth.MicrosoftUserId(null));
        Assert.Null(SquirrelAuth.MicrosoftUserId(Token(("oid", "o"))));
        Assert.Null(SquirrelAuth.MicrosoftUserId(Token(("tid", "t"))));
        Assert.Null(SquirrelAuth.MicrosoftUserId(Token(("tid", ""), ("oid", "o"))));
        Assert.Null(SquirrelAuth.MicrosoftUserId(Token(("tid", "t"), ("oid", ""))));
    }
}
