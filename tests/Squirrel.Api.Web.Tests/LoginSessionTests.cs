using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The sessions of a user with more than one login (capture contract v29, "Sign-in"). The user is aad:tid:oid, whose own session is a
/// cookie of the previous release; the other login is github:77, which signs in through the real GitHub handler with a fake GitHub
/// behind it. A Release build has no fake login.
/// </summary>
public sealed class LoginSessionTests : IDisposable
{
    private static readonly ItemOwner Me = new("aad", "tid:oid");
    private static readonly IReadOnlySet<string> Both = new HashSet<string> { "github", "aad" };

    private readonly FakeTimeProvider time = new(DateTimeOffset.UtcNow);
    private readonly UserAccessTests.SwitchStore store;
    private readonly List<IDisposable> disposables = [];

    public LoginSessionTests() => store = new(time);

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }
    }

    private WebApplicationFactory<Program> Host()
    {
        var factory = new WebHostFactory("Development", false,
            ("Auth:AllowedUsers", "aad:tid:oid"), ("Auth:Owner", "aad:tid:oid"),
            ("Auth:GitHub:ClientId", "id"), ("Auth:GitHub:ClientSecret", "secret"),
            ("Auth:Microsoft:ClientId", "id"), ("Auth:Microsoft:ClientSecret", "secret"));
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<IUserStore>(store);
            services.AddSingleton<IUserLogins>(store);
            // The in-memory setup store needs the in-memory user store itself; these tests do not use setup.
            services.AddSingleton<ISetupStore>(new Squirrel.Adapters.InMemorySetupStore(time, new(), new()));
            services.PostConfigure<GitHubAuthenticationOptions>("github", options =>
                options.Backchannel = new HttpClient(new SetupClaimTests.FakeGitHub()));
        }));
        disposables.Add(factory);
        disposables.Add(host);
        return host;
    }

    private HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        disposables.Add(client);
        return client;
    }

    /// <summary>The session of the user's own login.</summary>
    private HttpClient Own(WebApplicationFactory<Program> host)
    {
        var client = Client(host);
        client.DefaultRequestHeaders.Add("Cookie", CookieOfPreviousRelease(host));
        return client;
    }

    private async Task<HttpClient> SignInAtGitHub(WebApplicationFactory<Program> host) => (await SignInWithCookie(host)).Client;

    private static Task Reload(WebApplicationFactory<Program> host) => host.Services.GetRequiredService<UserAccess>().ReloadAsync(default);

    private async Task AddLogin(WebApplicationFactory<Program> host, string provider, string loginId)
    {
        Assert.Equal(LoginChange.Done, await store.AddAsync(new UserLogin(provider, loginId, Me, null, time.GetUtcNow(), false), default));
        await Reload(host);
    }

    private async Task RemoveLogin(WebApplicationFactory<Program> host, string provider)
    {
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(LoginChange.Done, await store.RemoveAsync(Me, provider, Both, default));
    }

    private static async Task<JsonElement> Principal(HttpClient client) =>
        JsonDocument.Parse(await client.GetStringAsync("/.auth/me")).RootElement.GetProperty("clientPrincipal");

    private static Task<HttpResponseMessage> Post(HttpClient client, string path, string json) =>
        client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));

    [Fact]
    public async Task A_session_of_an_added_login_has_the_items_the_role_and_the_tokens_of_the_user()
    {
        var host = Host();
        var first = Own(host);
        await Reload(host);
        Assert.Equal(HttpStatusCode.Created, (await Post(first, "/api/captures",
            """{"schemaVersion":2,"id":"a2b3c4d5-0000-4000-8000-000000000001","url":"https://example.com/a","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Post(first, "/api/tokens", """{"name":"mine"}""")).StatusCode);
        await store.FillLoginAsync("aad", "tid:oid", "octo@outlook.com", default);
        await AddLogin(host, "github", "77");

        var added = await SignInAtGitHub(host);

        foreach (var path in new[] { "/api/captures", "/api/tokens", "/api/users" })
        {
            var response = await added.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal((await first.GetStringAsync(path)).Replace("\"lastUsedAt\"", ""), (await response.Content.ReadAsStringAsync()).Replace("\"lastUsedAt\"", ""));
        }

        Assert.Contains("example.com", await added.GetStringAsync("/api/captures"));
        Assert.Equal(
            """{"identityProvider":"aad","userId":"tid:oid","userDetails":"octo@outlook.com","userRoles":["anonymous","authenticated","admin"],"login":{"provider":"github","name":"octocat","removed":false}}""",
            (await Principal(added)).GetRawText());
        Assert.Equal("aad", (await Principal(first)).GetProperty("login").GetProperty("provider").GetString());
    }

    [Theory]
    [InlineData("github", "77", "octocat")] // an added login
    [InlineData("aad", "tid:oid", "old")] // the first login, whose key the user still has
    public async Task A_session_of_a_removed_login_is_refused_on_every_route_and_its_socket_closes(string provider, string loginId, string name)
    {
        var host = Host();
        await Reload(host);
        await AddLogin(host, "github", "77");
        var own = Own(host);
        var (added, addedCookie) = await SignInWithCookie(host);
        var first = provider == "aad";
        var (client, other) = first ? (own, added) : (added, own);
        var cookie = first ? CookieOfPreviousRelease(host) : addedCookie;
        var sockets = host.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request => request.Headers.Cookie = cookie;
        using var socket = await sockets.ConnectAsync(new Uri("wss://localhost/api/live"), default);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/captures")).StatusCode);

        await RemoveLogin(host, provider);

        // The next read of the users and logins: advance the clock until the socket closes.
        var closed = socket.ReceiveAsync(new byte[4096], default);
        using var limit = new CancellationTokenSource(10000);
        while (!closed.IsCompleted)
        {
            time.Advance(LiveProgressHub.Interval);
            await Task.Delay(20, limit.Token);
        }

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, (await closed).CloseStatus);
        await Reload(host);
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/", StringComparison.Ordinal)
                && e.RoutePattern.RawText is not ("/api/health" or "/api/access-request"))
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(method => (Method: method, Path: System.Text.RegularExpressions.Regex.Replace(e.RoutePattern.RawText!, @"\{[^}]+\}", "x"))))
            .ToList();
        Assert.True(routes.Count > 40, $"{routes.Count} routes");
        foreach (var (method, path) in routes)
        {
            var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {path}: {response.StatusCode}");
        }

        var me = await Principal(client);
        Assert.Equal((provider, loginId, name, """["anonymous","authenticated"]""", true),
            (me.GetProperty("identityProvider").GetString(), me.GetProperty("userId").GetString(), me.GetProperty("userDetails").GetString(),
                me.GetProperty("userRoles").GetRawText(), me.GetProperty("login").GetProperty("removed").GetBoolean()));
        Assert.Equal("""{"status":"removed"}""", await client.GetStringAsync("/api/access-request"));
        var asked = await Post(client, "/api/access-request", "{}");
        Assert.Equal(HttpStatusCode.Conflict, asked.StatusCode);
        Assert.Contains("login-removed", await asked.Content.ReadAsStringAsync());
        Assert.Single(await store.ListAsync(default));
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/captures")).StatusCode);
    }

    [Fact]
    public async Task A_login_that_is_added_again_opens_the_user_for_a_new_sign_in_only()
    {
        var host = Host();
        await Reload(host);
        await AddLogin(host, "github", "77");
        var old = await SignInAtGitHub(host);
        await RemoveLogin(host, "github");
        time.Advance(TimeSpan.FromMinutes(1));
        await AddLogin(host, "github", "77");

        var fresh = await SignInAtGitHub(host);

        Assert.Equal(HttpStatusCode.Forbidden, (await old.GetAsync("/api/captures")).StatusCode);
        Assert.True((await Principal(old)).GetProperty("login").GetProperty("removed").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync("/api/captures")).StatusCode);
    }

    private static CookieAuthenticationOptions CookieOptions(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);

    /// <summary>The login cookie of the previous release: provider, user id and name only.</summary>
    private string CookieOfPreviousRelease(WebApplicationFactory<Program> host)
    {
        var options = CookieOptions(host);
        var properties = new AuthenticationProperties { IssuedUtc = time.GetUtcNow(), ExpiresUtc = time.GetUtcNow() + SquirrelAuth.CookieLifetime };
        var ticket = new AuthenticationTicket(SquirrelAuth.Principal(Me.Provider, Me.UserId, "old"), properties, CookieAuthenticationDefaults.AuthenticationScheme);
        return $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
    }

    [Fact]
    public async Task A_cookie_of_the_previous_release_works_until_its_login_is_removed()
    {
        var host = Host();
        await Reload(host);
        var client = Own(host);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/captures")).StatusCode);
        var me = await Principal(client);
        Assert.Equal(("tid:oid", """{"provider":"aad","name":"old","removed":false}"""), (me.GetProperty("userId").GetString(), me.GetProperty("login").GetRawText()));

        await AddLogin(host, "github", "77");
        await RemoveLogin(host, "aad");
        await Reload(host);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/captures")).StatusCode);
    }

    /// <summary>Signs in as github:77 and returns the client and its login cookie.</summary>
    private async Task<(HttpClient Client, string Cookie)> SignInWithCookie(WebApplicationFactory<Program> host)
    {
        var client = Client(host);
        var challenge = await client.GetAsync("/.auth/login/github");
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
        var response = await client.GetAsync($"/signin-github?code=77&state={Uri.EscapeDataString(state)}");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var options = CookieOptions(host);
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(options.Cookie.Name + "=", StringComparison.Ordinal));
        return (client, cookie.Split(';')[0]);
    }

    private static System.Security.Claims.ClaimsPrincipal Read(WebApplicationFactory<Program> host, string cookie)
    {
        var options = CookieOptions(host);
        return options.TicketDataFormat.Unprotect(cookie[(options.Cookie.Name!.Length + 1)..])!.Principal;
    }

    [Fact]
    public async Task A_sign_in_puts_the_user_of_the_login_in_the_cookie_and_stores_the_name_with_the_login()
    {
        var host = Host();
        await Reload(host);
        await AddLogin(host, "github", "77");

        var (client, value) = await SignInWithCookie(host);
        var cookie = Read(host, value);

        Assert.Equal(Me.UserId, SquirrelAuth.Caller(cookie)!.UserId);
        Assert.Equal("77", Assert.IsType<SessionCaller>(SquirrelAuth.Caller(cookie)).Login.UserId);
        Assert.Equal("octocat", (await store.FindAsync("github", "77", Both, default))!.Name);
        // Only the first login of a user names it.
        Assert.Null(Assert.Single(await store.ListAsync(default)).Login);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/captures")).StatusCode);
    }

    [Fact]
    public async Task A_failed_lookup_at_sign_in_gives_no_access_until_the_logins_are_read()
    {
        var host = Host();
        await Reload(host);
        await AddLogin(host, "github", "77");
        store.FailLogins = true;
        await Reload(host);

        var (client, value) = await SignInWithCookie(host);
        var cookie = Read(host, value);

        Assert.Equal("77", SquirrelAuth.Caller(cookie)!.UserId);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/captures")).StatusCode);

        store.FailLogins = false;
        await Reload(host);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/captures")).StatusCode);
    }
}
