using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET and PUT /api/settings and POST /api/settings/check (capture contract v15).</summary>
public sealed class SettingsTests : IDisposable
{
    private const string Admin = "github:42";
    private const string Plain = "github:43";

    private const string ServerGitHubSecret = "server-github-secret-value";
    private const string ServerMicrosoftSecret = "server-microsoft-secret-value";
    private const string StoredSecret = "stored-github-secret-9f3a";
    private const string Token = "sk-ant-stored-token-value-7c1d";

    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");
    private readonly FakeLoginApps loginApps = new();
    private readonly Logs logs = new();
    private readonly List<IDisposable> hosts = [];

    private InterfaceAddresses? interfaces;

    public SettingsTests() => File.WriteAllBytes(keyFile, new byte[32]);

    public void Dispose()
    {
        hosts.ForEach(h => h.Dispose());
        keyFolder.Dispose();
    }

    /// <summary>A host with a GitHub login in the server files, and more settings on top.</summary>
    private (WebApplicationFactory<Program> Host, HttpClient Client) Start(params (string, string?)[] more)
    {
        var factory = new WebHostFactory("Development", true,
        [
            ("Auth:AllowedUsers", $"{Admin},{Plain}"),
            ("Settings:KeyFile", keyFile),
            ("Auth:GitHub:ClientId", "server-id"),
            ("Auth:GitHub:ClientSecret", ServerGitHubSecret),
            .. more,
        ]);
        var host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services => services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));
            builder.ConfigureTestServices(services => services.AddSingleton<ILoginAppCheck>(loginApps));
            if (interfaces is not null)
            {
                builder.ConfigureTestServices(services => services.AddSingleton(interfaces));
            }
        });
        hosts.Add(host);
        hosts.Add(factory);
        return (host, host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false }));
    }

    private static async Task<(HttpStatusCode Status, string Body)> Send(HttpClient client, string method, string path, string? user,
        string? body = null, string? origin = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Task<(HttpStatusCode Status, string Body)> Put(HttpClient client, string body, string user = Admin) =>
        Send(client, "PUT", "/api/settings", user, body);

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    private static async Task<IReadOnlyList<StoredSetting>> Stored(WebApplicationFactory<Program> host) =>
        (await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Settings;

    private static async Task<JsonElement> Get(HttpClient client)
    {
        var (status, body) = await Send(client, "GET", "/api/settings", Admin);
        Assert.Equal(HttpStatusCode.OK, status);
        return Json(body).GetProperty("settings");
    }

    [Theory]
    [InlineData(1, 2, "This is the address of this server. Give the address of nginx.")]
    [InlineData(int.MaxValue, 3, "Squirrel cannot read the addresses of this server now. Try again.")]
    public async Task A_save_of_the_nginx_address_reads_a_changing_interface_list_again(int failures, int reads, string message)
    {
        var reader = new SetupTests.FailingInterfaces(typeof(ArgumentException), failures);
        interfaces = reader.Read;
        var (host, client) = Start();

        var (status, body) = await Put(client, """{"settings":{"proxyAddress":"10.0.0.2"}}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(("proxyAddress", message), (Json(body).GetProperty("name").GetString(), Json(body).GetProperty("message").GetString()));
        Assert.Equal(reads, reader.Reads);
        Assert.Empty(await Stored(host));
        Assert.Equal(failures > 1, logs.Lines.Any(line => line.Contains("Cannot read the addresses of this server.") && line.Contains(nameof(ArgumentException))));
    }

    [Theory]
    [InlineData("GET", "/api/settings")]
    [InlineData("PUT", "/api/settings")]
    [InlineData("POST", "/api/settings/check")]
    public async Task Only_an_admin_reaches_the_settings_routes(string method, string path)
    {
        var (host, client) = Start();
        var body = method == "GET" ? null : $$$"""{"settings":{"github.clientSecret":"{{{StoredSecret}}}"}}""";

        Assert.Equal((HttpStatusCode.Unauthorized, ""), await Send(client, method, path, null, body));
        Assert.Equal((HttpStatusCode.Forbidden, ""), await Send(client, method, path, Plain, body));
        Assert.Equal((HttpStatusCode.Forbidden, ""), await Send(client, method, path, "github:99", body));
        Assert.Empty(await Stored(host));
        Assert.Empty(loginApps.Asked);
    }

    [Fact]
    public async Task A_cross_site_write_is_refused()
    {
        var (host, client) = Start();

        foreach (var (method, path) in new[] { ("PUT", "/api/settings"), ("POST", "/api/settings/check") })
        {
            var (status, body) = await Send(client, method, path, Admin, """{"settings":{"github.clientId":"other"}}""", "https://evil.example");

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal("forbidden-origin", Json(body).GetProperty("error").GetString());
        }

        Assert.Empty(await Stored(host));
    }

    [Fact]
    public async Task Get_has_no_secret_in_the_body()
    {
        var (_, client) = Start(("Auth:Microsoft:ClientId", "11111111-1111-1111-1111-111111111111"),
            ("Auth:Microsoft:ClientSecret", ServerMicrosoftSecret), ("CLAUDE_CODE_OAUTH_TOKEN", "sk-ant-server-token-value-0000"),
            ("Media:AzureSpeech:Key", "server-speech-key-value"), ("AllowedHosts", "localhost;squirrel.example.com"));
        Assert.Equal(HttpStatusCode.Accepted, (await Put(client,
            $$$"""{"settings":{"github.clientSecret":"{{{StoredSecret}}}","claude.token":"{{{Token}}}","media.enabled":true}}""")).Status);

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/settings");
        request.Headers.Add(WebHostFactory.TestUserHeader, Admin);
        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        foreach (var secret in new[] { StoredSecret, Token, ServerGitHubSecret, ServerMicrosoftSecret, "sk-ant-server-token-value-0000", "server-speech-key-value" })
        {
            Assert.DoesNotContain(secret, body);
        }

        var settings = Json(body).GetProperty("settings");
        Assert.Equal(
            ["claude.token", "github.clientId", "github.clientSecret", "media.enabled", "media.screen", "microsoft.accounts", "microsoft.clientId",
                "microsoft.clientSecret",
                "proxyAddress", "publicAddress", "speech.endpoint", "speech.key"],
            settings.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var secretView = settings.GetProperty("github.clientSecret");
        Assert.Equal(("stored", true, "9f3a"), (secretView.GetProperty("source").GetString()!,
            secretView.GetProperty("isSet").GetBoolean(), secretView.GetProperty("last4").GetString()!));
        Assert.EndsWith("Z", secretView.GetProperty("updatedAt").GetString());
        Assert.False(secretView.TryGetProperty("value", out _));
        Assert.Equal("""{"source":"server","isSet":true,"value":"server-id"}""", settings.GetProperty("github.clientId").GetRawText());
        Assert.Equal("""{"source":"server","isSet":true}""", settings.GetProperty("microsoft.clientSecret").GetRawText());
        Assert.Equal("""{"source":"server","isSet":true,"value":"https://squirrel.example.com"}""", settings.GetProperty("publicAddress").GetRawText());
        Assert.Equal("""{"source":"server","isSet":null}""", settings.GetProperty("speech.key").GetRawText());
        Assert.True(settings.GetProperty("media.enabled").GetProperty("value").GetBoolean());
    }

    [Theory]
    [InlineData(0, true, "true")]
    [InlineData(0, false, "false")]
    [InlineData(0, null, "null")]
    [InlineData(3, true, "null")]
    public async Task The_worker_settings_say_what_a_fresh_heartbeat_says(int ageMinutes, bool? set, string isSet)
    {
        // A web host that has the values itself still shows only what the worker says of them.
        var (host, client) = Start(("CLAUDE_CODE_OAUTH_TOKEN", "sk-ant-server-token-value-0000"), ("Media:Enabled", "true"),
            ("Media:AzureSpeech:Endpoint", "https://server-speech.example.com"), ("Media:AzureSpeech:Key", "server-speech-key-value"));
        await host.Services.GetRequiredService<IHeartbeatStore>().BeatAsync(WorkerHeartbeat.Pipeline,
            new Heartbeat(DateTimeOffset.UtcNow.AddMinutes(-ageMinutes), Server: new ServerSettings(set, set, set, set)), CancellationToken.None);

        var (status, body) = await Send(client, "GET", "/api/settings", Admin);

        Assert.Equal(HttpStatusCode.OK, status);
        var settings = Json(body).GetProperty("settings");
        foreach (var name in new[] { "claude.token", "media.enabled", "speech.endpoint", "speech.key" })
        {
            Assert.Equal($$"""{"source":"server","isSet":{{isSet}}}""", settings.GetProperty(name).GetRawText());
        }

        Assert.Equal("""{"source":"server","isSet":null}""", settings.GetProperty("media.screen").GetRawText());

        Assert.DoesNotContain("sk-ant-server-token-value-0000", body);
        Assert.DoesNotContain("server-speech", body);
    }

    [Fact]
    public async Task Each_worker_setting_has_its_own_answer_and_a_stored_value_counts_over_it()
    {
        var (host, client) = Start();
        await host.Services.GetRequiredService<IHeartbeatStore>().BeatAsync(WorkerHeartbeat.Pipeline,
            new Heartbeat(DateTimeOffset.UtcNow, Server: new ServerSettings(false, true, false, true)), CancellationToken.None);

        async Task<bool?[]> IsSet()
        {
            var settings = Json((await Send(client, "GET", "/api/settings", Admin)).Body).GetProperty("settings");
            return new[] { "claude.token", "media.enabled", "speech.endpoint", "speech.key" }.Select(name =>
                settings.GetProperty(name).GetProperty("isSet") is { ValueKind: JsonValueKind.Null } ? (bool?)null
                    : settings.GetProperty(name).GetProperty("isSet").GetBoolean()).ToArray();
        }

        Assert.Equal([false, true, false, true], await IsSet());
        Assert.Equal(HttpStatusCode.Accepted, (await Put(client, $$$"""{"settings":{"claude.token":"{{{Token}}}"}}""")).Status);
        Assert.Equal([true, true, false, true], await IsSet());
    }

    [Theory]
    [InlineData(MediaState.Off, 0, false)]
    [InlineData(MediaState.Ready, 0, true)]
    [InlineData(MediaState.Downloading, 0, true)]
    [InlineData(MediaState.Failed, 0, true)]
    [InlineData(MediaState.Ready, 3, null)]
    public async Task A_server_media_switch_says_what_a_fresh_worker_runs_with(MediaState state, int ageMinutes, bool? effective)
    {
        var (host, client) = Start();
        await host.Services.GetRequiredService<IHeartbeatStore>().BeatAsync(WorkerHeartbeat.Pipeline,
            new Heartbeat(DateTimeOffset.UtcNow.AddMinutes(-ageMinutes), new MediaStatus(state)), CancellationToken.None);

        async Task<JsonElement> Media() =>
            Json((await Send(client, "GET", "/api/settings", Admin)).Body).GetProperty("settings").GetProperty("media.enabled");

        var server = await Media();
        Assert.Equal(effective, server.TryGetProperty("effective", out var on) ? on.GetBoolean() : null);

        Assert.Equal(HttpStatusCode.Accepted, (await Put(client, """{"settings":{"media.enabled":false}}""")).Status);
        Assert.False((await Media()).TryGetProperty("effective", out _));
    }

    [Fact]
    public async Task A_stored_screen_setting_is_a_boolean()
    {
        var (_, client) = Start();

        Assert.Equal(HttpStatusCode.BadRequest, (await Put(client, """{"settings":{"media.screen":"false"}}""")).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Put(client, """{"settings":{"media.screen":false}}""")).Status);

        var screen = Json((await Send(client, "GET", "/api/settings", Admin)).Body).GetProperty("settings").GetProperty("media.screen");
        Assert.Equal(("stored", false), (screen.GetProperty("source").GetString()!, screen.GetProperty("value").GetBoolean()));
    }

    [Theory]
    [InlineData(BackfillWait.Limit, "2027-01-01T02:00:00Z", "2027-01-01T02:00:00.000Z")]
    [InlineData(BackfillWait.Login, null, null)]
    public async Task The_backfill_says_why_and_until_when_it_waits(string wait, string? until, string? shown)
    {
        var (host, client) = Start();
        await host.Services.GetRequiredService<IHeartbeatStore>().BeatAsync(WorkerHeartbeat.Pipeline,
            new Heartbeat(DateTimeOffset.UtcNow, BackfillLeft: 3,
                BackfillWait: new BackfillWait(wait, until is null ? null : DateTimeOffset.Parse(until, System.Globalization.CultureInfo.InvariantCulture))),
            CancellationToken.None);

        var answered = Json((await Send(client, "GET", "/api/settings", Admin)).Body).GetProperty("backfill").GetProperty("wait");

        Assert.Equal((wait, shown), (answered.GetProperty("for").GetString(), answered.GetProperty("until").GetString()));
    }

    [Theory]
    [InlineData(0, 120, 120)]
    [InlineData(0, 0, null)]
    [InlineData(0, null, null)]
    [InlineData(5, 120, null)]
    public async Task The_backfill_says_how_many_older_items_a_fresh_heartbeat_counts(int ageMinutes, int? counted, int? left)
    {
        var (host, client) = Start();
        await host.Services.GetRequiredService<IHeartbeatStore>().BeatAsync(WorkerHeartbeat.Pipeline,
            new Heartbeat(DateTimeOffset.UtcNow.AddMinutes(-ageMinutes), BackfillLeft: counted), CancellationToken.None);

        var backfill = Json((await Send(client, "GET", "/api/settings", Admin)).Body).GetProperty("backfill");

        Assert.Equal(left, backfill.ValueKind == JsonValueKind.Null ? null : backfill.GetProperty("left").GetInt32());
    }

    [Fact]
    public async Task A_save_ends_the_wait_of_a_setup_step()
    {
        var (host, client) = Start();
        var restart = host.Services.GetRequiredService<RestartHold>();
        restart.Hold();
        var waiting = restart.WaitAsync();

        Assert.Equal(HttpStatusCode.Accepted, (await Put(client, $$$"""{"settings":{"claude.token":"{{{Token}}}"}}""")).Status);

        Assert.True(waiting.IsCompleted);
    }

    [Fact]
    public async Task A_save_stores_encrypted_values_and_null_gives_the_server_value_again()
    {
        var (host, client) = Start();

        var (status, body) = await Put(client, $$$"""{"settings":{"github.clientId":"stored-id","claude.token":"{{{Token}}}"}}""");

        Assert.Equal((HttpStatusCode.Accepted, """{"restarting":true}"""), (status, body));
        var token = (await Stored(host)).Single(s => s.Name == "claude.token");
        Assert.Equal(Token, new SettingsCipher(new byte[32]).TryUnprotect(token.Name, token.Data));
        Assert.Equal("7c1d", token.Last4);
        Assert.Equal("stored-id", (await Get(client)).GetProperty("github.clientId").GetProperty("value").GetString());

        Assert.Equal(HttpStatusCode.Accepted, (await Put(client, """{"settings":{"github.clientId":null}}""")).Status);

        Assert.Equal("server-id", (await Get(client)).GetProperty("github.clientId").GetProperty("value").GetString());
        Assert.Equal(["claude.token"], (await Stored(host)).Select(s => s.Name));
    }

    [Fact]
    public async Task The_logs_of_a_save_have_the_names_and_no_values()
    {
        var (_, client) = Start();

        await Put(client, $$$"""{"settings":{"github.clientSecret":"{{{StoredSecret}}}","claude.token":"{{{Token}}}"}}""");
        await Send(client, "POST", "/api/settings/check", Admin, $$$"""{"settings":{"github.clientSecret":"{{{StoredSecret}}}"}}""");
        await Put(client, $$$"""{"settings":{"claude.token":"{{{Token}}} with space"}}""");

        Assert.Contains(logs.Lines, l => l.Contains("github:42 saved the settings github.clientSecret, claude.token."));
        foreach (var secret in new[] { StoredSecret, Token, ServerGitHubSecret })
        {
            Assert.DoesNotContain(logs.Lines, l => l.Contains(secret));
        }
    }

    [Theory]
    [InlineData("""{"settings":{"github.clientSecret":null}}""")]
    [InlineData("""{"settings":{"github.clientId":null}}""")]
    [InlineData("""{"settings":{"github.clientSecret":null,"claude.token":"sk-ant-stored-token-value-7c1d"}}""")]
    public async Task Removing_the_only_login_is_409_and_nothing_is_stored(string change)
    {
        // The only login is a stored one, so null removes it.
        var (host, client) = Start(("Auth:GitHub:ClientId", ""), ("Auth:GitHub:ClientSecret", ""));
        var store = host.Services.GetRequiredService<ISettingsStore>();
        var cipher = new SettingsCipher(new byte[32]);
        await store.WriteAsync(new Dictionary<string, StoredSetting?>
        {
            ["github.clientId"] = new("github.clientId", cipher.Protect("github.clientId", "stored-id"), null, DateTimeOffset.UnixEpoch),
            ["github.clientSecret"] = new("github.clientSecret", cipher.Protect("github.clientSecret", StoredSecret), "9f3a", DateTimeOffset.UnixEpoch),
        }, default);

        var (status, body) = await Put(client, change);

        Assert.Equal((HttpStatusCode.Conflict, "no-login-left"), (status, Json(body).GetProperty("error").GetString()));
        Assert.Equal(1, (await store.ReadAsync(default)).Version);
        Assert.Equal(["github.clientId", "github.clientSecret"], (await Stored(host)).Select(s => s.Name));
    }

    [Fact]
    public async Task The_login_of_the_caller_goes_only_when_another_admin_uses_another_one()
    {
        var (host, client) = Start(("Auth:GitHub:ClientId", ""), ("Auth:GitHub:ClientSecret", ""));
        Assert.Equal(HttpStatusCode.Accepted, (await Put(client,
            """{"settings":{"github.clientId":"stored-id","github.clientSecret":"s","microsoft.clientId":"11111111-1111-1111-1111-111111111111","microsoft.clientSecret":"m"}}""")).Status);
        const string removeOwn = """{"settings":{"github.clientSecret":null}}""";

        Assert.Equal(HttpStatusCode.Conflict, (await Put(client, removeOwn)).Status);

        var users = host.Services.GetRequiredService<IUserStore>();
        await users.AddAsync(new AppUser("aad", "tid:oid", null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
        Assert.Equal(HttpStatusCode.Conflict, (await Put(client, removeOwn)).Status);

        await users.SetRoleAsync("aad", "tid:oid", UserRole.Admin, default);
        Assert.Equal(HttpStatusCode.Accepted, (await Put(client, removeOwn)).Status);
    }

    [Theory]
    [InlineData("""{"settings":{"github.clientSecret":"typo"}}""", "stored-id", "typo")]
    // The server id with the stored secret of another app.
    [InlineData("""{"settings":{"github.clientId":null}}""", "server-id", StoredSecret)]
    public async Task A_wrong_pair_for_the_only_login_is_409_and_nothing_is_stored(string change, string id, string secret)
    {
        var (host, client) = Start();
        Assert.Equal(HttpStatusCode.Accepted,
            (await Put(client, $$$"""{"settings":{"github.clientId":"stored-id","github.clientSecret":"{{{StoredSecret}}}"}}""")).Status);
        var store = host.Services.GetRequiredService<ISettingsStore>();
        var version = (await store.ReadAsync(default)).Version;
        loginApps.Outcome = CheckOutcome.Wrong;
        loginApps.Asked.Clear();

        var (status, body) = await Put(client, change);

        Assert.Equal((HttpStatusCode.Conflict, "no-login-left"), (status, Json(body).GetProperty("error").GetString()));
        Assert.Equal([("github", id, secret)], loginApps.Asked);
        Assert.Equal(version, (await store.ReadAsync(default)).Version);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"typo\"")]
    public async Task A_wrong_unchanged_second_login_does_not_count(string secret)
    {
        var (host, client) = Start(("Auth:GitHub:ClientId", ""), ("Auth:GitHub:ClientSecret", ""));
        Assert.Equal(HttpStatusCode.Accepted, (await Put(client,
            """{"settings":{"github.clientId":"stored-id","github.clientSecret":"s","microsoft.clientId":"11111111-1111-1111-1111-111111111111","microsoft.clientSecret":"m"}}""")).Status);
        await host.Services.GetRequiredService<IUserStore>().AddAsync(
            new AppUser("aad", "tid:oid", null, null, UserRole.Admin, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
        loginApps.WrongProviders.UnionWith(["aad", "github"]);
        loginApps.Asked.Clear();

        var (status, body) = await Put(client, $$$"""{"settings":{"github.clientSecret":{{{secret}}}}}""");

        Assert.Equal((HttpStatusCode.Conflict, "no-login-left"), (status, Json(body).GetProperty("error").GetString()));
        Assert.Contains(("aad", "11111111-1111-1111-1111-111111111111", "m"), loginApps.Asked);
        Assert.Equal(1, (await host.Services.GetRequiredService<ISettingsStore>().ReadAsync(default)).Version);
    }

    [Fact]
    public async Task A_speech_row_of_an_old_key_does_not_complete_the_pair()
    {
        var (host, client) = Start();
        var old = new SettingsCipher(Enumerable.Repeat((byte)1, 32).ToArray());
        var store = host.Services.GetRequiredService<ISettingsStore>();
        await store.WriteAsync(new Dictionary<string, StoredSetting?>
        {
            ["speech.key"] = new("speech.key", old.Protect("speech.key", "old-key"), null, DateTimeOffset.UnixEpoch),
        }, default);

        var (status, body) = await Put(client, """{"settings":{"speech.endpoint":"https://speech.example.com"}}""");

        Assert.Equal((HttpStatusCode.BadRequest, "speech.endpoint"), (status, Json(body).GetProperty("name").GetString()));
        Assert.Equal(1, (await store.ReadAsync(default)).Version);
    }

    [Fact]
    public async Task A_save_that_keeps_the_login_pairs_asks_no_provider()
    {
        var (_, client) = Start();
        loginApps.Outcome = CheckOutcome.Wrong;

        var (status, _) = await Put(client, $$$"""{"settings":{"github.clientId":"server-id","claude.token":"{{{Token}}}"}}""");

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Empty(loginApps.Asked);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"settings":{}}""")]
    [InlineData("""{"settings":[]}""")]
    [InlineData("""{"settings":{"claude.token":"\ud800"}}""")]
    public async Task A_bad_body_is_400(string sent)
    {
        var (_, client) = Start();

        foreach (var (method, path) in new[] { ("PUT", "/api/settings"), ("POST", "/api/settings/check") })
        {
            var (status, body) = await Send(client, method, path, Admin, sent);

            Assert.Equal((HttpStatusCode.BadRequest, "invalid-body"), (status, Json(body).GetProperty("error").GetString()));
        }
    }

    [Theory]
    [InlineData("instanceOwner", "\"github:42\"")]
    [InlineData("unknown", "\"x\"")]
    [InlineData("claude.token", "\"not-a-token\"")]
    [InlineData("media.enabled", "\"true\"")]
    [InlineData("github.clientId", "7")]
    [InlineData("speech.key", "\"only-one-of-the-pair\"")]
    public async Task A_bad_setting_is_400_with_its_name_and_nothing_is_stored(string name, string value)
    {
        var (host, client) = Start();

        var (status, body) = await Put(client, $$$"""{"settings":{"github.clientId":"new-id","{{{name}}}":{{{value}}}}}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(("invalid-setting", name), (Json(body).GetProperty("error").GetString(), Json(body).GetProperty("name").GetString()));
        Assert.Empty(await Stored(host));
    }

    [Fact]
    public async Task Without_a_usable_key_file_a_save_is_503_and_nothing_is_stored()
    {
        var (host, client) = Start(("Settings:KeyFile", keyFile + ".missing"));

        var (status, body) = await Put(client, """{"settings":{"github.clientId":"new-id"}}""");

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "no-settings-key"), (status, Json(body).GetProperty("error").GetString()));
        Assert.Empty(await Stored(host));
    }

    [Fact]
    public async Task A_check_uses_the_new_value_with_the_current_one_and_stores_nothing()
    {
        var (host, client) = Start();
        loginApps.Outcome = CheckOutcome.Wrong;

        var (status, body) = await Send(client, "POST", "/api/settings/check", Admin,
            $$$"""{"settings":{"github.clientSecret":"wrong-secret","microsoft.clientSecret":"no-id","claude.token":"{{{Token}}}"}}""");

        Assert.Equal((HttpStatusCode.OK, """{"checks":{"github":"wrong","claude":"valid"}}"""), (status, body));
        Assert.Equal([("github", "server-id", "wrong-secret")], loginApps.Asked);
        Assert.Empty(await Stored(host));
    }

    [Theory]
    [InlineData(CheckOutcome.WrongClientId, "clientId")]
    [InlineData(CheckOutcome.WrongSecret, "clientSecret")]
    public async Task A_check_says_which_value_is_wrong(CheckOutcome outcome, string field)
    {
        var (_, client) = Start();
        loginApps.Outcome = outcome;

        var (status, body) = await Send(client, "POST", "/api/settings/check", Admin, """{"settings":{"github.clientSecret":"wrong-secret"}}""");

        Assert.Equal((HttpStatusCode.OK, $$$"""{"checks":{"github":"wrong"},"wrongFields":{"github":"{{{field}}}"}}"""), (status, body));
    }

    [Theory]
    [InlineData(CheckOutcome.WrongClientId)]
    [InlineData(CheckOutcome.WrongSecret)]
    public async Task A_wrong_client_id_or_secret_for_the_only_login_is_not_stored(CheckOutcome outcome)
    {
        var (host, client) = Start();
        loginApps.Outcome = outcome;

        var (status, body) = await Put(client, """{"settings":{"github.clientSecret":"wrong-secret"}}""");

        Assert.Equal((HttpStatusCode.Conflict, "no-login-left"), (status, Json(body).GetProperty("error").GetString()));
        Assert.Empty(await Stored(host));
    }

    [Theory]
    [InlineData("11111111-1111-1111-1111-111111111111", "11111111-1111-1111-1111-111111111111")]
    [InlineData("", null)]
    public async Task The_settings_name_the_app_of_OneDrive(string configured, string? shown)
    {
        var (_, client) = Start(("OneDrive:ClientId", configured));

        var (status, body) = await Send(client, "GET", "/api/settings", Admin);

        Assert.Equal((HttpStatusCode.OK, shown), (status, Json(body).GetProperty("oneDriveClientId").GetString()));
    }

    [Theory]
    [InlineData(false, "common", """{"error":"invalid_request","error_description":"AADSTS9002346: for Microsoft Account users only."}""", CheckOutcome.WrongAccounts)]
    [InlineData(true, "consumers", """{"error":"invalid_request","error_description":"AADSTS9002332: for Azure Active Directory users only."}""", CheckOutcome.WrongAccounts)]
    [InlineData(true, "consumers", """{"error":"unauthorized_client","error_description":"The client is not enabled for consumers."}""", CheckOutcome.WrongAccounts)]
    [InlineData(true, "consumers", """{"error":"unauthorized_client","error_description":"The client does not exist or is not enabled for consumers."}""", CheckOutcome.WrongAccounts)]
    [InlineData(true, "consumers", """{"error":"invalid_grant","error_codes":[70000]}""", CheckOutcome.Valid)]
    public async Task The_check_of_a_Microsoft_app_asks_at_the_address_of_the_accounts(bool personalOnly, string segment, string answer,
        CheckOutcome expected)
    {
        var handler = new Answering(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(answer) });
        using var http = new HttpClient(handler);

        Assert.Equal(expected, await new LoginAppCheck(http).CheckAsync("aad", "id", "secret", personalOnly, default));

        Assert.Equal($"https://login.microsoftonline.com/{segment}/oauth2/v2.0/token", handler.Url!.AbsoluteUri);
    }

    [Fact]
    public async Task A_change_of_the_accounts_alone_is_checked_and_a_wrong_choice_is_named()
    {
        var (_, client) = Start(("Auth:Microsoft:ClientId", "11111111-1111-1111-1111-111111111111"), ("Auth:Microsoft:ClientSecret", "m"));
        loginApps.Outcome = CheckOutcome.WrongAccounts;

        var (status, body) = await Send(client, "POST", "/api/settings/check", Admin, """{"settings":{"microsoft.accounts":"personal"}}""");

        Assert.Equal((HttpStatusCode.OK, """{"checks":{"microsoft":"wrong-accounts"}}"""), (status, body));
        Assert.Equal([true], loginApps.PersonalOnly);
    }

    [Fact]
    public async Task Accounts_that_Microsoft_does_not_accept_for_the_only_login_are_409()
    {
        var (host, client) = Start(("Auth:GitHub:ClientId", ""), ("Auth:GitHub:ClientSecret", ""),
            ("Auth:Microsoft:ClientId", "11111111-1111-1111-1111-111111111111"), ("Auth:Microsoft:ClientSecret", "m"));
        loginApps.Outcome = CheckOutcome.WrongAccounts;

        var (status, _) = await Put(client, """{"settings":{"microsoft.accounts":"personal"}}""");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Empty(await Stored(host));
    }

    [Theory]
    [InlineData("aad:72f988bf-86f1-41af-91ab-2d7cd011db47:o", HttpStatusCode.Conflict)]
    [InlineData("aad:9188040d-6c67-4c5b-b112-36a304b66dad:o", HttpStatusCode.Accepted)]
    public async Task Only_personal_accounts_does_not_end_the_login_of_a_work_account_that_saves_it(string admin, HttpStatusCode expected)
    {
        var (_, client) = Start(("Auth:AllowedUsers", admin), ("Auth:Microsoft:ClientId", "11111111-1111-1111-1111-111111111111"),
            ("Auth:Microsoft:ClientSecret", "m"));

        Assert.Equal(expected, (await Put(client, """{"settings":{"microsoft.accounts":"personal"}}""", admin)).Status);
    }

    [Fact]
    public async Task With_the_provider_down_the_check_warns_and_saving_is_possible()
    {
        var (_, client) = Start();
        loginApps.Outcome = CheckOutcome.Unreachable;
        const string change = """{"settings":{"github.clientSecret":"new-secret"}}""";

        Assert.Equal("""{"checks":{"github":"unreachable"}}""", (await Send(client, "POST", "/api/settings/check", Admin, change)).Body);
        Assert.Equal(HttpStatusCode.Accepted, (await Put(client, change)).Status);
    }

    [Theory]
    [InlineData("github", 200, """{"error":"bad_verification_code"}""", CheckOutcome.Valid)]
    [InlineData("github", 200, """{"error":"incorrect_client_credentials"}""", CheckOutcome.WrongSecret)]
    [InlineData("github", 404, """{"error":"Not Found"}""", CheckOutcome.WrongClientId)]
    [InlineData("github", 503, "down", CheckOutcome.Unreachable)]
    [InlineData("github", 200, """{"error":"slow_down"}""", CheckOutcome.Unreachable)]
    [InlineData("github", 200, "[]", CheckOutcome.Unreachable)]
    [InlineData("aad", 400, """{"error":"invalid_grant","error_codes":[70000]}""", CheckOutcome.Valid)]
    [InlineData("aad", 400, """{"error":"invalid_grant","error_codes":[9002313]}""", CheckOutcome.Unreachable)]
    [InlineData("aad", 401, """{"error":"invalid_client","error_codes":[7000215]}""", CheckOutcome.WrongSecret)]
    [InlineData("aad", 401, """{"error":"invalid_client","error_codes":[7000222]}""", CheckOutcome.WrongSecret)]
    [InlineData("aad", 401, """{"error":"invalid_client","error_codes":[7000218]}""", CheckOutcome.Wrong)]
    [InlineData("aad", 400, """{"error":"unauthorized_client","error_codes":[700016]}""", CheckOutcome.WrongClientId)]
    [InlineData("aad", 500, """{"error":"server_error"}""", CheckOutcome.Unreachable)]
    public async Task The_answer_of_the_provider_gives_the_outcome(string provider, int status, string answer, CheckOutcome expected)
    {
        var handler = new Answering(() => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(answer) });
        using var http = new HttpClient(handler);

        Assert.Equal(expected, await new LoginAppCheck(http).CheckAsync(provider, "id", "secret", false, default));

        Assert.Equal(provider == "github" ? "github.com" : "login.microsoftonline.com", handler.Url!.Host);
        Assert.Contains("client_id=id&client_secret=secret&code=", handler.Sent);
    }

    [Fact]
    public async Task A_provider_that_cannot_be_reached_is_unreachable()
    {
        using var http = new HttpClient(new Answering(() => throw new HttpRequestException("no route")));

        Assert.Equal(CheckOutcome.Unreachable, await new LoginAppCheck(http).CheckAsync("github", "id", "secret", false, default));
    }

    private sealed class Answering(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public Uri? Url { get; private set; }

        public string Sent { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri;
            Sent = await request.Content!.ReadAsStringAsync(cancellationToken);
            return answer();
        }
    }

    internal sealed class FakeLoginApps : ILoginAppCheck
    {
        public CheckOutcome Outcome { get; set; } = CheckOutcome.Valid;

        /// <summary>Providers whose pair is wrong, whatever <see cref="Outcome"/> says.</summary>
        public HashSet<string> WrongProviders { get; } = [];

        public List<(string, string, string)> Asked { get; } = [];

        /// <summary>The value of the accounts setting of each question.</summary>
        public List<bool> PersonalOnly { get; } = [];

        public Task<CheckOutcome> CheckAsync(string provider, string clientId, string clientSecret, bool personalOnly, CancellationToken ct)
        {
            PersonalOnly.Add(personalOnly);
            Asked.Add((provider, clientId, clientSecret));
            return Task.FromResult(WrongProviders.Contains(provider) ? CheckOutcome.Wrong : Outcome);
        }
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();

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
