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
public sealed class LoginSessionTests : LoginHost
{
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
