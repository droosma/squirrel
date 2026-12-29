using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Squirrel.Adapters;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The routes under /api/logins and the sign-in that adds a login (capture contract v29, "Logins of a user"). The caller is aad:tid:oid;
/// the accounts are GitHub ids, which the fake GitHub takes from the code.
/// </summary>
public sealed class LoginRouteTests : LoginHost
{
    private static readonly ItemOwner Other = new("github", "88");

    private bool failMerge;

    private Func<Task>? beforeMerge;

    /// <summary>The host with a user data store that really merges, on the user store of these tests.</summary>
    private WebApplicationFactory<Program> Merging(string owner = "aad:tid:oid") => Host(owner, services =>
        services.AddSingleton<IUserDataStore>(sp => new FailingMerge(new InMemoryUserDataStore(sp.GetRequiredService<InMemoryCaptureStore>(),
            sp.GetRequiredService<InMemoryKnowledgeStore>(), (InMemoryReadingQueueStore)sp.GetRequiredService<IReadingQueueStore>(),
            (InMemoryAskStore)sp.GetRequiredService<IAskStore>(), (InMemoryResearchStore)sp.GetRequiredService<IResearchStore>(),
            (InMemoryAccessTokenStore)sp.GetRequiredService<IAccessTokenStore>(), (InMemoryLearningStore)sp.GetRequiredService<ILearningStore>(),
            (InMemoryVaultStore)sp.GetRequiredService<IVaultStore>(), null, store.Inner, time), () => failMerge, () => beforeMerge?.Invoke() ?? Task.CompletedTask)));

    private async Task AddUser(WebApplicationFactory<Program> host, ItemOwner key, UserRole role = UserRole.User, UserStatus status = UserStatus.Active)
    {
        Assert.True(await store.AddAsync(new AppUser(key.Provider, key.UserId, "user-" + key.UserId, null, role, status, time.GetUtcNow()), default));
        await Reload(host);
    }

