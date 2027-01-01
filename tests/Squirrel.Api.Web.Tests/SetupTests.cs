using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>Setup on the local network (capture contract v16): who reaches it, the key, the lock and the session.</summary>
public sealed class SetupTests : IDisposable
{
    private const string PeerHeader = "X-Test-Peer";
    private const string Local = "192.168.1.20";
    private const string Nginx = "10.0.0.5";

    private readonly Clock clock = new();
    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");
    private readonly SettingsTests.FakeLoginApps loginApps = new();
    private readonly List<IDisposable> disposables = [];
    private readonly WebApplicationFactory<Program> host;
    private readonly HttpClient client;

    public SetupTests()
    {
        File.WriteAllBytes(keyFile, new byte[32]);
        host = Host();
        client = Client(host);
    }

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }

        keyFolder.Dispose();
    }

    /// <summary>No user, the nginx address as known proxy and the AllowedHosts of an installed server.</summary>
    private WebApplicationFactory<Program> Host(Action<IServiceCollection>? services = null, string allowedHosts = "squirrel.example.com;localhost;127.0.0.1")
    {
        var factory = new WebHostFactory("Development", false,
            ("Auth:AllowedUsers", ""), ("ReverseProxy:KnownProxies:0", Nginx), ("AllowedHosts", allowedHosts), ("Settings:KeyFile", keyFile));
        var configured = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(collection =>
        {
            collection.AddSingleton<IStartupFilter, PeerFilter>();
            collection.AddSingleton<TimeProvider>(clock);
            collection.AddSingleton<ILoginAppCheck>(loginApps);
            services?.Invoke(collection);
        }));
        disposables.Add(factory);
        disposables.Add(configured);
        return configured;
    }

    private HttpClient Client(WebApplicationFactory<Program> of)
    {
        var created = of.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://127.0.0.1"),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        disposables.Add(created);
        return created;
    }

    private Task<string> NewKey() => host.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);

    private Task AddAdmin() => host.Services.GetRequiredService<IUserStore>()
        .AddAsync(new AppUser("github", "42", null, null, UserRole.Admin, UserStatus.Active, DateTimeOffset.UnixEpoch), default);

    private Task<HttpResponseMessage> Send(string method, string url, string? peer = Local, string? body = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (peer is not null)
        {
            request.Headers.Add(PeerHeader, peer);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Unlock(string key, string peer = Local) => Send("POST", "/setup/unlock", peer, $$"""{"key":"{{key}}"}""");

    private static async Task<string> Error(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString()!;

    private static string Cookie(HttpResponseMessage response) => Assert.Single(response.Headers.GetValues("Set-Cookie"));

    private static readonly (string Method, string Path)[] Routes =
    [
        ("GET", "/setup"), ("GET", "/SETUP"), ("GET", "/setup/"), ("GET", "/setup.html"), ("GET", "http://127.0.0.1//setup.html"),
        ("POST", "/setup/unlock"), ("GET", "/setup/state"), ("PUT", "/setup/settings"), ("POST", "/setup/check"), ("POST", "/setup/public-check"),
        ("GET", "/setup/public-check/abc"), ("POST", "/setup/apply"), ("POST", "/setup/claim"), ("GET", "/setup/nothing"),
    ];

    private async Task AssertHidden(string? peer, params (string Name, string Value)[] headers)
    {
        foreach (var (method, path) in Routes)
        {
            var response = await Send(method, path, peer, method == "GET" ? null : "{}", headers);

            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {path}: {(int)response.StatusCode}");
            Assert.Equal("", await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("192.168.1.20")]
    [InlineData("10.1.2.3")]
    [InlineData("172.31.255.1")]
    [InlineData("169.254.3.4")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    public async Task The_local_network_gets_the_page(string peer)
    {
        await NewKey();

        var response = await Send("GET", "/setup", peer);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<title>Squirrel: setup</title>", await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("203.0.113.7")]
    [InlineData("172.32.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData(null)]
    public async Task A_peer_outside_the_local_network_gets_404(string? peer)
    {
        await NewKey();

        await AssertHidden(peer);
    }

    [Fact]
    public async Task The_nginx_address_gets_404()
    {
        await NewKey();

        await AssertHidden(Nginx);
    }

    [Theory]
    [InlineData("X-Forwarded-For", "192.168.1.30")]
    [InlineData("X-Forwarded-Proto", "https")]
    [InlineData("X-Forwarded-Host", "127.0.0.1")]
    [InlineData("Forwarded", "for=192.168.1.30")]
    [InlineData("X-Real-IP", "192.168.1.30")]
    public async Task A_forwarded_request_gets_404(string name, string value)
    {
        await NewKey();

        await AssertHidden(Local, (name, value));
    }

    [Fact]
    public async Task After_setup_every_route_is_404_and_the_api_is_as_before()
    {
        await NewKey();
        await AddAdmin();
        await host.Services.GetRequiredService<ISetupStore>().CompleteAsync(default);

        await AssertHidden(Local);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/api/captures")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/")).StatusCode);
    }

    [Fact]
    public async Task Without_a_key_setup_is_closed() => await AssertHidden(Local);

    [Fact]
    public async Task A_host_without_a_setup_store_has_no_setup_page()
    {
        // Cosmos has no setup store (D47), and these requests do not reach it.
        using var cosmos = new WebHostFactory("Development", false,
            ("Store:Provider", "Cosmos"),
            ("Cosmos:ConnectionString", "AccountEndpoint=https://127.0.0.1:1/;AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw=="),
            ("Cosmos:ConnectionMode", "Gateway"));
        var send = cosmos.Client();

        foreach (var path in new[] { "/setup", "/setup/", "/setup.html", "/SETUP.html", "https://localhost//setup.html" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await send.GetAsync(path)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await send.GetAsync("/index.html")).StatusCode);
    }

    [Fact]
    public async Task A_store_that_cannot_be_read_means_closed()
    {
        var broken = Client(Host(services => services.AddSingleton<ISetupStore, BrokenSetupStore>()));
        var request = new HttpRequestMessage(HttpMethod.Get, "/setup");
        request.Headers.Add(PeerHeader, Local);

        Assert.Equal(HttpStatusCode.NotFound, (await broken.SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("192.0.2.200")]
    public async Task A_host_that_is_not_an_own_address_never_reaches_setup(string name)
    {
        await NewKey();

        // Not in AllowedHosts: setup paths are 404 before the host check, every other path gets its 400.
        Assert.Equal(HttpStatusCode.NotFound, (await Send("GET", $"http://{name}/setup")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send("GET", $"http://{name}/setup.html")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("GET", $"http://{name}/")).StatusCode);
        // A name in AllowedHosts passes that check and still gets 404.
        Assert.Equal(HttpStatusCode.NotFound, (await Send("GET", "http://squirrel.example.com/setup")).StatusCode);
    }

    [Fact]
    public async Task An_own_address_passes_the_host_check_only_while_setup_is_open()
    {
        var named = Host(allowedHosts: "squirrel.example.com");
        var send = Client(named);
        async Task<HttpStatusCode> Get()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/setup");
            request.Headers.Add(PeerHeader, Local);
            return (await send.SendAsync(request)).StatusCode;
        }

        // Closed: the setup path is hidden and the host check refuses the address.
        Assert.Equal(HttpStatusCode.NotFound, await Get());
        Assert.Equal(HttpStatusCode.BadRequest, (await send.GetAsync("/")).StatusCode);
        await named.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        Assert.Equal(HttpStatusCode.OK, await Get());
    }

    [Fact]
    public async Task A_rebound_host_name_gets_404_when_every_host_is_allowed()
    {
        var any = Host(allowedHosts: "*");
        await any.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var request = new HttpRequestMessage(HttpMethod.Get, "http://evil.example/setup");
        request.Headers.Add(PeerHeader, Local);

        Assert.Equal(HttpStatusCode.NotFound, (await Client(any).SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1", "192.168.1.20", true)]
    [InlineData("192.168.1.10", "192.168.1.20", true)]
    [InlineData("[fe80::2]", "fe80::1%3", true)]
    [InlineData("evil.example", "192.168.1.20", false)]
    [InlineData("192.168.1.11", "192.168.1.20", false)]
    public void Only_an_own_ip_address_is_a_direct_host(string name, string peer, bool direct)
    {
        var request = new DefaultHttpContext().Request;
        request.Host = new HostString(name);
        IPAddress[] own = [IPAddress.Parse("127.0.0.1"), IPAddress.Parse("192.168.1.10"), IPAddress.Parse("fe80::2%2")];

        Assert.Equal(direct, SetupGate.IsDirect(request, IPAddress.Parse(peer), own, []));
    }

    [Theory]
    [InlineData("203.0.113.7", "192.168.1.10")]
    [InlineData("192.168.1.20", "squirrel.example.com")]
    public void The_own_addresses_are_not_read_when_another_check_fails(string peer, string name)
    {
        var request = new DefaultHttpContext().Request;
        request.Host = new HostString(name);

        Assert.False(SetupGate.IsDirect(request, IPAddress.Parse(peer), () => throw new InvalidOperationException("read"), []));
    }

    [Fact]
    public void Own_addresses_that_cannot_be_read_mean_not_direct()
    {
        var request = new DefaultHttpContext().Request;
        request.Host = new HostString("192.168.1.10");

        Assert.False(SetupGate.IsDirect(request, IPAddress.Parse(Local), () => throw new NetworkInformationException(), []));
    }

    [Theory]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(NetworkInformationException))]
    public async Task A_request_is_judged_by_the_list_when_one_read_fails(Type error)
    {
        var reader = new FailingInterfaces(error, failures: 1);
        var changing = Host(services => services.AddSingleton<InterfaceAddresses>(reader.Read));
        await changing.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var request = new HttpRequestMessage(HttpMethod.Get, "/setup");
        request.Headers.Add(PeerHeader, Local);

        Assert.Equal(HttpStatusCode.OK, (await Client(changing).SendAsync(request)).StatusCode);
        Assert.Equal(2, reader.Reads);
    }

    [Theory]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(NetworkInformationException))]
    public async Task A_request_is_not_direct_when_each_read_fails(Type error)
    {
        var reader = new FailingInterfaces(error, failures: int.MaxValue);
        var changing = Host(services => services.AddSingleton<InterfaceAddresses>(reader.Read));
        var key = await changing.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var send = Client(changing);

        var page = new HttpRequestMessage(HttpMethod.Get, "/setup");
        page.Headers.Add(PeerHeader, Local);
        Assert.Equal(HttpStatusCode.NotFound, (await send.SendAsync(page)).StatusCode);
        Assert.Equal(3, reader.Reads);

        var unlock = new HttpRequestMessage(HttpMethod.Post, "/setup/unlock")
        {
            Content = new StringContent($$"""{"key":"{{key}}"}""", Encoding.UTF8, "application/json"),
        };
        unlock.Headers.Add(PeerHeader, Local);
        var response = await send.SendAsync(unlock);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public void Another_error_of_the_reader_is_not_hidden()
    {
        var reader = new FailingInterfaces(typeof(InvalidOperationException), failures: 1);
        var changing = Host(services => services.AddSingleton<InterfaceAddresses>(reader.Read));

        Assert.Throws<InvalidOperationException>(() => changing.Services.GetRequiredService<OwnAddresses>()());
        Assert.Equal(1, reader.Reads);
    }

    /// <summary>Fails the first reads, then gives the address of the test client.</summary>
    internal sealed class FailingInterfaces(Type error, int failures)
    {
        public int Reads { get; private set; }

        public IEnumerable<IPAddress> Read() =>
            ++Reads <= failures ? throw (Exception)Activator.CreateInstance(error)! : [IPAddress.Loopback, IPAddress.Parse("10.0.0.2")];
    }

    [Fact]
    public async Task While_setup_is_open_the_start_page_goes_to_setup_and_the_api_says_so()
    {
        await NewKey();

        var start = await Send("GET", "/");
        Assert.Equal((HttpStatusCode.Found, "/setup"), (start.StatusCode, start.Headers.Location!.OriginalString));
        foreach (var (method, path) in new[] { ("GET", "/api/captures"), ("POST", "/api/captures"), ("GET", "/api/nothing") })
        {
            var response = await Send(method, path);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("setup-not-finished", await Error(response));
        }

        // Outside the local network nothing changes.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/api/captures", "203.0.113.7")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/", "203.0.113.7")).StatusCode);
    }

    [Fact]
    public async Task Setup_opened_again_keeps_the_start_page_and_the_api()
    {
        await AddAdmin();
        await NewKey();

        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/setup")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/api/captures")).StatusCode);
    }

    [Fact]
    public async Task The_right_key_works_once_and_gives_the_session_cookie()
    {
        var key = await NewKey();

        var response = await Unlock($"  {key.ToUpperInvariant()} ");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var attributes = Cookie(response).Split("; ");
        Assert.StartsWith("squirrel.setup=", attributes[0]);
        Assert.Equal(["httponly", "max-age=3600", "path=/setup", "samesite=strict"], attributes[1..].Order());
        var again = await Unlock(key);
        Assert.Equal((HttpStatusCode.BadRequest, "wrong-key"), (again.StatusCode, await Error(again)));
    }

    [Fact]
    public async Task An_old_key_is_410()
    {
        var key = await NewKey();
        clock.Now += TimeSpan.FromHours(25);

        var response = await Unlock(key);

        Assert.Equal((HttpStatusCode.Gone, "expired-key"), (response.StatusCode, await Error(response)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"key":1}""")]
    [InlineData("""{"key":"\ud800"}""")]
    public async Task A_bad_body_is_400(string body)
    {
        await NewKey();

        var response = await Send("POST", "/setup/unlock", body: body);

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-body"), (response.StatusCode, await Error(response)));
    }

    [Fact]
    public async Task A_cross_site_unlock_is_refused()
    {
        var key = await NewKey();

        var response = await Send("POST", "/setup/unlock", body: $$"""{"key":"{{key}}"}""", headers: ("Origin", "http://evil.example"));

        Assert.Equal((HttpStatusCode.Forbidden, "forbidden-origin"), (response.StatusCode, await Error(response)));
        Assert.Equal(HttpStatusCode.OK, (await Unlock(key)).StatusCode);
    }

    [Fact]
    public async Task Five_wrong_keys_lock_the_address_for_15_minutes()
    {
        var key = await NewKey();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Unlock("wrong")).StatusCode);
        }

        foreach (var sent in new[] { "wrong", key })
        {
            var locked = await Unlock(sent);

            Assert.Equal((HttpStatusCode.TooManyRequests, "locked"), (locked.StatusCode, await Error(locked)));
            Assert.Equal(TimeSpan.FromMinutes(15), locked.Headers.RetryAfter!.Delta);
        }

        // Another address is not locked, and the lock ends.
        Assert.Equal(HttpStatusCode.BadRequest, (await Unlock("wrong", "192.168.1.21")).StatusCode);
        clock.Now += TimeSpan.FromMinutes(15);
        Assert.Equal(HttpStatusCode.OK, (await Unlock(key)).StatusCode);
    }

    [Fact]
    public async Task A_session_ends_after_an_hour_and_with_a_new_key()
    {
        var cookie = Cookie(await Unlock(await NewKey())).Split(';')[0];

        Task<HttpResponseMessage> State(string value) => Send("GET", "/setup/state", headers: ("Cookie", value));
        Assert.Equal(HttpStatusCode.OK, (await State(cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await State("squirrel.setup=nonsense")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/setup/state/")).StatusCode);

        clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(HttpStatusCode.Unauthorized, (await State(cookie)).StatusCode);

        clock.Now -= TimeSpan.FromHours(1);
        await NewKey();
        Assert.Equal(HttpStatusCode.Unauthorized, (await State(cookie)).StatusCode);
    }

    private const string Secret = "stored-github-secret-9f3a";
    private const string PublicName = "public.example.net";

    private async Task<string> Session() => Cookie(await Unlock(await NewKey())).Split(';')[0];

    private async Task<(HttpStatusCode Status, string Body)> Step(string session, string method, string path, string? body = null)
    {
        var response = await Send(method, path, body: body, headers: ("Cookie", session));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    private async Task<(HttpStatusCode Status, string Body)> Save(string session, string settings) =>
        await Step(session, "PUT", "/setup/settings", $$"""{"settings":{{settings}}}""");

    [Fact]
    public async Task A_step_is_saved_without_a_login_and_the_state_has_no_secret()
    {
        var session = await Session();
        var restart = host.Services.GetRequiredService<RestartHold>();

        var saved = await Save(session, $$"""{"github.clientSecret":"{{Secret}}"}""");

        Assert.Equal((HttpStatusCode.OK, """{"restarting":false}"""), saved);
        Assert.False(restart.WaitAsync().IsCompleted);
        var (status, body) = await Step(session, "GET", "/setup/state");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(Secret, body);
        Assert.Equal("9f3a", Json(body).GetProperty("settings").GetProperty("github.clientSecret").GetProperty("last4").GetString());
        Assert.Equal(JsonValueKind.Null, Json(body).GetProperty("publicCheck").ValueKind);
    }

    [Fact]
    public async Task A_refused_step_stores_nothing_and_holds_no_restart()
    {
        var session = await Session();

        var (status, body) = await Save(session, """{"publicAddress":"http://public.example.net"}""");

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-setting"), (status, Json(body).GetProperty("error").GetString()));
        Assert.True(host.Services.GetRequiredService<RestartHold>().WaitAsync().IsCompleted);
        Assert.Empty((await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Settings);
    }

    [Fact]
    public async Task A_check_asks_the_provider_and_stores_nothing()
    {
        var session = await Session();
        loginApps.Outcome = CheckOutcome.Wrong;

        var response = await Step(session, "POST", "/setup/check",
            $$$"""{"settings":{"github.clientId":"some-id","github.clientSecret":"{{{Secret}}}"}}""");

        Assert.Equal((HttpStatusCode.OK, """{"checks":{"github":"wrong"}}"""), response);
        Assert.Empty((await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Settings);
    }

    [Theory]
    [InlineData("PUT", "/setup/settings")]
    [InlineData("POST", "/setup/check")]
    [InlineData("POST", "/setup/public-check")]
    [InlineData("POST", "/setup/apply")]
    public async Task A_cross_site_step_is_refused(string method, string path)
    {
        var session = await Session();

        var response = await Send(method, path, body: """{"settings":{"media.enabled":true}}""",
            headers: [("Cookie", session), ("Origin", "http://evil.example")]);

        Assert.Equal((HttpStatusCode.Forbidden, "forbidden-origin"), (response.StatusCode, await Error(response)));
    }

    /// <summary>Saves the public address and starts a check. Returns the session and the path of the nonce.</summary>
    private async Task<(string Session, string Path)> StartCheck()
    {
        var session = await Session();
        await Save(session, $$"""{"publicAddress":"https://{{PublicName}}/"}""");
        var (status, body) = await Step(session, "POST", "/setup/public-check");
        Assert.Equal(HttpStatusCode.OK, status);
        var url = Json(body).GetProperty("url").GetString()!;
        Assert.StartsWith($"https://{PublicName}/setup/public-check/", url);
        return (session, new Uri(url).AbsolutePath);
    }

    private async Task<(string? Result, string? Detail)> CheckResult(string session)
    {
        var check = Json((await Step(session, "GET", "/setup/state")).Body).GetProperty("publicCheck");
        return (check.GetProperty("result").GetString(), check.GetProperty("detail").GetString());
    }

    /// <summary>The request of the browser as it arrives: from <paramref name="peer"/> with these headers, for any host name.</summary>
    private Task<HttpResponseMessage> Arrive(string path, string peer, string host, params (string Name, string Value)[] headers) =>
        Send("GET", $"http://{host}{path}", peer, headers: headers);

    [Theory]
    [InlineData(Nginx, "https", PublicName, "ok", null)]
    [InlineData("::ffff:10.0.0.5", "http, https", PublicName, "ok", null)]
    [InlineData(Nginx, "https", "PUBLIC.example.net:8443", "ok", null)]
    [InlineData(Nginx, null, PublicName, "no-https", "proxy_set_header X-Forwarded-Proto $scheme;")]
    [InlineData(Nginx, "https, http", PublicName, "no-https", "proxy_set_header X-Forwarded-Proto $scheme;")]
    [InlineData("203.0.113.7", null, "other.example.org", "wrong-proxy", null)]
    [InlineData("fd00::7", "https", PublicName, "wrong-proxy", null)]
    [InlineData(Local, "https", PublicName, "wrong-proxy", Local)]
    [InlineData(Nginx, "https", "other.example.org", "wrong-host", "other.example.org")]
    public async Task The_public_check_names_what_is_wrong(string peer, string? proto, string name, string result, string? detail)
    {
        var (session, path) = await StartCheck();
        Assert.Equal(("pending", null), await CheckResult(session));

        var response = await Arrive(path, peer, "10.0.0.9",
            proto is null ? [("X-Forwarded-Host", name)] : [("X-Forwarded-Host", name), ("X-Forwarded-Proto", proto)]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Go back to the setup page", await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal((result, detail), await CheckResult(session));
    }

    [Fact]
    public async Task Without_a_forwarded_host_the_host_header_counts()
    {
        var (session, path) = await StartCheck();

        await Arrive(path, Nginx, PublicName, ("X-Forwarded-Proto", "https"));

        Assert.Equal(("ok", null), await CheckResult(session));
    }

    [Fact]
    public async Task A_nonce_works_once()
    {
        var (session, path) = await StartCheck();

        Assert.Equal(HttpStatusCode.OK, (await Arrive(path, Nginx, PublicName, ("X-Forwarded-Proto", "https"))).StatusCode);
        var again = await Arrive(path, Nginx, PublicName);

        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal("", await again.Content.ReadAsStringAsync());
        Assert.Equal(("ok", null), await CheckResult(session));
    }

    [Fact]
    public async Task A_nonce_ends_after_two_minutes_and_with_a_new_check()
    {
        var (session, old) = await StartCheck();
        var (_, body) = await Step(session, "POST", "/setup/public-check");
        var path = new Uri(Json(body).GetProperty("url").GetString()!).AbsolutePath;

        Assert.Equal(HttpStatusCode.NotFound, (await Arrive(old, Nginx, PublicName)).StatusCode);
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(HttpStatusCode.NotFound, (await Arrive(path, Nginx, PublicName)).StatusCode);
        Assert.Equal(("expired", null), await CheckResult(session));
    }

    [Fact]
    public async Task After_setup_an_unused_nonce_is_404()
    {
        var (_, path) = await StartCheck();
        await AddAdmin();
        await host.Services.GetRequiredService<ISetupStore>().CompleteAsync(default);

        Assert.Equal(HttpStatusCode.NotFound, (await Arrive(path, Nginx, PublicName)).StatusCode);
    }

    [Fact]
    public async Task A_public_check_without_a_public_address_is_409()
    {
        // Without a stored value, the host name of AllowedHosts is the public address.
        var (status, body) = await Step(await Session(), "POST", "/setup/public-check");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.StartsWith("https://squirrel.example.com/setup/public-check/", Json(body).GetProperty("url").GetString());

        var unnamed = Host(allowedHosts: "localhost");
        var send = Client(unnamed);
        var key = await unnamed.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        async Task<HttpResponseMessage> Post(string path, string content, string? cookie)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
            request.Headers.Add(PeerHeader, Local);
            if (cookie is not null)
            {
                request.Headers.Add("Cookie", cookie);
            }

            return await send.SendAsync(request);
        }

        var session = Cookie(await Post("/setup/unlock", $$"""{"key":"{{key}}"}""", null)).Split(';')[0];
        var refused = await Post("/setup/public-check", "{}", session);

        Assert.Equal((HttpStatusCode.Conflict, "no-public-address"), (refused.StatusCode, await Error(refused)));
    }

    [Fact]
    public async Task Apply_needs_a_complete_login_and_releases_the_restart()
    {
        var session = await Session();
        var restart = host.Services.GetRequiredService<RestartHold>();
        await Save(session, """{"github.clientId":"some-id"}""");
        var waiting = restart.WaitAsync();

        var (status, body) = await Step(session, "POST", "/setup/apply");

        Assert.Equal((HttpStatusCode.Conflict, "no-login"), (status, Json(body).GetProperty("error").GetString()));
        Assert.False(waiting.IsCompleted);

        await Save(session, $$"""{"github.clientSecret":"{{Secret}}"}""");
        var version = (await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Version;

        Assert.Equal((HttpStatusCode.Accepted, """{"restarting":true}"""), await Step(session, "POST", "/setup/apply"));
        // After the answer is complete, so it can follow the answer here.
        await waiting.WaitAsync(TestWait.Hang);
        Assert.Equal(version, (await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Version);
    }

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The test server has no connection, so the header gives the peer address.</summary>
    internal sealed class PeerFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, pipeline) =>
            {
                if (context.Request.Headers.Remove(PeerHeader, out var peer))
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
                }

                return pipeline(context);
            });
            next(app);
        };
    }

    private sealed class BrokenSetupStore : ISetupStore
    {
        public Task<ItemOwner?> ClaimAsync(string epoch, AppUser account, IReadOnlySet<string> on,
            Func<ItemOwner, StoredSetting?, StoredSetting?> instanceOwner, CancellationToken ct) =>
            throw new InvalidOperationException("The store is down.");

        public Task<string> NewKeyAsync(TimeSpan lifetime, CancellationToken ct) => throw new InvalidOperationException("down");

        public Task<(KeyResult Result, string? Epoch)> UnlockAsync(string key, CancellationToken ct) => throw new InvalidOperationException("down");

        public Task<SetupState> GetAsync(CancellationToken ct) => throw new InvalidOperationException("down");

        public Task CompleteAsync(CancellationToken ct) => throw new InvalidOperationException("down");
    }
}
