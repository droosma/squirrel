using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Adapters.Tests;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public sealed class OneDriveTests : IDisposable
{
    private const string Path = "/api/settings/onedrive";
    private const string Ann = "github:42";
    private const string Bob = "github:43";
    private static readonly ItemOwner AnnOwner = new("github", "42");

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeMicrosoft microsoft;
    private readonly List<IDisposable> disposables = [];
    private readonly DirectoryInfo keys = Directory.CreateTempSubdirectory();
    private readonly List<string> answers = [];
    private WebApplicationFactory<Program> host = null!;
    private HttpClient client = null!;

    public OneDriveTests()
    {
        microsoft = new FakeMicrosoft(time) { SignInError = "authorization_pending" };
        Start();
    }

    private void Start(string clientId = "client", bool settingsKey = true)
    {
        var key = System.IO.Path.Combine(keys.FullName, settingsKey ? "settings.key" : "missing.key");
        if (settingsKey)
        {
            File.WriteAllBytes(key, new byte[32]);
        }

        var factory = new WebHostFactory("Development", true,
            ("Auth:AllowedUsers", $"{Ann},{Bob}"), ("OneDrive:ClientId", clientId), ("Settings:KeyFile", key));
        host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(time);
            services.AddKeyedSingleton<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey, microsoft);
        }));
        client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        disposables.AddRange([client, host, factory]);
    }

    public void Dispose()
    {
        foreach (var disposable in disposables)
        {
            disposable.Dispose();
        }

        keys.Delete(true);
    }

    private IVaultStore Store => host.Services.GetRequiredService<IVaultStore>();

    private IReadOnlyCollection<ProcessingMessage> Queued => [.. host.Services.GetRequiredService<InMemoryProcessingQueue>().Messages];

    private int DeviceCodes => microsoft.Calls.Count(c => c.Address.AbsolutePath.EndsWith("/devicecode", StringComparison.Ordinal));

    private int Polls => microsoft.Calls.Count(c => c.Address.AbsolutePath.EndsWith("/token", StringComparison.Ordinal));

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user, string? origin = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        var response = await client.SendAsync(request);
        answers.Add(await response.Content.ReadAsStringAsync());
        return response;
    }

    private async Task<JsonElement> Json(HttpMethod method, string path, string user = Ann, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await Send(method, path, user);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private Task<JsonElement> Get(string user = Ann) => Json(HttpMethod.Get, Path, user);

    private Task<JsonElement> Connect(string user = Ann)
    {
        if (microsoft.Calls.Count > 0)
        {
            time.Advance(TimeSpan.FromSeconds(1));
        }

        return Json(HttpMethod.Post, Path + "/connect", user);
    }

    private Task<JsonElement> Poll(string user = Ann) => Json(HttpMethod.Get, Path + "/connect", user);

    private async Task<HttpStatusCode> Disconnect(string user = Ann) => (await Send(HttpMethod.Delete, Path, user)).StatusCode;

    private async Task<JsonElement> ConnectNow(string user = Ann)
    {
        await Connect(user);
        microsoft.SignInError = null;
        time.Advance(TimeSpan.FromSeconds(5));
        var connected = await Poll(user);
        microsoft.SignInError = "authorization_pending";
        return connected;
    }

    private static string? State(JsonElement shape) => shape.GetProperty("state").GetString();

    private static string? Trouble(JsonElement shape) =>
        shape.GetProperty("trouble").ValueKind == JsonValueKind.Null ? null : shape.GetProperty("trouble").GetProperty("code").GetString();

    private static string? UserCode(JsonElement shape) => shape.GetProperty("signIn").GetProperty("userCode").GetString();

    private static void AssertEmpty(JsonElement shape, params string[] fields)
    {
        foreach (var field in fields)
        {
            Assert.Equal(JsonValueKind.Null, shape.GetProperty(field).ValueKind);
        }
    }

    [Fact]
    public async Task Without_a_client_id_the_state_is_not_available_and_the_other_routes_are_not_found()
    {
        Start(clientId: "");

        var shape = await Get();

        Assert.Equal("not-available", State(shape));
        AssertEmpty(shape, "account", "folder", "notes", "lastSyncedAt", "trouble", "signIn");
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Post, Path + "/connect"), (HttpMethod.Get, Path + "/connect"), (HttpMethod.Delete, Path),
                     (HttpMethod.Post, Path + "/sync"),
                 })
        {
            Assert.Equal("not-found", (await Json(method, path, Ann, HttpStatusCode.NotFound)).GetProperty("error").GetString());
        }

        Assert.Empty(microsoft.Calls);
    }

    [Fact]
    public async Task A_new_user_is_not_connected_and_the_answer_asks_microsoft_nothing()
    {
        var shape = await Get();

        Assert.Equal("not-connected", State(shape));
        AssertEmpty(shape, "account", "folder", "notes", "lastSyncedAt", "trouble", "signIn");
        Assert.Empty(microsoft.Calls);
    }

    [Fact]
    public async Task A_sign_in_shows_the_code_then_the_connection_and_queues_a_run()
    {
        var signingIn = await Connect();

        Assert.Equal("signing-in", State(signingIn));
        AssertEmpty(signingIn, "account", "notes", "trouble");
        var signIn = signingIn.GetProperty("signIn");
        Assert.Contains("user", signIn.GetProperty("userCode").GetString());
        Assert.Equal("https://www.microsoft.com/link", signIn.GetProperty("address").GetString());
        Assert.Equal("2026-12-28T10:15:00.000Z", signIn.GetProperty("expiresAt").GetString());
        Assert.Equal("signing-in", State(await Get()));
        Assert.Empty(Queued);

        microsoft.SignInError = null;
        time.Advance(TimeSpan.FromSeconds(5));
        var connected = await Poll();

        Assert.Equal("connected", State(connected));
        Assert.Equal("piet@example.com", connected.GetProperty("account").GetString());
        Assert.Equal(0, connected.GetProperty("notes").GetProperty("written").GetInt32());
        Assert.Equal(0, connected.GetProperty("notes").GetProperty("waiting").GetInt32());
        AssertEmpty(connected, "folder", "lastSyncedAt", "trouble", "signIn");
        Assert.Equal(JobKinds.VaultSyncMessage(AnnOwner), Assert.Single(Queued));
        Assert.Equal("connected", State(await Poll()));
    }

    [Fact]
    public async Task The_host_asks_microsoft_at_the_pace_that_it_gave()
    {
        await Connect();

        time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal("signing-in", State(await Poll()));
        Assert.Equal(0, Polls);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("signing-in", State(await Poll()));
        Assert.Equal("signing-in", State(await Poll()));
        Assert.Equal(1, Polls);

        microsoft.SignInError = "slow_down";
        time.Advance(TimeSpan.FromSeconds(5));
        await Poll();
        time.Advance(TimeSpan.FromSeconds(9));
        await Poll();
        Assert.Equal(2, Polls);
        time.Advance(TimeSpan.FromSeconds(1));
        await Poll();
        Assert.Equal(3, Polls);
    }

    [Fact]
    public async Task Two_sign_ins_at_once_are_one()
    {
        var both = await Task.WhenAll(Connect(), Connect());

        Assert.Equal(UserCode(both[0]), UserCode(both[1]));
        Assert.Equal(1, DeviceCodes);

        time.Advance(TimeSpan.FromMinutes(16));
        Assert.NotEqual(UserCode(both[0]), UserCode(await Connect()));
        Assert.Equal(2, DeviceCodes);
    }

    [Theory]
    [InlineData("authorization_declined", "sign-in-refused")]
    [InlineData("expired_token", "sign-in-expired")]
    [InlineData("invalid_client", "sign-in-refused")]
    public async Task A_failed_sign_in_is_shown_until_the_next_one_starts(string error, string code)
    {
        await Connect();
        microsoft.SignInError = error;
        time.Advance(TimeSpan.FromSeconds(5));

        var failed = await Poll();

        Assert.Equal("not-connected", State(failed));
        Assert.Equal(code, Trouble(failed));
        Assert.NotEmpty(failed.GetProperty("trouble").GetProperty("message").GetString()!);
        Assert.Equal(code, Trouble(await Get()));
        Assert.Null(Trouble(await Connect()));
        Assert.Equal(HttpStatusCode.NoContent, await Disconnect());
        Assert.Null(Trouble(await Get()));
    }

    [Fact]
    public async Task A_page_that_is_closed_in_the_middle_goes_on_later_or_finds_the_code_run_out()
    {
        await Connect();
        microsoft.SignInError = null;
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal("signing-in", State(await Get()));
        Assert.Equal("connected", State(await Poll()));

        microsoft.SignInError = "authorization_pending";
        await Connect(Bob);
        time.Advance(TimeSpan.FromMinutes(15));
        var polls = Polls;

        var later = await Get(Bob);

        Assert.Equal("not-connected", State(later));
        Assert.Equal("sign-in-expired", Trouble(later));
        Assert.Equal("sign-in-expired", Trouble(await Poll(Bob)));
        Assert.Equal(polls, Polls);
    }

    [Fact]
    public async Task A_connection_stays_while_a_new_sign_in_runs_or_fails()
    {
        await ConnectNow();
        Assert.Equal("signing-in", State(await Connect()));
        Assert.NotNull(await Store.GetConnectionAsync(AnnOwner, default));

        microsoft.SignInError = "authorization_declined";
        time.Advance(TimeSpan.FromSeconds(5));
        var after = await Poll();

        Assert.Equal("connected", State(after));
        Assert.Equal("sign-in-refused", Trouble(after));
    }

    [Theory]
    [InlineData(VaultTrouble.SignedOut, false)]
    [InlineData(VaultTrouble.Refused, false)]
    [InlineData(VaultTrouble.Full, true)]
    [InlineData(VaultTrouble.Busy, true)]
    [InlineData(VaultTrouble.OutOfReach, true)]
    public async Task A_connection_shows_its_trouble_and_sync_needs_no_new_sign_in_for_it(string code, bool syncs)
    {
        await ConnectNow();
        var at = new DateTimeOffset(2026, 12, 27, 14, 5, 0, TimeSpan.Zero);
        Assert.True(await Store.SaveRunAsync((await Store.GetConnectionAsync(AnnOwner, default))!,
            new VaultRunResult(code, null, "Apps/Squirrel", "root!1", at, 7), default));

        var shape = await Get();

        Assert.Equal("connected", State(shape));
        Assert.Equal(code, Trouble(shape));
        Assert.NotEmpty(shape.GetProperty("trouble").GetProperty("message").GetString()!);
        Assert.Equal("Apps/Squirrel", shape.GetProperty("folder").GetString());
        Assert.Equal("2026-12-27T14:05:00.000Z", shape.GetProperty("lastSyncedAt").GetString());
        Assert.Equal(7, shape.GetProperty("notes").GetProperty("waiting").GetInt32());

        var response = await Send(HttpMethod.Post, Path + "/sync", Ann);
        Assert.Equal(syncs ? HttpStatusCode.Accepted : HttpStatusCode.Conflict, response.StatusCode);

        await Connect();
        microsoft.SignInError = "authorization_declined";
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("sign-in-refused", Trouble(await Poll()));
        var again = await Send(HttpMethod.Post, Path + "/sync", Ann);
        Assert.Equal(response.StatusCode, again.StatusCode);
    }

    [Fact]
    public async Task Sync_queues_one_run_for_the_caller_and_needs_a_connection()
    {
        var none = await Json(HttpMethod.Post, Path + "/sync", Ann, HttpStatusCode.Conflict);
        Assert.Equal("not-connected", none.GetProperty("error").GetString());
        Assert.True(await Store.SignInAsync(AnnOwner, "account", "", "token", time.GetUtcNow(), default));
        Assert.Empty(Queued);

        await Json(HttpMethod.Post, Path + "/sync", Ann, HttpStatusCode.Accepted);
        var shape = await Json(HttpMethod.Post, Path + "/sync", Ann, HttpStatusCode.Accepted);

        Assert.Equal("connected", State(shape));
        Assert.Single(Queued, m => m == JobKinds.VaultSyncMessage(AnnOwner));
        await Json(HttpMethod.Post, Path + "/sync", Bob, HttpStatusCode.Conflict);

        await Store.SaveRunAsync((await Store.GetConnectionAsync(AnnOwner, default))!,
            new VaultRunResult(VaultTrouble.SignedOut, null, null, null, null, 0), default);
        var stopped = await Json(HttpMethod.Post, Path + "/sync", Ann, HttpStatusCode.Conflict);
        Assert.Equal("sign-in-needed", stopped.GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_shape_gives_the_progress_of_a_run_only_while_it_is_young()
    {
        Assert.True(await Store.SignInAsync(AnnOwner, "account", "", "token", time.GetUtcNow(), default));
        var read = (await Store.GetConnectionAsync(AnnOwner, default))!;
        AssertEmpty(await Get(), "progress", "folderUrl");

        Assert.True(await Store.SaveProgressAsync(read, new VaultProgress(120, 318, "Hyperion", time.GetUtcNow()), default));
        time.Advance(TimeSpan.FromMinutes(1));
        var progress = (await Get()).GetProperty("progress");
        Assert.Equal((120, 318, "Hyperion"),
            (progress.GetProperty("done").GetInt32(), progress.GetProperty("total").GetInt32(), progress.GetProperty("current").GetString()));

        time.Advance(TimeSpan.FromSeconds(1));
        AssertEmpty(await Get(), "progress");

        Assert.True(await Store.SaveRunAsync(read, new VaultRunResult(null, null, null, null, null, 0,
            "https://onedrive.live.com/squirrel", new VaultProgress(120, 318, null, null)), default));
        var shape = await Get();
        AssertEmpty(shape, "progress");
        Assert.Equal("https://onedrive.live.com/squirrel", shape.GetProperty("folderUrl").GetString());
    }

    [Fact]
    public async Task A_disconnect_forgets_the_token_and_keeps_the_list_of_the_account()
    {
        Assert.Equal(HttpStatusCode.NoContent, await Disconnect());
        await ConnectNow();
        var connection = (await Store.GetConnectionAsync(AnnOwner, default))!;
        var account = connection.AccountId;
        Assert.True(await Store.ChangeNotesAsync(AnnOwner, account, connection.SavedAt, [],
            [Note("1", "item-1", notThere: false), Note("2", null, notThere: false), Note("3", "item-3", notThere: true)], default));
        Assert.Equal(1, (await Get()).GetProperty("notes").GetProperty("written").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, await Disconnect());

        Assert.Null(await Store.GetConnectionAsync(AnnOwner, default));
        Assert.Equal("not-connected", State(await Get()));
        Assert.Equal(3, (await Store.ListNotesAsync(AnnOwner, account, default)).Count);
        Assert.Equal(1, (await ConnectNow()).GetProperty("notes").GetProperty("written").GetInt32());

        microsoft.Claims["oid"] = "object-2";
        Assert.Equal(0, (await ConnectNow()).GetProperty("notes").GetProperty("written").GetInt32());

        static WrittenVaultNote Note(string id, string? item, bool notThere) =>
            new(new VaultNode(VaultNodes.Link, id), "Links", "Note " + id, item, null, 1, VaultNoteStates.Synced, null, null, null, false, notThere);
    }

    [Fact]
    public async Task A_disconnect_ends_a_sign_in()
    {
        await Connect();

        Assert.Equal(HttpStatusCode.NoContent, await Disconnect());

        microsoft.SignInError = null;
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("not-connected", State(await Poll()));
        Assert.Equal(0, Polls);
    }

    [Fact]
    public async Task A_user_only_sees_and_changes_their_own_connection()
    {
        await ConnectNow(Ann);
        var bobs = await Connect(Bob);
        Assert.Equal("signing-in", State(bobs));
        Assert.Equal("connected", State(await Get(Ann)));

        Assert.Equal(HttpStatusCode.NoContent, await Disconnect(Bob));
        Assert.Equal("connected", State(await Get(Ann)));

        await Connect(Ann);
        Assert.Equal("not-connected", State(await Get(Bob)));
        microsoft.SignInError = null;
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("not-connected", State(await Poll(Bob)));
        Assert.Equal("signing-in", State(await Get(Ann)));
        Assert.Null(await Store.GetConnectionAsync(new ItemOwner("github", "43"), default));
    }

    [Fact]
    public async Task No_answer_holds_a_token_or_a_device_code()
    {
        await ConnectNow();
        await Connect();
        await Get();
        await Poll();
        await Send(HttpMethod.Post, Path + "/sync", Ann);

        Assert.All(answers, answer =>
        {
            Assert.DoesNotContain("M.C5_refresh", answer);
            Assert.DoesNotContain("M.C5_access", answer);
            Assert.DoesNotContain("M.C5_device", answer);
        });
    }

    [Fact]
    public async Task Microsoft_out_of_reach_fails_the_start_and_keeps_a_running_sign_in()
    {
        microsoft.Down = true;
        var failed = await Json(HttpMethod.Post, Path + "/connect", Ann, HttpStatusCode.BadGateway);
        Assert.Equal("onedrive-unreachable", failed.GetProperty("error").GetString());
        Assert.Equal("not-connected", State(await Get()));

        microsoft.Down = false;
        time.Advance(TimeSpan.FromSeconds(1));
        await Connect();
        microsoft.Down = true;
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("signing-in", State(await Poll()));

        microsoft.Down = false;
        microsoft.SignInError = null;
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("connected", State(await Poll()));
    }

    [Fact]
    public async Task A_busy_microsoft_is_asked_again_after_the_time_that_it_gave()
    {
        await Connect();
        microsoft.Instead = call =>
        {
            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
            return busy;
        };
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("signing-in", State(await Poll()));
        var polls = Polls;
        microsoft.Instead = null;

        time.Advance(TimeSpan.FromSeconds(59));
        await Poll();
        Assert.Equal(polls, Polls);
        time.Advance(TimeSpan.FromSeconds(1));
        await Poll();
        Assert.Equal(polls + 1, Polls);
    }

    [Fact]
    public async Task Without_a_settings_key_no_sign_in_starts()
    {
        Start(settingsKey: false);

        var refused = await Json(HttpMethod.Post, Path + "/connect", Ann, HttpStatusCode.ServiceUnavailable);

        Assert.Equal("no-settings-key", refused.GetProperty("error").GetString());
        Assert.Empty(microsoft.Calls);
    }

    [Fact]
    public async Task A_settings_key_that_goes_during_a_sign_in_ends_it()
    {
        await Connect();
        File.Delete(System.IO.Path.Combine(keys.FullName, "settings.key"));
        microsoft.SignInError = null;
        time.Advance(TimeSpan.FromSeconds(5));

        var refused = await Json(HttpMethod.Get, Path + "/connect", Ann, HttpStatusCode.ServiceUnavailable);

        Assert.Equal("no-settings-key", refused.GetProperty("error").GetString());
        Assert.Equal("not-connected", State(await Get()));
        Assert.Empty(Queued);
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("DELETE", "")]
    [InlineData("POST", "/connect")]
    [InlineData("GET", "/connect")]
    [InlineData("POST", "/sync")]
    public async Task Each_route_checks_the_caller_and_the_write_rules(string method, string route)
    {
        var verb = new HttpMethod(method);
        foreach (var (user, status) in new[] { ((string?)null, HttpStatusCode.Unauthorized), ("github:99", HttpStatusCode.Forbidden) })
        {
            var response = await Send(verb, Path + route, user);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        }

        if (method != "GET")
        {
            var foreign = await Send(verb, Path + route, Ann, "https://evil.example");
            Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
            Assert.Contains("forbidden-origin", answers[^1]);
            var form = await Send(verb, Path + route, Ann, content: new StringContent("a=1", Encoding.UTF8, "text/plain"));
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, form.StatusCode);
        }

        Assert.Empty(microsoft.Calls);
    }

    [Fact]
    public void The_host_reaches_microsoft_through_the_egress_rules()
    {
        using var factory = new WebHostFactory();

        var handler = Assert.IsType<SocketsHttpHandler>(
            factory.Services.GetRequiredKeyedService<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey));

        Assert.IsType<SafeConnect>(handler.ConnectCallback!.Target);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
    }

    [Fact]
    public async Task A_queue_that_answers_no_question_about_jobs_gives_no_routes()
    {
        using var factory = new WebHostFactory("Development", true,
            ("Queue:Provider", "StorageQueue"), ("Storage:ConnectionString", "UseDevelopmentStorage=true"));
        using var other = factory.Client();

        var request = new HttpRequestMessage(HttpMethod.Get, Path);
        request.Headers.Add(WebHostFactory.TestUserHeader, Ann);

        Assert.Equal(HttpStatusCode.NotFound, (await other.SendAsync(request)).StatusCode);
    }
}
