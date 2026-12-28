using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The first admin (capture contract v16, "The end of setup"): the ticket of POST /setup/claim and the sign-in with it, through the
/// real GitHub handler with a fake GitHub behind it.
/// </summary>
public sealed class SetupClaimTests : IDisposable
{
    private const string Local = "192.168.1.20";

    private readonly Clock clock = new();
    private readonly string keyFile = Path.GetTempFileName();
    private readonly string requests = Directory.CreateTempSubdirectory("squirrel-requests").FullName;
    private readonly List<IDisposable> disposables = [];

    public SetupClaimTests() => File.WriteAllBytes(keyFile, new byte[32]);

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }

        File.Delete(keyFile);
        Directory.Delete(requests, true);
    }

    private readonly Logs logs = new();

    private WebApplicationFactory<Program> Host(params (string Key, string? Value)[] extra)
    {
        var factory = new WebHostFactory("Development", false,
        [
            ("Auth:AllowedUsers", ""), ("Auth:GitHub:ClientId", "id"), ("Auth:GitHub:ClientSecret", "secret"),
            ("PublicAddress", "https://localhost"), ("Settings:KeyFile", keyFile), ("Requests:Folder", requests), .. extra,
        ]);
        var configured = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, SetupTests.PeerFilter>();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<ILoggerProvider>(logs);
            services.PostConfigure<GitHubAuthenticationOptions>("github", options => options.Backchannel = new HttpClient(new FakeGitHub()));
        }));
        disposables.Add(factory);
        disposables.Add(configured);
        return configured;
    }

    private HttpClient Client(WebApplicationFactory<Program> host, bool cookies = true)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = cookies,
        });
        disposables.Add(client);
        return client;
    }

    /// <summary>A request of the wizard: direct from the local network, to the IP address of the server.</summary>
    private async Task<HttpResponseMessage> Wizard(WebApplicationFactory<Program> host, string method, string path, string? body = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), "http://127.0.0.1" + path);
        request.Headers.Add("X-Test-Peer", Local);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return await Client(host, cookies: false).SendAsync(request);
    }

    /// <summary>A new key, as squirrel-setup makes it, and the session that it gives.</summary>
    private async Task<string> Session(WebApplicationFactory<Program> host)
    {
        var key = await host.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var unlocked = await Wizard(host, "POST", "/setup/unlock", $$"""{"key":"{{key}}"}""");
        return Assert.Single(unlocked.Headers.GetValues("Set-Cookie")).Split(';')[0];
    }

    /// <summary>The path of the sign-in address that POST /setup/claim gives.</summary>
    private async Task<string> Claim(WebApplicationFactory<Program> host, string? session = null)
    {
        var response = await Wizard(host, "POST", "/setup/claim", """{"provider":"github"}""", session ?? await Session(host));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var url = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("url").GetString()!;
        Assert.StartsWith("https://localhost/.auth/login/github?setup=", url);
        return new Uri(url).PathAndQuery;
    }

    /// <summary>Starts a sign-in and returns the client with its correlation cookie and the callback that GitHub would call.</summary>
    private async Task<(HttpClient Client, string Callback)> StartSignIn(WebApplicationFactory<Program> host, string path, string userId)
    {
        var client = Client(host);
        var challenge = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
        return (client, $"/signin-github?code={userId}&state={Uri.EscapeDataString(state)}");
    }

    private async Task<HttpClient> SignIn(WebApplicationFactory<Program> host, string path, string userId)
    {
        var (client, callback) = await StartSignIn(host, path, userId);
        var response = await client.GetAsync(callback);
        Assert.Equal((HttpStatusCode.Redirect, "/"), (response.StatusCode, response.Headers.Location!.OriginalString));
        return client;
    }

    private static Task<IReadOnlyList<AppUser>> Users(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<IUserStore>().ListAsync(default);

    private static async Task<string[]> AdminIds(WebApplicationFactory<Program> host) =>
        [.. (await Users(host)).Where(u => u.IsAdmin).Select(u => u.UserId)];

    private async Task<string?> StoredOwner(WebApplicationFactory<Program> host)
    {
        var (_, settings) = await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default);
        var stored = settings.SingleOrDefault(s => s.Name == SettingsCatalogue.InstanceOwner);
        return stored is null ? null : new SettingsCipher(await File.ReadAllBytesAsync(keyFile)).TryUnprotect(stored.Name, stored.Data);
    }

    [Fact]
    public async Task No_secret_of_setup_reaches_the_log()
    {
        const string clientSecret = "walk-client-secret";
        const string claudeToken = "sk-ant-oat01-walk-claude-token";
        var host = Host();
        var key = await host.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var unlocked = await Wizard(host, "POST", "/setup/unlock", $$"""{"key":"{{key}}"}""");
        var session = Assert.Single(unlocked.Headers.GetValues("Set-Cookie")).Split(';')[0];

        var saved = await Wizard(host, "PUT", "/setup/settings",
            $$$"""{"settings":{"github.clientSecret":"{{{clientSecret}}}","claude.token":"{{{claudeToken}}}"}}""", session);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var check = await Wizard(host, "POST", "/setup/public-check", cookie: session);
        var checkUrl = new Uri(JsonDocument.Parse(await check.Content.ReadAsStringAsync()).RootElement.GetProperty("url").GetString()!);
        Assert.Equal(HttpStatusCode.OK, (await Client(host).GetAsync(checkUrl.PathAndQuery)).StatusCode);
        var signIn = await Claim(host, session);
        await SignIn(host, signIn, "1");
        Assert.Equal(["1"], await AdminIds(host));

        var written = string.Join('\n', logs.Lines);
        Assert.Contains("became an admin through setup", written);
        string[] secrets =
        [
            key, session.Split('=', 2)[1], checkUrl.Segments[^1], QueryHelpers.ParseQuery(new Uri("https://localhost" + signIn).Query)["setup"].ToString(),
            clientSecret, claudeToken,
        ];
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, written));
    }

    [Fact]
    public async Task A_sign_in_with_the_ticket_makes_the_admin_and_closes_setup()
    {
        var host = Host();
        var session = await Session(host);
        var path = await Claim(host, session);
        var restart = host.Services.GetRequiredService<RestartHold>();
        restart.Hold();

        var client = await SignIn(host, path, "7");

        Assert.Equal(["7"], await AdminIds(host));
        // The users list shows the admin by this name, not by the id.
        Assert.Equal("octocat", Assert.Single(await Users(host)).Login);
        Assert.Equal("github:7", await StoredOwner(host));
        Assert.True(File.Exists(Path.Combine(requests, "close-setup")));
        Assert.True(restart.WaitAsync().IsCompleted);
        Assert.Contains("\"admin\"", await client.GetStringAsync("/.auth/me"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/captures")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Wizard(host, "GET", "/setup")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Wizard(host, "POST", "/setup/claim", """{"provider":"github"}""", session)).StatusCode);
        Assert.NotNull((await host.Services.GetRequiredService<ISetupStore>().GetAsync(default)).CompletedAt);
    }

    [Fact]
    public async Task A_claim_with_an_added_login_makes_its_user_the_admin_and_the_instance_owner()
    {
        var host = Host();
        await host.Services.GetRequiredService<IUserStore>().AddAsync(
            new AppUser("aad", "tid:oid", "me", null, UserRole.User, UserStatus.Active, clock.GetUtcNow()), default);
        await host.Services.GetRequiredService<IUserLogins>().AddAsync(
            new UserLogin("github", "7", new ItemOwner("aad", "tid:oid"), null, clock.GetUtcNow(), false), default);

        var client = await SignIn(host, await Claim(host), "7");

        Assert.Equal(["tid:oid"], await AdminIds(host));
        Assert.Single(await Users(host));
        Assert.Equal("aad:tid:oid", await StoredOwner(host));
        Assert.Contains("\"admin\"", await client.GetStringAsync("/.auth/me"));
    }

    [Fact]
    public async Task A_sign_in_of_a_user_from_the_first_fill_stores_the_login()
    {
        var host = Host(("Auth:AllowedUsers", "github:42,github:43"));
        var admin = await SignIn(host, "/.auth/login/github", "42");

        var body = JsonDocument.Parse(await admin.GetStringAsync("/api/users")).RootElement;

        var users = body.GetProperty("users").EnumerateArray()
            .ToDictionary(u => u.GetProperty("userId").GetString()!, u => u.GetProperty("login").GetString());
        Assert.Equal("octocat", users["42"]);
        Assert.Null(users["43"]); // not signed in yet
    }

    [Fact]
    public async Task A_failed_write_of_the_login_keeps_the_sign_in_and_the_next_one_stores_it()
    {
        var store = new UserAccessTests.SwitchStore { FailLogin = true };
        var host = Host(("Auth:AllowedUsers", "github:42")).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IUserStore>(store);
                services.AddSingleton<IUserLogins>(store);
                // The in-memory setup store needs the in-memory user store itself; this sign-in does not use setup.
                services.AddSingleton<ISetupStore>(new InMemorySetupStore(clock, new InMemoryUserStore(), new InMemorySettingsStore()));
            }));
        disposables.Add(host);

        var client = await SignIn(host, "/.auth/login/github", "42");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/captures")).StatusCode);
        Assert.Null(Assert.Single(await Users(host)).Login);
        Assert.Contains(logs.Lines, line => line.Contains("Storing the login of github:42 failed."));

        store.FailLogin = false;
        await SignIn(host, "/.auth/login/github", "42");

        Assert.Equal("octocat", Assert.Single(await Users(host)).Login);
    }

    [Fact]
    public async Task The_same_ticket_again_makes_no_admin()
    {
        var host = Host();
        var path = await Claim(host);
        await SignIn(host, path, "7");

        var second = await SignIn(host, path, "8");

        Assert.Equal(["7"], await AdminIds(host));
        Assert.Single(await Users(host));
        Assert.Equal(HttpStatusCode.Forbidden, (await second.GetAsync("/api/captures")).StatusCode);
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(10, false)]
    public async Task A_ticket_works_for_10_minutes(int minutes, bool admin)
    {
        var host = Host();
        var path = await Claim(host);
        clock.Now += TimeSpan.FromMinutes(minutes);

        await SignIn(host, path, "7");

        Assert.Equal(admin ? ["7"] : [], await AdminIds(host));
    }

    [Fact]
    public async Task A_ticket_from_before_a_new_key_makes_no_admin()
    {
        var host = Host();
        var path = await Claim(host);
        await Session(host);

        await SignIn(host, path, "7");

        Assert.Empty(await Users(host));
        Assert.Equal(HttpStatusCode.OK, (await Wizard(host, "GET", "/setup")).StatusCode);
    }

    [Theory]
    [InlineData("/.auth/login/github")]
    [InlineData("/.auth/login/github?setup=")]
    [InlineData("/.auth/login/github?setup=not-a-ticket")]
    public async Task A_sign_in_without_a_ticket_gives_no_access(string path)
    {
        var host = Host();
        await Session(host);

        var client = await SignIn(host, path, "7");

        Assert.Empty(await Users(host));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/captures")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Wizard(host, "GET", "/setup")).StatusCode);
        Assert.False(File.Exists(Path.Combine(requests, "close-setup")));
    }

    [Fact]
    public async Task Two_people_with_one_ticket_make_one_admin()
    {
        var host = Host();
        var path = await Claim(host);
        var first = await StartSignIn(host, path, "7");
        var second = await StartSignIn(host, path, "8");

        await Task.WhenAll(first.Client.GetAsync(first.Callback), second.Client.GetAsync(second.Callback));

        Assert.Single(await AdminIds(host));
        Assert.Single(await Users(host));
    }

    [Fact]
    public async Task Setup_opened_again_adds_an_admin_and_keeps_the_instance_owner()
    {
        var host = Host();
        await SignIn(host, await Claim(host), "7");
        var (version, _) = await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default);

        await SignIn(host, await Claim(host), "8");

        Assert.Equal(["7", "8"], (await AdminIds(host)).Order());
        Assert.Equal("github:7", await StoredOwner(host));
        Assert.Equal(version, (await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Version);
    }

    [Theory]
    [InlineData("Auth:Owner")]
    [InlineData("Knowledge:Owner")]
    public async Task An_instance_owner_of_the_server_is_not_replaced(string key)
    {
        var host = Host((key, "github:1"));

        await SignIn(host, await Claim(host), "7");

        Assert.Equal(["7"], await AdminIds(host));
        Assert.Null(await StoredOwner(host));
    }

    [Fact]
    public async Task Without_a_key_file_the_admin_is_made_and_no_owner_is_stored()
    {
        var host = Host(("Settings:KeyFile", keyFile + ".missing"));

        await SignIn(host, await Claim(host), "7");

        Assert.Equal(["7"], await AdminIds(host));
        Assert.Null(await StoredOwner(host));
    }

    [Theory]
    [InlineData("""{"provider":"gitlab"}""", HttpStatusCode.BadRequest, "invalid-body")]
    [InlineData("""{"provider":1}""", HttpStatusCode.BadRequest, "invalid-body")]
    [InlineData("""{"provider":"\ud800"}""", HttpStatusCode.BadRequest, "invalid-body")]
    [InlineData("[]", HttpStatusCode.BadRequest, "invalid-body")]
    [InlineData("x", HttpStatusCode.BadRequest, "invalid-body")]
    [InlineData("""{"provider":"aad"}""", HttpStatusCode.Conflict, "no-login")]
    public async Task A_claim_that_cannot_work_is_refused(string body, HttpStatusCode status, string error)
    {
        var host = Host();

        var response = await Wizard(host, "POST", "/setup/claim", body, await Session(host));

        Assert.Equal((status, error), (response.StatusCode, await Error(response)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://squirrel.example.com")]
    public async Task A_claim_needs_an_https_public_address(string address)
    {
        var host = Host(("PublicAddress", address));

        var response = await Wizard(host, "POST", "/setup/claim", """{"provider":"github"}""", await Session(host));

        Assert.Equal((HttpStatusCode.Conflict, "no-login"), (response.StatusCode, await Error(response)));
    }

    private static async Task<string> Error(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The code of the callback is the user id of the person who signs in.</summary>
    internal sealed class FakeGitHub : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.Method == HttpMethod.Post
                ? $$"""{"access_token":"{{QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))["code"]}}","token_type":"bearer"}"""
                : $$"""{"id":{{request.Headers.Authorization!.Parameter}},"login":"octocat","name":"The Octocat"}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IEnumerable<string> Lines => lines;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