    private static async Task<string> Ticket(HttpClient client, string provider = "github")
    {
        var response = await client.PostAsync($"/api/logins/{provider}", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Matches($$"""^\{"url":"/\.auth/login/{{provider}}\?add=[0-9a-f]{32}"\}$""", body);
        return body.Split('"')[3];
    }

    /// <summary>Goes to the provider with the login address, and gives the state that comes back with the browser.</summary>
    private static async Task<string> Challenge(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal("github.com", response.Headers.Location!.Host);
        return QueryHelpers.ParseQuery(response.Headers.Location.Query)["state"].ToString();
    }

    private static async Task<string> Return(HttpClient client, string state, string id)
    {
        var response = await client.GetAsync($"/signin-github?code={id}&state={Uri.EscapeDataString(state)}");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // The answer never signs the browser in as the account of the provider.
        Assert.DoesNotContain(response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [],
            c => c.StartsWith("squirrel.auth=", StringComparison.Ordinal));
        return response.Headers.Location!.OriginalString;
    }

    /// <summary>The whole flow of the app: a ticket, the provider and back.</summary>
    private static async Task<string> Add(HttpClient client, string id) => await Return(client, await Challenge(client, await Ticket(client)), id);

    private static string Landing(string result) => $"/settings.html?login={result}#logins";

    private static async Task<(HttpStatusCode, string)> Answer(Task<HttpResponseMessage> sent)
    {
        var response = await sent;
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertError(Task<HttpResponseMessage> sent, HttpStatusCode status, string error)
    {
        var (code, body) = await Answer(sent);
        Assert.Equal(status, code);
        Assert.Contains($"\"error\":\"{error}\"", body);
    }

    private static Task<HttpResponseMessage> Capture(HttpClient client, string id, string url) => Post(client, "/api/captures",
        $$"""{"schemaVersion":2,"id":"{{id}}","url":"{{url}}","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""");

    private async Task<bool> IsLoginOf(string id, ItemOwner user) =>
        await store.FindAsync("github", id, Both, default) is { Removed: false } login && login.User == user;

    [Fact]
    public async Task A_new_account_is_added_listed_and_removed_again_and_the_last_login_stays()
    {
        var host = Host();
        await Reload(host);
        var me = SignedInNow(host);
        var (status, body) = await Answer(me.GetAsync("/api/logins"));
        Assert.Equal(HttpStatusCode.OK, status);
        var at = CaptureValidator.FormatTimestamp((await store.ListAsync(default))[0].CreatedAt);
        Assert.Equal($$"""{"logins":[{"provider":"aad","name":null,"addedAt":"{{at}}","current":true,"removable":false}],"available":["github"]}""", body);

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(Landing("added"), await Add(me, "77"));

        var listed = await me.GetAsync("/api/logins");
        Assert.True(listed.Headers.CacheControl!.NoStore);
        var added = CaptureValidator.FormatTimestamp(time.GetUtcNow());
        Assert.Equal(
            $$"""{"logins":[{"provider":"aad","name":null,"addedAt":"{{at}}","current":true,"removable":true},{"provider":"github","name":"octocat","addedAt":"{{added}}","current":false,"removable":true}],"available":[]}""",
            await listed.Content.ReadAsStringAsync());
        var github = await SignInAtGitHub(host);
        Assert.Equal(HttpStatusCode.OK, (await github.GetAsync("/api/captures")).StatusCode);

        Assert.Equal((HttpStatusCode.NoContent, ""), await Answer(me.DeleteAsync("/api/logins/github")));

        Assert.Equal(HttpStatusCode.Forbidden, (await github.GetAsync("/api/captures")).StatusCode);
        await AssertError(me.DeleteAsync("/api/logins/github"), HttpStatusCode.NotFound, "not-found");
        await AssertError(me.DeleteAsync("/api/logins/aad"), HttpStatusCode.Conflict, "last-login");
    }

    [Fact]
    public async Task A_login_that_is_stored_for_another_user_cannot_be_removed()
    {
        var host = Host();
        await Reload(host);
        await AddLogin(host, "github", "88");
        await AddUser(host, Other);
        var second = new ItemOwner("aad", "their");
        Assert.Equal(LoginChange.Done, await store.AddAsync(new UserLogin(second.Provider, second.UserId, Other, null, time.GetUtcNow(), false), default));
        await Reload(host);
        var them = SignedInNow(host, Other, second);

        var listed = JsonDocument.Parse(await them.GetStringAsync("/api/logins")).RootElement.GetProperty("logins").EnumerateArray();

        Assert.False(listed.Single(l => l.GetProperty("provider").GetString() == "github").GetProperty("removable").GetBoolean());
        await AssertError(them.DeleteAsync("/api/logins/github"), HttpStatusCode.Conflict, "not-allowed");
    }

    [Fact]
    public async Task Removing_the_login_of_the_session_refuses_its_next_request()
    {
        var host = Host();
        await Reload(host);
        await AddLogin(host, "github", "77");
        var github = await SignInAtGitHub(host);

        Assert.Equal(HttpStatusCode.NoContent, (await github.DeleteAsync("/api/logins/github")).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await github.GetAsync("/api/logins")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Own(host).GetAsync("/api/logins")).StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/logins/github")]
    [InlineData("POST", "/api/logins/merge")]
    [InlineData("DELETE", "/api/logins/github")]
    public async Task A_change_of_the_logins_needs_a_sign_in_of_at_most_ten_minutes_ago(string method, string path)
    {
        var host = Merging();
        await Reload(host);
        var adds = path == "/api/logins/github" && method == "POST";
        if (!adds)
        {
            await AddLogin(host, "github", "77");
        }

        var old = SignedInNow(host);
        time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromTicks(1));
        var before = await store.ListAsync(Me, Both, default);

        foreach (var client in new[] { old, Own(host) })
        {
            Assert.Equal(
                (HttpStatusCode.Forbidden, """{"error":"sign-in-again","message":"To change how you sign in, first sign in again."}"""),
                await Answer(client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path))));
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/logins")).StatusCode);
        }

        Assert.Equal(before, await store.ListAsync(Me, Both, default));
        var fresh = SignedInNow(host);
        time.Advance(TimeSpan.FromMinutes(10));
        var (status, body) = await Answer(fresh.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)));
        Assert.DoesNotContain("sign-in-again", body);
        Assert.Equal(path == "/api/logins/merge" ? HttpStatusCode.NotFound : adds ? HttpStatusCode.OK : HttpStatusCode.NoContent, status);
    }

    [Fact]
    public async Task An_offer_stays_for_the_user_who_signs_in_again_and_not_for_another_user()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        await AddUser(host, new ItemOwner("github", "89"));
        var me = SignedInNow(host);
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(Landing("offer"), await Add(me, "88"));
        time.Advance(TimeSpan.FromMinutes(2));
        await AssertError(me.PostAsync("/api/logins/merge", null), HttpStatusCode.Forbidden, "sign-in-again");

        var (stranger, _) = await SignInWithCookie(host, "89");
        await AssertError(stranger.PostAsync("/api/logins/merge", null), HttpStatusCode.NotFound, "no-offer");
        var again = SignedInNow(host);

        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/logins/merge")).StatusCode);
        Assert.Equal((HttpStatusCode.OK, """{"items":0}"""), await Answer(again.PostAsync("/api/logins/merge", null)));
    }

    [Theory]
    [InlineData("aad", "?again=1", "login", "600")]
    [InlineData("aad", "", "", "")]
    [InlineData("github", "?again=1", "", "")]
    public async Task Signing_in_again_asks_Microsoft_for_a_real_sign_in(string provider, string query, string prompt, string maxAge)
    {
        var host = Host(configure: services => services.PostConfigure<OpenIdConnectOptions>("aad", options =>
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://login.example/authorize" })));
        await Reload(host);

        var response = await Client(host).GetAsync($"/.auth/login/{provider}{query}");

        var asked = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        Assert.Equal(prompt, asked.GetValueOrDefault("prompt").ToString());
        Assert.Equal(maxAge, asked.GetValueOrDefault("max_age").ToString());
    }

    [Fact]
    public async Task Starting_to_add_a_login_checks_the_caller_the_site_and_the_provider()
    {
        var host = Host();
        await Reload(host);
        var me = SignedInNow(host);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Client(host).PostAsync("/api/logins/github", null)).StatusCode);
        var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/logins/github") { Headers = { { "Origin", "https://evil.example" } } };
        await AssertError(me.SendAsync(foreign), HttpStatusCode.Forbidden, "forbidden-origin");
        await AssertError(me.PostAsync("/api/logins/google", null), HttpStatusCode.NotFound, "not-found");
        await AssertError(me.PostAsync("/api/logins/aad", null), HttpStatusCode.Conflict, "has-provider");
    }

    [Fact]
    public async Task A_ticket_works_once_for_ten_minutes_and_a_new_one_replaces_it()
    {
        var host = Host();
        await Reload(host);
        var me = SignedInNow(host);

        var first = await Ticket(me);
        var url = await Ticket(me);
        await AssertExpired(me, first);
        await AssertExpired(me, "/.auth/login/github?add=");
        await AssertExpired(me, url.Replace("/github?", "/aad?"));

        var state = await Challenge(me, url);
        var again = await Challenge(me, url);
        Assert.Equal(Landing("added"), await Return(me, state, "77"));
        Assert.Equal(Landing("expired"), await Return(me, again, "78"));
        await AssertExpired(me, url);
        Assert.Null(await store.FindAsync("github", "78", Both, default));

        Assert.Equal(HttpStatusCode.NoContent, (await me.DeleteAsync("/api/logins/github")).StatusCode);
        var old = await Ticket(me);
        var late = await Challenge(me, old);
        time.Advance(TimeSpan.FromMinutes(10));
        await AssertExpired(me, old);
        Assert.Equal(Landing("expired"), await Return(me, late, "79"));
        Assert.Null(await store.FindAsync("github", "79", Both, default));
    }

    [Fact]
    public async Task A_ticket_adds_nothing_when_the_sign_in_is_no_longer_fresh()
    {
        var host = Host();
        await Reload(host);
        var me = SignedInNow(host);
        time.Advance(TimeSpan.FromMinutes(9));
        var url = await Ticket(me);
        var late = await Challenge(me, url);
        time.Advance(TimeSpan.FromMinutes(2));

        await AssertExpired(me, url);
        Assert.Equal(Landing("expired"), await Return(me, late, "79"));
        Assert.Null(await store.FindAsync("github", "79", Both, default));
    }

    private static async Task AssertExpired(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(Landing("expired"), response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_foreign_ticket_adds_nothing_for_both_users()
    {
        var host = Host();
        await Reload(host);
        await AddUser(host, Other);
        var me = SignedInNow(host);
        var (attacker, _) = await SignInWithCookie(host, "88");
        var theirs = await Ticket(attacker, "aad");
        var mine = await Ticket(me);

        // The link of another user, and no session at all.
        await AssertExpired(me, theirs);
        await AssertExpired(attacker, mine);
        await AssertExpired(Client(host), mine);

        // The session of the browser changed while the browser was at the provider: the correlation cookie is there, the user is not.
        var state = await Challenge(me, mine);
        me.DefaultRequestHeaders.Remove("Cookie");
        Assert.Equal(Landing("expired"), await Return(me, state, "99"));

        Assert.Null(await store.FindAsync("github", "99", Both, default));
        Assert.Equal([Me], (await store.ListAsync(Me, Both, default)).Select(l => l.User));
        Assert.Equal([Other], (await store.ListAsync(Other, Both, default)).Select(l => l.User));
    }

    [Fact]
    public async Task A_ticket_belongs_to_the_session_that_made_it()
    {
        var host = Host();
        await Reload(host);
        var me = SignedInNow(host);
        var url = await Ticket(me);
        time.Advance(TimeSpan.FromSeconds(1));

        await AssertExpired(SignedInNow(host), url);

        var state = await Challenge(me, url);
        me.DefaultRequestHeaders.Remove("Cookie");
        me.DefaultRequestHeaders.Add("Cookie", SignedInNow(host).DefaultRequestHeaders.GetValues("Cookie"));
        Assert.Equal(Landing("expired"), await Return(me, state, "77"));
    }

    /// <summary>Another session of the own login of the user, with the time of its sign-in.</summary>
    private HttpClient SignedInNow(WebApplicationFactory<Program> host) => SignedInNow(host, Me, Me);

    private HttpClient SignedInNow(WebApplicationFactory<Program> host, ItemOwner user, ItemOwner login)
    {
        var principal = SquirrelAuth.Principal(user.Provider, user.UserId, "new");
        ((ClaimsIdentity)principal.Identity!).AddClaims(
        [
            new Claim("squirrel/login-provider", login.Provider),
            new Claim("squirrel/login-uid", login.UserId),
            new Claim("squirrel/signed-in", time.GetUtcNow().UtcTicks.ToString(CultureInfo.InvariantCulture)),
            new Claim("squirrel/fresh", time.GetUtcNow().UtcTicks.ToString(CultureInfo.InvariantCulture)),
        ]);
        var options = CookieOptions(host);
        var properties = new AuthenticationProperties { IssuedUtc = time.GetUtcNow(), ExpiresUtc = time.GetUtcNow() + SquirrelAuth.CookieLifetime };
        var ticket = new AuthenticationTicket(principal, properties, CookieAuthenticationDefaults.AuthenticationScheme);
        var client = Client(host);
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}");
        return client;
    }

    [Fact]
    public async Task The_return_tells_unchanged_has_provider_and_failed()
    {
        var host = Host();
        await Reload(host);
        var me = SignedInNow(host);

        var state = await Challenge(me, await Ticket(me));
        await AddLogin(host, "github", "77");
        Assert.Equal(Landing("unchanged"), await Return(me, state, "77"));

        Assert.Equal(HttpStatusCode.NoContent, (await me.DeleteAsync("/api/logins/github")).StatusCode);
        state = await Challenge(me, await Ticket(me));
        await AddLogin(host, "github", "78");
        Assert.Equal(Landing("has-provider"), await Return(me, state, "79"));

        Assert.Equal(HttpStatusCode.NoContent, (await me.DeleteAsync("/api/logins/github")).StatusCode);
        state = await Challenge(me, await Ticket(me));
        var cancelled = await me.GetAsync($"/signin-github?error=access_denied&state={Uri.EscapeDataString(state)}");
        Assert.Equal(Landing("failed"), cancelled.Headers.Location!.OriginalString);

        state = await Challenge(me, await Ticket(me));
        store.FailLogins = true;
        Assert.Equal(Landing("failed"), await Return(me, state, "80"));
        store.FailLogins = false;
        Assert.Null(await store.FindAsync("github", "80", Both, default));
    }

    [Fact]
    public async Task A_refusal_for_the_accounts_while_Microsoft_is_added_goes_back_with_the_value_to_choose()
    {
        var host = Host(configure: services => services.Configure<OpenIdConnectOptions>("aad", options =>
            options.Configuration = new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize" }));
        await Reload(host);
        await AddLogin(host, "github", "77");
        var me = await SignInAtGitHub(host);
        Assert.Equal(HttpStatusCode.NoContent, (await me.DeleteAsync("/api/logins/aad")).StatusCode);
        var challenge = await me.GetAsync(await Ticket(me, "aad"));
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();

        var refused = await me.GetAsync(
            $"/signin-oidc?error=unauthorized_client&error_description=AADSTS9002346%3A+refused&state={Uri.EscapeDataString(state)}");

        Assert.Equal("/settings.html?login=failed&signin=microsoft-personal#logins", refused.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData(UserStatus.Blocked)]
    [InlineData(UserStatus.Declined)]
    public async Task The_account_of_a_blocked_or_declined_user_is_not_offered(UserStatus status)
    {
        var host = Host();
        await Reload(host);
        await AddUser(host, Other, status: status);
        var me = SignedInNow(host);

        Assert.Equal(Landing("not-allowed"), await Add(me, "88"));

        await AssertError(me.GetAsync("/api/logins/merge"), HttpStatusCode.Conflict, "not-allowed");
        await AssertError(me.PostAsync("/api/logins/merge", null), HttpStatusCode.Conflict, "not-allowed");
        time.Advance(TimeSpan.FromMinutes(10));
        await AssertError(me.GetAsync("/api/logins/merge"), HttpStatusCode.NotFound, "no-offer");
    }

    [Fact]
    public async Task The_account_of_an_access_request_without_data_is_added_and_the_request_goes()
    {
        var host = Host();
        await Reload(host);
        await AddUser(host, Other, status: UserStatus.Requested);
        var me = SignedInNow(host);

        Assert.Equal(Landing("added"), await Add(me, "88"));

        Assert.Equal([Me.UserId], (await store.ListAsync(default)).Select(u => u.UserId));
        Assert.True(await IsLoginOf("88", Me));
    }

    [Fact]
    public async Task The_account_of_an_access_request_with_data_is_offered_and_the_request_stays()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        var (other, _) = await SignInWithCookie(host, "88");
        Assert.Equal(HttpStatusCode.Created, (await Capture(other, "a2b3c4d5-0000-4000-8000-000000000004", "https://example.com/a")).StatusCode);
        Assert.Equal(UserChange.Done, await store.SetStatusAsync("github", "88", UserStatus.Requested, default));
        await Reload(host);

        Assert.Equal(Landing("offer"), await Add(SignedInNow(host), "88"));

        Assert.Contains(await store.ListAsync(default), u => u.UserId == "88" && u.Status == UserStatus.Requested);
        Assert.Equal(1, (await host.Services.GetRequiredService<IUserDataStore>().CountAsync(Other, Me, default)).Items);
    }

    [Theory]
    [InlineData(true, "failed")]
    [InlineData(false, "has-provider")]
    public async Task An_access_request_comes_back_when_its_login_cannot_be_added(bool throws, string result)
    {
        var host = Host();
        await Reload(host);
        await AddUser(host, Other, status: UserStatus.Requested);
        var me = SignedInNow(host);
        var state = await Challenge(me, await Ticket(me));
        store.OnAddLogin = async () =>
        {
            // A refresh that runs between the delete of the request and the add.
            await Reload(host);
            return throws ? throw new InvalidOperationException("login store down") : LoginChange.HasProvider;
        };

        Assert.Equal(Landing(result), await Return(me, state, "88"));

        Assert.Contains(await store.ListAsync(default), u => u.UserId == "88" && u.Status == UserStatus.Requested);
        Assert.Equal("user-88", host.Services.GetRequiredService<UserAccess>().StoredLogin(new CallerIdentity("github", "88", null)));
    }

    [Theory]
    [InlineData(false, "added")]
    [InlineData(true, "not-allowed")]
    public async Task A_removed_login_of_another_user_moves_unless_it_is_the_first_one(bool first, string result)
    {
        var host = Host();
        await Reload(host);
        var loginId = first ? "88" : "90";
        await AddUser(host, Other);
        await store.AddAsync(new UserLogin("aad", "their", Other, null, time.GetUtcNow(), false), default);
        if (!first)
        {
            Assert.Equal(LoginChange.Done, await store.RemoveAsync(Other, "github", Both, default));
            await store.AddAsync(new UserLogin("github", loginId, Other, null, time.GetUtcNow(), false), default);
        }

        Assert.Equal(LoginChange.Done, await store.RemoveAsync(Other, "github", Both, default));
        await Reload(host);

        Assert.Equal(Landing(result), await Add(SignedInNow(host), loginId));

        Assert.Equal(!first, await IsLoginOf(loginId, Me));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_held_login_of_another_user_is_not_added(bool hasOwnUser)
    {
        var host = Host("github:99");
        await Reload(host);
        await AddUser(host, Other);
        await store.AddAsync(new UserLogin("aad", "their", Other, null, time.GetUtcNow(), false), default);
        Assert.Equal(LoginChange.Done, await store.RemoveAsync(Other, "github", Both, default));
        await store.AddAsync(new UserLogin("github", "99", Other, null, time.GetUtcNow(), false), default);
        Assert.Equal(LoginChange.Done, await store.RemoveAsync(Other, "github", Both, default));
        if (hasOwnUser)
        {
            await AddUser(host, new ItemOwner("github", "99"));
        }

        await Reload(host);
        var me = SignedInNow(host);

        Assert.Equal(Landing("not-allowed"), await Add(me, "99"));

        Assert.False(await IsLoginOf("99", Me));
        await AssertError(me.GetAsync("/api/logins/merge"), HttpStatusCode.Conflict, "not-allowed");
    }

    [Fact]
    public async Task The_account_of_another_user_is_offered_and_merged()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other, UserRole.User);
        var me = SignedInNow(host);
        var (other, _) = await SignInWithCookie(host, "88");
        Assert.Equal(HttpStatusCode.Created, (await Capture(me, "a2b3c4d5-0000-4000-8000-000000000001", "https://example.com/a")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Capture(other, "a2b3c4d5-0000-4000-8000-000000000002", "https://example.com/a")).StatusCode);

        Assert.Equal(Landing("offer"), await Add(me, "88"));

        // No login moved, and each session is still of its own user.
        Assert.True(await IsLoginOf("88", Other));
        Assert.Equal("88", (await Principal(other)).GetProperty("userId").GetString());
        var expiresAt = CaptureValidator.FormatTimestamp(time.GetUtcNow() + TimeSpan.FromMinutes(10));
        Assert.Equal(
            (HttpStatusCode.OK, $$"""{"provider":"github","name":"octocat","items":1,"learnings":0,"sameAddress":1,"expiresAt":"{{expiresAt}}"}"""),
            await Answer(me.GetAsync("/api/logins/merge")));

        failMerge = true;
        Assert.Equal((HttpStatusCode.InternalServerError, ""), await Answer(me.PostAsync("/api/logins/merge", null)));
        failMerge = false;
        Assert.Equal((HttpStatusCode.OK, """{"items":1}"""), await Answer(me.PostAsync("/api/logins/merge", null)));

        await AssertError(me.PostAsync("/api/logins/merge", null), HttpStatusCode.NotFound, "no-offer");
        Assert.Equal([Me.UserId], (await store.ListAsync(default)).Select(u => u.UserId));
        Assert.True(await IsLoginOf("88", Me));
        Assert.Equal("tid:oid", (await Principal(other)).GetProperty("userId").GetString());
        Assert.Contains("000000000002", await me.GetStringAsync("/api/captures"));
        Assert.Contains("000000000001", await other.GetStringAsync("/api/captures"));
    }

    [Fact]
    public async Task A_merge_refuses_the_requests_of_the_other_user_and_waits_for_the_ones_that_run()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        var me = SignedInNow(host);
        var (other, _) = await SignInWithCookie(host, "88");
        Assert.Equal(Landing("offer"), await Add(me, "88"));
        var body = new SlowContent("""{"schemaVersion":2,"id":"a2b3c4d5-0000-4000-8000-000000000003","url":"https://example.com/slow","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""");
        var running = other.PostAsync("/api/captures", body);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var merge = me.PostAsync("/api/logins/merge", null);

        using var limit = new CancellationTokenSource(10000);
        while ((await other.GetAsync("/api/tags", limit.Token)).StatusCode != HttpStatusCode.Forbidden)
        {
            await Task.Delay(20, limit.Token);
        }

        Assert.False(merge.IsCompleted);
        body.Finish.SetResult();
        Assert.Equal(HttpStatusCode.Created, (await running).StatusCode);
        Assert.Equal((HttpStatusCode.OK, """{"items":1}"""), await Answer(merge));
        Assert.Contains("example.com/slow", await me.GetStringAsync("/api/captures"));
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Conflict, "not-allowed")]
    [InlineData(false, HttpStatusCode.NotFound, "no-offer")]
    public async Task A_merge_checks_the_offer_again_after_the_wait(bool block, HttpStatusCode status, string error)
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        await AddUser(host, new ItemOwner("github", "89"));
        var me = SignedInNow(host);
        var (other, _) = await SignInWithCookie(host, "88");
        Assert.Equal(Landing("offer"), await Add(me, "88"));
        var body = new SlowContent("""{"schemaVersion":2,"id":"a2b3c4d5-0000-4000-8000-000000000005","url":"https://example.com/slow","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""");
        var running = other.PostAsync("/api/captures", body);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var merge = me.PostAsync("/api/logins/merge", null);
        using var limit = new CancellationTokenSource(10000);
        while ((await other.GetAsync("/api/tags", limit.Token)).StatusCode != HttpStatusCode.Forbidden)
        {
            await Task.Delay(20, limit.Token);
        }

        if (block)
        {
            Assert.Equal(UserChange.Done, await store.SetStatusAsync("github", "88", UserStatus.Blocked, default));
        }
        else
        {
            Assert.Equal(Landing("offer"), await Add(me, "89"));
        }

        body.Finish.SetResult();
        Assert.Equal(HttpStatusCode.Created, (await running).StatusCode);

        await AssertError(merge, status, error);
        Assert.Equal(3, (await store.ListAsync(default)).Count);
    }

    [Theory]
    [InlineData("88", HttpStatusCode.Conflict)]
    [InlineData("tid:oid", HttpStatusCode.Forbidden)]
    public async Task A_user_who_is_blocked_after_the_last_check_is_not_merged(string blocked, HttpStatusCode status)
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        await AddUser(host, new ItemOwner("github", "89"), UserRole.Admin);
        var me = SignedInNow(host);
        Assert.Equal(Landing("offer"), await Add(me, "88"));
        var key = blocked == Me.UserId ? Me : Other;
        beforeMerge = async () => Assert.Equal(UserChange.Done, await store.SetStatusAsync(key.Provider, key.UserId, UserStatus.Blocked, default));

        var answer = await me.PostAsync("/api/logins/merge", null);

        Assert.Equal(status, answer.StatusCode);
        Assert.Equal(3, (await store.ListAsync(default)).Count);
        Assert.True(await IsLoginOf("88", Other));
    }

    [Fact]
    public async Task A_request_that_is_accepted_while_it_is_deleted_stays_and_is_offered()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other, status: UserStatus.Requested);
        var me = SignedInNow(host);
        store.OnDeleteRequested = async () => Assert.Equal(UserChange.Done, await store.SetStatusAsync("github", "88", UserStatus.Active, default));

        Assert.Equal(Landing("offer"), await Add(me, "88"));

        Assert.Contains(await store.ListAsync(default), u => u.UserId == "88" && u.Status == UserStatus.Active);
        Assert.True(await IsLoginOf("88", Other));
    }

    [Fact]
    public async Task A_request_for_access_stores_nothing_when_the_account_became_a_login_meanwhile()
    {
        var host = Merging();
        await Reload(host);
        var (stranger, _) = await SignInWithCookie(host, "88");
        Assert.Equal(LoginChange.Done, await store.AddAsync(new UserLogin("github", "88", Me, null, time.GetUtcNow(), false), default));

        var asked = await Post(stranger, "/api/access-request", "{}");

        Assert.Equal(HttpStatusCode.NoContent, asked.StatusCode);
        Assert.Equal([Me.UserId], (await store.ListAsync(default)).Select(u => u.UserId));
    }

    [Fact]
    public async Task A_delete_of_a_user_waits_for_the_requests_of_the_user_that_run()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        var me = Own(host);
        var (other, _) = await SignInWithCookie(host, "88");
        var body = new SlowContent("""{"schemaVersion":2,"id":"a2b3c4d5-0000-4000-8000-000000000007","url":"https://example.com/slow","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""");
        var running = other.PostAsync("/api/captures", body);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var delete = me.DeleteAsync("/api/users/github/88");

        Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(500)));
        body.Finish.SetResult();
        Assert.Equal(HttpStatusCode.Forbidden, (await running).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await delete).StatusCode);
    }

    [Fact]
    public async Task A_user_who_becomes_the_instance_owner_while_the_delete_waits_is_not_deleted()
    {
        var host = Merging(owner: "aad:90");
        await Reload(host);
        await AddUser(host, Other);
        var items = host.Services.GetRequiredService<ICaptureStore>();
        await items.CreateIfAbsentAsync(new CaptureItem("old", 2, "https://example.com/old", null, null, null, "web", CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-12-01T00:00:00.000Z"), default);
        var (other, _) = await SignInWithCookie(host, "88");
        var body = new SlowContent("""{"schemaVersion":2,"id":"a2b3c4d5-0000-4000-8000-000000000009","url":"https://example.com/slow","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""");
        var running = other.PostAsync("/api/captures", body);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var delete = Own(host).DeleteAsync("/api/users/github/88");
        Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(500)));

        Assert.Equal(LoginChange.Done, await store.AddAsync(new UserLogin("aad", "90", Other, null, time.GetUtcNow(), false), default));
        body.Finish.SetResult();
        await running;

        await AssertError(delete.WaitAsync(TimeSpan.FromSeconds(10)), HttpStatusCode.Conflict, "owns-legacy-items");
        Assert.Contains(await store.ListAsync(default), u => u.UserId == "88" && u.Status == UserStatus.Blocked);
        Assert.NotNull(await items.GetAsync(new OwnerScope(Other, true), "old", default));
    }

    [Fact]
    public async Task A_delete_of_a_user_waits_for_a_merge_that_runs()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        await AddUser(host, new ItemOwner("github", "89"), UserRole.Admin);
        var me = SignedInNow(host);
        var (admin, _) = await SignInWithCookie(host, "89");
        Assert.Equal(HttpStatusCode.Created, (await Capture(me, "a2b3c4d5-0000-4000-8000-000000000008", "https://example.com/a")).StatusCode);
        Assert.Equal(Landing("offer"), await Add(me, "88"));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        beforeMerge = () =>
        {
            held.SetResult();
            return release.Task;
        };
        var merge = me.PostAsync("/api/logins/merge", null);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var delete = admin.DeleteAsync($"/api/users/{Me.Provider}/{Uri.EscapeDataString(Me.UserId)}");

        Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(500)));
        release.SetResult();
        Assert.Equal(HttpStatusCode.Forbidden, (await merge.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await delete.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
        Assert.Equal(["88", "89"], (await store.ListAsync(default)).Select(u => u.UserId).Order());
        Assert.Null(await store.FindAsync(Me.Provider, Me.UserId, Both, default));
        var captures = await host.Services.GetRequiredService<ICaptureStore>().ListAsync(new OwnerScope(Me, false),
            new CaptureQuery([], [], null, 10) { Archived = ArchivedFilter.All }, default);
        Assert.Empty(captures.Items);
    }

    [Fact]
    public async Task An_admin_can_delete_their_own_user()
    {
        var host = Merging(owner: "github:89");
        await Reload(host);
        await AddUser(host, new ItemOwner("github", "89"), UserRole.Admin);

        var deleted = await Own(host).DeleteAsync($"/api/users/{Me.Provider}/{Uri.EscapeDataString(Me.UserId)}").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [Fact]
    public async Task An_offer_is_for_the_session_that_made_it_for_ten_minutes_and_can_be_forgotten()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        var second = SignedInNow(host);
        time.Advance(TimeSpan.FromSeconds(1));
        var me = SignedInNow(host);
        Assert.Equal(Landing("offer"), await Add(me, "88"));

        await AssertError(second.GetAsync("/api/logins/merge"), HttpStatusCode.NotFound, "no-offer");
        await AssertError(second.PostAsync("/api/logins/merge", null), HttpStatusCode.NotFound, "no-offer");
        var (stranger, _) = await SignInWithCookie(host, "88");
        await AssertError(stranger.GetAsync("/api/logins/merge"), HttpStatusCode.NotFound, "no-offer");

        time.Advance(TimeSpan.FromMinutes(10));
        await AssertError(me.GetAsync("/api/logins/merge"), HttpStatusCode.NotFound, "no-offer");
        me = SignedInNow(host);
        await AssertError(me.PostAsync("/api/logins/merge", null), HttpStatusCode.NotFound, "no-offer");

        Assert.Equal(Landing("offer"), await Add(me, "88"));
        Assert.Equal((HttpStatusCode.NoContent, ""), await Answer(me.DeleteAsync("/api/logins/merge")));
        await AssertError(me.GetAsync("/api/logins/merge"), HttpStatusCode.NotFound, "no-offer");

        Assert.Equal(Landing("offer"), await Add(me, "88"));
        await Ticket(me);
        await AssertError(me.GetAsync("/api/logins/merge"), HttpStatusCode.NotFound, "no-offer");

        Assert.Equal(Landing("offer"), await Add(me, "88"));
        Assert.Equal(UserChange.Done, await store.SetStatusAsync("github", "88", UserStatus.Blocked, default));
        await AssertError(me.GetAsync("/api/logins/merge"), HttpStatusCode.Conflict, "not-allowed");
        await AssertError(me.PostAsync("/api/logins/merge", null), HttpStatusCode.Conflict, "not-allowed");
        Assert.Equal(2, (await store.ListAsync(default)).Count);
    }

    [Fact]
    public async Task A_delete_of_a_user_forgets_its_ticket()
    {
        var host = Merging();
        await Reload(host);
        await AddUser(host, Other);
        var me = SignedInNow(host);
        var (other, _) = await SignInWithCookie(host, "88");
        var url = await Ticket(other, "aad");

        Assert.Equal(HttpStatusCode.NoContent, (await me.DeleteAsync("/api/users/github/88")).StatusCode);
        time.Advance(TimeSpan.FromMinutes(1));
        await AddUser(host, Other);

        var response = await other.GetAsync(url);
        Assert.Equal(Landing("expired"), response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData(true, "query")]
    [InlineData(false, "form_post")]
    public async Task Microsoft_answers_with_a_GET_when_a_login_is_added_so_the_login_cookie_comes_along(bool add, string mode)
    {
        var host = Host(configure: services => services.PostConfigure<OpenIdConnectOptions>("aad", options =>
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://login.example/authorize" })));
        await Reload(host);
        await AddUser(host, Other);
        var (other, _) = await SignInWithCookie(host, "88");

        var response = await other.GetAsync(add ? await Ticket(other, "aad") : "/.auth/login/aad");

        Assert.Equal("login.example", response.Headers.Location!.Host);
        Assert.Equal(mode, QueryHelpers.ParseQuery(response.Headers.Location.Query)["response_mode"].ToString());
        Assert.Equal(add ? "select_account" : "", QueryHelpers.ParseQuery(response.Headers.Location.Query).GetValueOrDefault("prompt").ToString());
    }

    [Theory]
    [InlineData(true, "select_account")]
    [InlineData(false, "")]
    public async Task GitHub_lets_the_user_choose_the_account_only_when_a_login_is_added(bool add, string prompt)
    {
        var host = Host();
        await Reload(host);
        var me = SignedInNow(host);

        var response = await me.GetAsync(add ? await Ticket(me) : "/.auth/login/github");

        Assert.Equal("github.com", response.Headers.Location!.Host);
        Assert.Equal(prompt, QueryHelpers.ParseQuery(response.Headers.Location.Query).GetValueOrDefault("prompt").ToString());
    }

#if DEBUG
    [Fact]
    public async Task The_fake_login_adds_a_login_without_signing_in()
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:AllowedUsers", "github:42"), ("Auth:FakeLogin:Enabled", "true"));
        using var client = factory.Client();
        await client.GetAsync("/.auth/login/github?userId=42");

        var response = await client.GetAsync(await Ticket(client, "aad") + "&userId=a&userDetails=me@example.com");

        Assert.Equal(Landing("added"), response.Headers.Location!.OriginalString);
        Assert.Contains("\"name\":\"me@example.com\"", await client.GetStringAsync("/api/logins"));
        Assert.Contains("\"userId\":\"42\"", await client.GetStringAsync("/.auth/me"));
    }
#endif

    private sealed class SlowContent : HttpContent
    {
        private readonly byte[] bytes;

        public SlowContent(string json)
        {
            // More than the request pipe holds, so the first write ends only when the server reads the body.
            bytes = Encoding.UTF8.GetBytes(new string(' ', 200_000) + json);
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length - 1));
            await stream.FlushAsync();
            Started.SetResult();
            await Finish.Task;
            await stream.WriteAsync(bytes.AsMemory(bytes.Length - 1));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class FailingMerge(IUserDataStore inner, Func<bool> fails, Func<Task> before) : IUserDataStore
    {
        public Task DeleteAllAsync(ItemOwner owner, CancellationToken ct) => inner.DeleteAllAsync(owner, ct);

        public Task<MergeCounts> CountAsync(ItemOwner from, ItemOwner into, CancellationToken ct) => inner.CountAsync(from, into, ct);

        public async Task<bool> MergeAsync(ItemOwner from, ItemOwner into, CancellationToken ct)
        {
            await before();
            return fails() ? throw new InvalidOperationException("merge failed") : await inner.MergeAsync(from, into, ct);
        }
    }
}
