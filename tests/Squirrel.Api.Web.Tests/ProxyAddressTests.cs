using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

public sealed class ProxyAddressTests : IDisposable
{
    private const string PeerHeader = "X-Test-Peer";
    private const string Browser = "192.168.1.20";
    private const string Nginx = "10.0.0.5";
    private const string PublicName = "squirrel.example.com";
    private const string Server = "10.0.0.2";

    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");
    private readonly TempFolder folderFolder = new("proxy");
    private string folder => folderFolder.FullName;
    private readonly List<IDisposable> disposables = [];
    private readonly WebApplicationFactory<Program> host;
    private readonly HttpClient client;

    public ProxyAddressTests()
    {
        File.WriteAllBytes(keyFile, new byte[32]);
        Directory.CreateDirectory(Requests);
        var factory = new WebHostFactory("Development", true,
            ("Auth:AllowedUsers", "github:42"), ("Settings:KeyFile", keyFile), ("Auth:GitHub:ClientId", "server-id"),
            ("Auth:GitHub:ClientSecret", "server-secret"), ("ReverseProxy:KnownProxies:0", Nginx), ("Requests:Folder", Requests),
            ("Proxy:StateFile", StateFile), ("AllowedHosts", $"{PublicName};localhost;127.0.0.1"));
        host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, SetupTests.PeerFilter>();
            services.AddSingleton<ILoginAppCheck>(new SettingsTests.FakeLoginApps());
            var real = (InterfaceAddresses)services.Last(s => s.ServiceType == typeof(InterfaceAddresses)).ImplementationInstance!;
            services.AddSingleton<InterfaceAddresses>(() => [.. real(), IPAddress.Parse($"::ffff:{Server}")]);
        }));
        disposables.Add(factory);
        disposables.Add(host);
        client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://127.0.0.1"),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        disposables.Add(client);
    }

    private string Requests => Path.Combine(folder, "requests");

    private string StateFile => Path.Combine(folder, "proxy-state.json");

    private string[] Left() => [.. Directory.GetFiles(Requests).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }

        keyFolder.Dispose();
        folderFolder.Dispose();
    }

    private async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Send(string method, string url, string? body = null,
        string peer = Browser, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        request.Headers.Add(PeerHeader, peer);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Admin(string method, string path, string? body = null) =>
        Send(method, path, body, headers: (WebHostFactory.TestUserHeader, "github:42"));

    private async Task<string> SetupSession(string? sent = null)
    {
        var key = await host.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var unlocked = await Send("POST", "/setup/unlock", $$"""{"key":"{{sent ?? key}}"}""");
        Assert.True(unlocked.Status == HttpStatusCode.OK, $"The unlock was refused: {(int)unlocked.Status} {unlocked.Body}");
        return Assert.Single(unlocked.Response.Headers.GetValues("Set-Cookie")).Split(';')[0];
    }

    private static string Change(string value) => $$$"""{"settings":{"proxyAddress":{{{value}}}}}""";

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    [Theory]
    [InlineData("\"203.0.113.7\"")]
    [InlineData("\"172.32.0.1\"")]
    [InlineData("\"100.64.0.1\"")]
    [InlineData("\"127.0.0.1\"")]
    [InlineData("\"169.254.1.1\"")]
    [InlineData("\"fd00::5\"")]
    [InlineData("\"10.0.0.5 10.0.0.6\"")]
    [InlineData("\"10.0.0.5,10.0.0.6\"")]
    [InlineData("\"10.5\"")]
    [InlineData("\"nginx\"")]
    [InlineData("\"" + Browser + "\"")]
    [InlineData("\"" + Server + "\"")]
    [InlineData("null")]
    public async Task A_refused_address_is_refused_in_setup_and_in_settings_with_the_reason(string value)
    {
        var session = await SetupSession();

        foreach (var (status, body, _) in new[]
        {
            await Send("PUT", "/setup/settings", Change(value), headers: ("Cookie", session)),
            await Admin("PUT", "/api/settings", Change(value)),
        })
        {
            Assert.Equal((HttpStatusCode.BadRequest, "proxyAddress"), (status, Json(body).GetProperty("name").GetString()));
            Assert.NotEmpty(Json(body).GetProperty("message").GetString()!);
        }

        Assert.Empty(Left());
        Assert.Empty((await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Settings);
    }

    [Fact]
    public void The_host_knows_its_own_addresses()
    {
        using var real = new WebHostFactory { RealOwnAddresses = true };

        Assert.Contains(IPAddress.Loopback, real.Services.GetRequiredService<OwnAddresses>()());
    }

    [Fact]
    public async Task A_refused_unlock_fails_with_its_status_and_body()
    {
        var failure = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => SetupSession("wrong"));

        Assert.Contains("400 {\"error\":\"wrong-key\"", failure.Message);
    }

    [Fact]
    public async Task The_setup_gate_reads_the_own_addresses_of_the_host()
    {
        var session = await SetupSession();

        var state = await Send("GET", $"http://{Server}/setup/state", headers: ("Cookie", session));

        Assert.Equal(HttpStatusCode.OK, state.Status);
    }

    [Fact]
    public async Task Settings_refuse_a_new_address_while_no_public_address_is_known()
    {
        using var bare = new WebHostFactory("Development", true,
            ("Auth:AllowedUsers", "github:42"), ("Settings:KeyFile", keyFile), ("Auth:GitHub:ClientId", "server-id"),
            ("Auth:GitHub:ClientSecret", "server-secret"), ("ReverseProxy:KnownProxies:0", Nginx), ("Requests:Folder", Requests),
            ("Proxy:StateFile", StateFile), ("AllowedHosts", "*"));
        using var admin = bare.CreateClient();
        admin.DefaultRequestHeaders.Add(WebHostFactory.TestUserHeader, "github:42");

        var refused = await admin.PutAsync("/api/settings", new StringContent(Change("\"10.0.0.6\""), Encoding.UTF8, "application/json"));

        var body = Json(await refused.Content.ReadAsStringAsync());
        Assert.Equal((HttpStatusCode.BadRequest, "proxyAddress", "Save the public address first."),
            (refused.StatusCode, body.GetProperty("name").GetString(), body.GetProperty("message").GetString()));
        Assert.Empty(Left());

        var together = await admin.PutAsync("/api/settings", new StringContent(
            """{"settings":{"proxyAddress":"10.0.0.6","publicAddress":"https://squirrel.example.com"}}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Accepted, together.StatusCode);
        Assert.Equal(["try-proxy"], Left());
    }

    [Theory]
    [InlineData("10.0.0.6")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.2")]
    public async Task A_setup_step_asks_root_to_set_the_address(string address)
    {
        var session = await SetupSession();

        var saved = await Send("PUT", "/setup/settings", Change($"\"{address}\""), headers: ("Cookie", session));

        Assert.Equal((HttpStatusCode.OK, """{"restarting":true}"""), (saved.Status, saved.Body));
        Assert.Equal(["set-proxy"], Left());
    }

    [Fact]
    public async Task A_save_says_when_root_cannot_be_asked_for_the_new_address()
    {
        Directory.Delete(Requests);

        var saved = await Admin("PUT", "/api/settings", Change("\"10.0.0.6\""));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "no-proxy-request"), (saved.Status, Json(saved.Body).GetProperty("error").GetString()));
    }

    [Fact]
    public async Task A_setup_step_says_when_root_cannot_be_asked_for_the_new_address()
    {
        var session = await SetupSession();
        Directory.Delete(Requests);

        var saved = await Send("PUT", "/setup/settings", Change("\"10.0.0.6\""), headers: ("Cookie", session));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "no-proxy-request"), (saved.Status, Json(saved.Body).GetProperty("error").GetString()));
    }

    [Fact]
    public async Task The_address_that_counts_already_asks_nothing()
    {
        var saved = await Admin("PUT", "/api/settings", Change($"\"{Nginx}\""));

        Assert.Equal((HttpStatusCode.Accepted, """{"restarting":true}"""), (saved.Status, saved.Body));
        Assert.Empty(Left());
    }

    [Fact]
    public async Task Settings_put_the_address_on_trial_and_show_the_server_value_and_the_trial()
    {
        var saved = await Admin("PUT", "/api/settings", Change("\"10.0.0.6\""));

        Assert.Equal((HttpStatusCode.Accepted, """{"restarting":true,"proxyTrial":true}"""), (saved.Status, saved.Body));
        Assert.Equal(["try-proxy"], Left());
        File.WriteAllText(StateFile, """{"state":"pending","address":"10.0.0.6","previous":"10.0.0.5","until":"2026-12-27T12:10:00Z"}""");
        var read = Json((await Admin("GET", "/api/settings")).Body);
        Assert.Equal($$"""{"source":"server","isSet":true,"value":"{{Nginx}}"}""", read.GetProperty("settings").GetProperty("proxyAddress").GetRawText());
        Assert.Equal("pending", read.GetProperty("proxyChange").GetProperty("state").GetString());
        Assert.Equal("10.0.0.5", read.GetProperty("proxyChange").GetProperty("previous").GetString());
    }

    [Theory]
    [InlineData(Nginx, "pending", Nginx, true)]
    [InlineData(Nginx, "pending", "10.0.0.6", false)]
    [InlineData(Nginx, "reverted", Nginx, false)]
    [InlineData("10.0.0.6", "pending", Nginx, false)]
    public async Task A_check_from_settings_works_while_setup_is_closed_and_keeps_the_address_it_passed_through(
        string peer, string state, string onTrial, bool kept)
    {
        File.WriteAllText(StateFile, $$"""{"state":"{{state}}","address":"{{onTrial}}","previous":"10.0.0.4","until":"2026-12-27T12:10:00Z"}""");
        var started = await Admin("POST", "/api/settings/public-check");
        var path = new Uri(Json(started.Body).GetProperty("url").GetString()!).AbsolutePath;

        var arrived = await Send("GET", path, peer: peer, headers: [("X-Forwarded-Proto", "https"), ("X-Forwarded-Host", PublicName)]);

        Assert.Equal(HttpStatusCode.OK, arrived.Status);
        Assert.Equal(kept ? ["keep-proxy"] : [], Left());
    }

    [Fact]
    public async Task Only_an_admin_starts_the_check_from_settings() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("POST", "/api/settings/public-check")).Status);

    [Fact]
    public async Task The_command_prints_the_stored_address_for_root()
    {
        var output = new StringWriter();
        var stored = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ProxyAddress"] = "10.0.0.6" }).Build();

        Assert.Equal(0, await ProxyAddressCommand.WriteAsync(stored, output));
        Assert.Equal("10.0.0.6", output.ToString().Trim());
        Assert.Equal(1, await ProxyAddressCommand.WriteAsync(new ConfigurationBuilder().Build(), output));
    }
}
