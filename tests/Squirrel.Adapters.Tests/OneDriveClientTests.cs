using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters.OneDrive;
using Squirrel.Core;

namespace Squirrel.Adapters.Tests;

public sealed class OneDriveClientTests : IDisposable
{
    private const string Root = FakeMicrosoft.Root;
    private static readonly ItemOwner One = new("github", "1");
    private static readonly ItemOwner Two = new("github", "2");

    private readonly Clock time = new();
    private readonly FakeMicrosoft microsoft;
    private readonly InMemoryVaultStore store = new(_ => Task.FromResult<SettingsCipher?>(new SettingsCipher(new byte[32])));
    private readonly Lines log = new();
    private readonly List<string> thrown = [];
    private readonly ServiceProvider services;
    private readonly IOneDrive drive;

    public OneDriveClientTests()
    {
        microsoft = new FakeMicrosoft(time);
        services = Services(microsoft);
        drive = services.GetRequiredService<IOneDrive>();
    }

    public void Dispose() => services.Dispose();

    private ServiceProvider Services(HttpMessageHandler handler, string? clientId = "client-1")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OneDrive:ClientId"] = clientId }).Build();
        return new ServiceCollection()
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(log))
            .AddSingleton<TimeProvider>(time)
            .AddSingleton<IVaultStore>(store)
            .AddOneDrive(config, () => handler)
            .BuildServiceProvider();
    }

    private async Task<OneDriveConnection> Connect(ItemOwner? owner = null)
    {
        var who = owner ?? One;
        Assert.True(await store.SignInAsync(who, "tenant-1:object-1", "piet", microsoft.NewRefreshToken(), time.GetUtcNow(), default));
        return (await store.GetConnectionAsync(who, default))!;
    }

    private async Task<OneDriveException> Fails(OneDriveFailure failure, Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<OneDriveException>(call);
        thrown.Add(e.ToString());
        Assert.Equal(failure, e.Failure);
        return e;
    }

    private void NoSecretIn(IEnumerable<string> lines)
    {
        var written = lines.ToList();
        Assert.NotEmpty(microsoft.Secrets);
        foreach (var secret in microsoft.Secrets)
        {
            Assert.DoesNotContain(written, line => line.Contains(secret));
        }
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public async Task A_sign_in_asks_for_the_app_folder_only_and_gives_the_account_by_its_immutable_id()
    {
        var code = await drive.StartSignInAsync(One, default);

        Assert.Equal(new Uri("https://www.microsoft.com/link"), code.Address);
        Assert.Equal(TimeSpan.FromSeconds(5), code.Pause);
        Assert.Equal(time.GetUtcNow().AddSeconds(900), code.ExpiresAt);
        var asked = Assert.Single(microsoft.Calls);
        Assert.Equal("https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode", asked.Address.AbsoluteUri);
        Assert.Contains("client_id=client-1", asked.Body);
        Assert.Contains("scope=openid+profile+offline_access+Files.ReadWrite.AppFolder", asked.Body);

        var done = await drive.PollSignInAsync(One, code.Code, default);

        Assert.Equal(SignInState.Done, done.State);
        Assert.Equal("tenant-1:object-1", done.AccountId);
        Assert.Equal("piet@example.com", done.AccountName);
        Assert.True(microsoft.Knows(done.RefreshToken!));
        NoSecretIn([code.ToString(), done.ToString()]);
        NoSecretIn(log.All);
    }

    [Theory]
    [InlineData("authorization_pending", SignInState.Waiting)]
    [InlineData("slow_down", SignInState.SlowDown)]
    [InlineData("authorization_declined", SignInState.Refused)]
    [InlineData("access_denied", SignInState.Refused)]
    [InlineData("expired_token", SignInState.TooLate)]
    [InlineData("bad_verification_code", SignInState.TooLate)]
    public async Task A_sign_in_that_is_not_done_says_why(string error, SignInState state)
    {
        microsoft.SignInError = error;
        var code = await drive.StartSignInAsync(One, default);

        var result = await drive.PollSignInAsync(One, code.Code, default);

        Assert.Equal(new SignInResult(state), result);
        NoSecretIn(log.All);
    }

    [Fact]
    public async Task A_sign_in_without_the_permission_is_refused()
    {
        microsoft.Scope = "openid profile";
        var code = await drive.StartSignInAsync(One, default);

        Assert.Equal(SignInState.Refused, (await drive.PollSignInAsync(One, code.Code, default)).State);
        NoSecretIn(log.All);
    }

    [Theory]
    [InlineData(null, "Piet", "Piet")]
    [InlineData(null, null, "")]
    public async Task The_account_name_is_what_microsoft_gives(string? userName, string? name, string expected)
    {
        microsoft.Claims = new() { ["tid"] = "t", ["oid"] = "o" };
        if (userName is not null) microsoft.Claims["preferred_username"] = userName;
        if (name is not null) microsoft.Claims["name"] = name;
        var code = await drive.StartSignInAsync(One, default);

        Assert.Equal(expected, (await drive.PollSignInAsync(One, code.Code, default)).AccountName);
    }

    [Fact]
    public async Task A_sign_in_without_an_account_id_fails()
    {
        microsoft.Claims = new() { ["tid"] = "t" };
        var code = await drive.StartSignInAsync(One, default);

        await Fails(OneDriveFailure.OutOfReach, () => drive.PollSignInAsync(One, code.Code, default));
        NoSecretIn([.. log.All, .. thrown]);
    }

    [Theory]
    [InlineData("https://onedrive.live.com/x", "https://onedrive.live.com/x")]
    [InlineData("http://onedrive.live.com/x", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData(null, null)]
    public async Task The_folder_of_squirrel_has_the_https_address_that_microsoft_gives(string? given, string? kept)
    {
        var connection = await Connect();
        microsoft.WebUrl = given;

        Assert.Equal(kept, (await drive.GetAppFolderAsync(connection, default)).Url);
    }

    [Fact]
    public async Task A_new_refresh_token_is_stored_and_used_for_the_next_renewal()
    {
        var connection = await Connect();
        await drive.GetAppFolderAsync(connection, default);
        var first = (await store.GetConnectionAsync(One, default))!.Token!;
        Assert.NotEqual(connection.Token, first);
        Assert.True(microsoft.Knows(first));

        await drive.GetAppFolderAsync(connection, default);
        Assert.Single(microsoft.Calls, c => c.Address.Host == "login.microsoftonline.com");

        time.Advance(TimeSpan.FromHours(1));
        await drive.GetAppFolderAsync(connection, default);

        Assert.Contains(Uri.EscapeDataString(first), microsoft.Calls.Last(c => c.Address.Host == "login.microsoftonline.com").Body);
        NoSecretIn(log.All);
    }

    [Fact]
    public async Task An_access_token_that_microsoft_ended_is_renewed_once()
    {
        var connection = await Connect();
        await drive.GetAppFolderAsync(connection, default);
        microsoft.EndAccessTokens();

        await drive.GetAppFolderAsync(connection, default);

        Assert.Equal(2, microsoft.Calls.Count(c => c.Address.Host == "login.microsoftonline.com"));
    }

    [Fact]
    public async Task Calls_at_the_same_time_renew_the_token_once()
    {
        var connection = await Connect();

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => drive.GetAppFolderAsync(connection, default)));

        Assert.Single(microsoft.Calls, c => c.Address.Host == "login.microsoftonline.com");
    }

    [Fact]
    public async Task A_disconnected_user_and_an_older_sign_in_are_signed_out()
    {
        var older = await Connect();
        time.Advance(TimeSpan.FromMinutes(1));
        await Connect();
        await Fails(OneDriveFailure.SignedOut, () => drive.GetAppFolderAsync(older, default));

        await store.DisconnectAsync(One, default);
        await Fails(OneDriveFailure.SignedOut, () => drive.GetAppFolderAsync(older, default));

        Assert.Empty(microsoft.Calls);
    }

    [Fact]
    public async Task Each_user_uses_their_own_token()
    {
        var one = await Connect(One);
        var two = await Connect(Two);

        await drive.GetAppFolderAsync(one, default);
        await drive.GetAppFolderAsync(two, default);

        Assert.Equal(2, microsoft.Calls.Where(c => c.Bearer is not null).Select(c => c.Bearer).Distinct().Count());
    }

    [Fact]
    public async Task The_folder_of_squirrel_has_the_name_that_microsoft_gives()
    {
        var connection = await Connect();

        var folder = await drive.GetAppFolderAsync(connection, default);

        Assert.Equal(new OneDriveAppFolder(Root, "Apps/Squirrel", microsoft.WebUrl), folder);
    }

    [Fact]
    public async Task A_folder_is_made_once_and_a_file_with_its_name_is_refused()
    {
        var connection = await Connect();

        var made = await drive.EnsureFolderAsync(connection, Root, "Links", default);
        var again = await drive.EnsureFolderAsync(connection, Root, "Links", default);

        Assert.True(made.IsFolder);
        Assert.Equal(made, again);
        Assert.Equal(Root, made.ParentId);
        Assert.Single(microsoft.Entries);

        microsoft.Add("Topics", "text");
        await Fails(OneDriveFailure.Refused, () => drive.EnsureFolderAsync(connection, Root, "Topics", default));
    }

    [Fact]
    public async Task A_folder_that_appears_while_it_is_made_is_used()
    {
        var connection = await Connect();
        microsoft.Lost = c => c.Method == HttpMethod.Post && c.Address.Host == "graph.microsoft.com";
        await Fails(OneDriveFailure.OutOfReach, () => drive.EnsureFolderAsync(connection, Root, "Links", default));
        microsoft.Lost = null;
        var looked = false;
        microsoft.Instead = c =>
        {
            if (looked || !c.Address.AbsolutePath.EndsWith(":/Links", StringComparison.Ordinal)) return null;
            looked = true;
            return FakeMicrosoft.Error(HttpStatusCode.NotFound, "itemNotFound");
        };

        var folder = await drive.EnsureFolderAsync(connection, Root, "Links", default);

        Assert.Equal(Assert.Single(microsoft.Entries).Id, folder.Id);
    }

    [Fact]
    public async Task A_new_file_is_written_found_read_replaced_and_deleted()
    {
        var connection = await Connect();
        var folder = await drive.EnsureFolderAsync(connection, Root, "Links", default);

        var file = await drive.CreateAsync(connection, folder.Id, "A link & more.md", Bytes("one"), default);

        Assert.Equal(("A link & more.md", folder.Id, false), (file.Name, file.ParentId, file.IsFolder));
        Assert.Equal(file, await drive.GetAsync(connection, file.Id, default));
        Assert.Equal(file, await drive.FindAsync(connection, folder.Id, file.Name, default));
        Assert.Equal("one", Encoding.UTF8.GetString(await drive.ReadAsync(connection, file.Id, default)));

        var replaced = await drive.ReplaceAsync(connection, file.Id, file.ETag, Bytes("two"), default);

        Assert.NotEqual(file.ETag, replaced.ETag);
        Assert.Equal(file.ETag, microsoft.Calls.Last().IfMatch);
        Assert.Equal("two", Encoding.UTF8.GetString(await drive.ReadAsync(connection, file.Id, default)));

        await drive.DeleteAsync(connection, file.Id, replaced.ETag, default);

        Assert.Equal(replaced.ETag, microsoft.Calls.Last().IfMatch);
        Assert.Null(await drive.FindAsync(connection, folder.Id, file.Name, default));
        NoSecretIn(log.All);
    }

    [Fact]
    public async Task An_old_etag_changes_nothing()
    {
        var connection = await Connect();
        var file = microsoft.Add("note.md", "one");
        microsoft.Edit(file.Id, "theirs");

        await Fails(OneDriveFailure.Changed, () => drive.ReplaceAsync(connection, file.Id, file.ETag, Bytes("mine"), default));
        await Fails(OneDriveFailure.Changed, () => drive.DeleteAsync(connection, file.Id, file.ETag, default));
        await Fails(OneDriveFailure.Changed, () => drive.RenameAsync(connection, file.Id, file.ETag, "mine.md", default));

        Assert.Equal("note.md", Assert.Single(microsoft.Entries).Name);
        Assert.Equal("theirs", Encoding.UTF8.GetString(Assert.Single(microsoft.Entries).Content));
    }

    [Fact]
    public async Task A_rename_keeps_the_file_and_takes_no_name_that_is_in_the_folder()
    {
        var connection = await Connect();
        var file = microsoft.Add("note.md", "one");
        microsoft.Add("taken.md", "two");

        await Fails(OneDriveFailure.Changed, () => drive.RenameAsync(connection, file.Id, file.ETag, "taken.md", default));
        var renamed = await drive.RenameAsync(connection, file.Id, file.ETag, "new (2).md", default);

        Assert.Equal((file.Id, "new (2).md"), (renamed.Id, renamed.Name));
        Assert.NotEqual(file.ETag, renamed.ETag);
        Assert.Equal(file.ETag, microsoft.Calls.Last().IfMatch);
        Assert.Equal("one", Encoding.UTF8.GetString(await drive.ReadAsync(connection, file.Id, default)));
        microsoft.Remove(file.Id);
        await Fails(OneDriveFailure.Missing, () => drive.RenameAsync(connection, file.Id, renamed.ETag, "gone.md", default));
        NoSecretIn([.. log.All, .. thrown]);
    }

    [Fact]
    public async Task A_new_file_replaces_nothing()
    {
        var connection = await Connect();
        microsoft.Add("note.md", "theirs");

        await Fails(OneDriveFailure.Changed, () => drive.CreateAsync(connection, Root, "Note.md", Bytes("mine"), default));

        Assert.Equal("theirs", Encoding.UTF8.GetString(Assert.Single(microsoft.Entries).Content));
    }

    [Fact]
    public async Task A_lost_answer_leaves_a_file_that_is_found_by_its_name()
    {
        var connection = await Connect();
        microsoft.Lost = c => c.Method == HttpMethod.Put;

        await Fails(OneDriveFailure.OutOfReach, () => drive.CreateAsync(connection, Root, "note.md", Bytes("mine"), default));

        microsoft.Lost = null;
        var file = await drive.FindAsync(connection, Root, "note.md", default);
        Assert.Equal("mine", Encoding.UTF8.GetString(await drive.ReadAsync(connection, file!.Id, default)));
        NoSecretIn([.. log.All, .. thrown]);
    }

    [Fact]
    public async Task A_list_follows_every_page()
    {
        var connection = await Connect();
        foreach (var name in new[] { "a", "b", "c" }) microsoft.Add(name, name);
        microsoft.PageSize = 2;

        var items = await drive.ListAsync(connection, Root, default);

        Assert.Equal(["a", "b", "c"], items.Select(i => i.Name));
    }

    [Theory]
    [InlineData("https://elsewhere.example.com/next")]
    [InlineData("http://graph.microsoft.com/v1.0/next")]
    public async Task A_next_page_elsewhere_gets_no_token(string next)
    {
        var connection = await Connect();
        microsoft.Instead = c => c.Address.AbsolutePath.EndsWith("/children", StringComparison.Ordinal)
            ? FakeMicrosoft.Json(HttpStatusCode.OK, new Dictionary<string, object> { ["value"] = Array.Empty<object>(), ["@odata.nextLink"] = next })
            : null;

        await Fails(OneDriveFailure.OutOfReach, () => drive.ListAsync(connection, Root, default));

        Assert.DoesNotContain(microsoft.Calls, c => c.Address.AbsoluteUri == next);
    }

    [Fact]
    public async Task A_download_address_over_http_is_not_followed()
    {
        var connection = await Connect();
        var file = microsoft.Add("note.md", "one");
        microsoft.Instead = c =>
        {
            if (!c.Address.AbsolutePath.EndsWith("/content", StringComparison.Ordinal)) return null;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri($"http://{FakeMicrosoft.DownloadHost}/file");
            return redirect;
        };

        await Fails(OneDriveFailure.OutOfReach, () => drive.ReadAsync(connection, file.Id, default));

        Assert.DoesNotContain(microsoft.Calls, c => c.Address.Host == FakeMicrosoft.DownloadHost);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, OneDriveFailure.Missing)]
    [InlineData(HttpStatusCode.Forbidden, OneDriveFailure.OutOfReach)]
    [InlineData(HttpStatusCode.Unauthorized, OneDriveFailure.OutOfReach)]
    [InlineData(HttpStatusCode.TooManyRequests, OneDriveFailure.Busy)]
    public async Task A_download_that_fails_says_nothing_about_the_sign_in(HttpStatusCode status, OneDriveFailure failure)
    {
        var connection = await Connect();
        var file = microsoft.Add("note.md", "one");
        microsoft.Instead = c => c.Address.Host == FakeMicrosoft.DownloadHost ? new HttpResponseMessage(status) : null;

        await Fails(failure, () => drive.ReadAsync(connection, file.Id, default));

        NoSecretIn([.. log.All, .. thrown]);
    }

    public static TheoryData<OneDriveFailure> Failures => [.. Enum.GetValues<OneDriveFailure>()];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Each_failure_of_the_contract_comes_out_of_the_stand_in(OneDriveFailure failure)
    {
        var connection = await Connect();
        var file = microsoft.Add("note.md", "one");
        switch (failure)
        {
            case OneDriveFailure.SignedOut: microsoft.EndSignIns(); break;
            case OneDriveFailure.Refused: microsoft.Refuses = true; break;
            case OneDriveFailure.Full: microsoft.Full = true; break;
            case OneDriveFailure.Busy: microsoft.Instead = c => c.Bearer is null ? null : FakeMicrosoft.Throttle(HttpStatusCode.TooManyRequests, 30); break;
            case OneDriveFailure.OutOfReach: microsoft.Down = true; break;
            case OneDriveFailure.Changed: microsoft.Edit(file.Id, "two"); break;
            case OneDriveFailure.Missing: microsoft.Remove(file.Id); break;
        }

        await Fails(failure, () => failure == OneDriveFailure.Refused
            ? drive.CreateAsync(connection, Root, "new.md", Bytes("x"), default)
            : drive.ReplaceAsync(connection, file.Id, file.ETag, Bytes("x"), default));

        NoSecretIn([.. log.All, .. thrown]);
    }

    [Fact]
    public async Task A_full_drive_takes_no_new_file()
    {
        var connection = await Connect();
        microsoft.Full = true;

        await Fails(OneDriveFailure.Full, () => drive.CreateAsync(connection, Root, "note.md", Bytes("one"), default));
    }

    [Fact]
    public async Task A_refusal_of_the_list_is_refused_but_of_one_file_is_missing()
    {
        var connection = await Connect();
        var file = microsoft.Add("note.md", "one");
        microsoft.MoveOut(file.Id);

        await Fails(OneDriveFailure.Missing, () => drive.GetAsync(connection, file.Id, default));
        await Fails(OneDriveFailure.Missing, () => drive.ReadAsync(connection, file.Id, default));

        microsoft.Refuses = true;
        await Fails(OneDriveFailure.Refused, () => drive.ListAsync(connection, Root, default));
        await Fails(OneDriveFailure.Refused, () => drive.GetAppFolderAsync(connection, default));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    public async Task Another_refusal_of_one_file_does_not_stop_the_user(HttpStatusCode status)
    {
        var connection = await Connect();
        var file = microsoft.Add("note.md", "one");
        microsoft.Instead = c => c.Bearer is null ? null : FakeMicrosoft.Error(status, "invalidRequest");

        await Fails(OneDriveFailure.OutOfReach, () => drive.GetAsync(connection, file.Id, default));
        await Fails(OneDriveFailure.OutOfReach, () => drive.FindAsync(connection, Root, "note.md", default));
        await Fails(OneDriveFailure.OutOfReach, () => drive.ReadAsync(connection, file.Id, default));
        await Fails(OneDriveFailure.OutOfReach, () => drive.ReplaceAsync(connection, file.Id, file.ETag, Bytes("two"), default));
        await Fails(OneDriveFailure.OutOfReach, () => drive.DeleteAsync(connection, file.Id, file.ETag, default));
        await Fails(OneDriveFailure.Refused, () => drive.CreateAsync(connection, Root, "new.md", Bytes("x"), default));
        await Fails(OneDriveFailure.Refused, () => drive.ListAsync(connection, Root, default));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Without_a_client_id_nothing_goes_to_microsoft_and_the_setting_is_named(string? clientId)
    {
        var connection = await Connect();
        using var unset = Services(microsoft, clientId);
        var other = unset.GetRequiredService<IOneDrive>();

        var signIn = await Assert.ThrowsAsync<InvalidOperationException>(() => other.StartSignInAsync(One, default));
        var renewal = await Assert.ThrowsAsync<InvalidOperationException>(() => other.GetAppFolderAsync(connection, default));

        Assert.Contains("OneDrive:ClientId", signIn.Message);
        Assert.Contains("OneDrive:ClientId", renewal.Message);
        Assert.Empty(microsoft.Calls);
    }

    [Theory]
    [InlineData(90, 90)]
    [InlineData(0, 10)]
    [InlineData(-30, 10)]
    public async Task A_date_to_wait_for_counts_only_when_it_is_still_to_come(int fromNow, int waits)
    {
        var connection = await Connect();
        await drive.GetAppFolderAsync(connection, default);
        microsoft.Instead = c =>
        {
            var answer = FakeMicrosoft.Throttle(HttpStatusCode.TooManyRequests, null);
            answer.Headers.RetryAfter = new RetryConditionHeaderValue(c.At.AddSeconds(fromNow));
            return answer;
        };

        var asked = await Fails(OneDriveFailure.Busy, () => drive.GetAppFolderAsync(connection, default));
        var sent = microsoft.Calls.Count;
        var waiting = await Fails(OneDriveFailure.Busy, () => drive.GetAppFolderAsync(connection, default));

        Assert.Equal(TimeSpan.FromSeconds(waits), asked.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(waits), waiting.RetryAfter);
        Assert.Equal(sent, microsoft.Calls.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task After_a_wait_that_microsoft_asks_for_no_request_goes_out_until_then(HttpStatusCode status)
    {
        var connection = await Connect();
        await drive.GetAppFolderAsync(connection, default);
        microsoft.Instead = _ => FakeMicrosoft.Throttle(status, 120);

        var asked = await Fails(OneDriveFailure.Busy, () => drive.GetAppFolderAsync(connection, default));
        microsoft.Instead = null;
        var sent = microsoft.Calls.Count;
        time.Advance(TimeSpan.FromSeconds(119));
        var waiting = await Fails(OneDriveFailure.Busy, () => drive.GetAppFolderAsync(connection, default));

        Assert.Equal(TimeSpan.FromSeconds(120), asked.RetryAfter);
        Assert.Equal(TimeSpan.FromSeconds(1), waiting.RetryAfter);
        Assert.Equal(sent, microsoft.Calls.Count);

        time.Advance(TimeSpan.FromSeconds(1));
        await drive.GetAppFolderAsync(connection, default);
    }

    [Fact]
    public async Task A_wait_of_one_user_does_not_hold_another()
    {
        var one = await Connect(One);
        var two = await Connect(Two);
        microsoft.Instead = _ => FakeMicrosoft.Throttle(HttpStatusCode.TooManyRequests, 120);
        await Fails(OneDriveFailure.Busy, () => drive.GetAppFolderAsync(one, default));
        microsoft.Instead = null;

        await drive.GetAppFolderAsync(two, default);
    }

    [Fact]
    public async Task Without_a_time_the_wait_doubles_to_five_minutes_and_starts_again_after_an_answer()
    {
        var connection = await Connect();
        await drive.GetAppFolderAsync(connection, default);
        microsoft.Instead = _ => FakeMicrosoft.Throttle(HttpStatusCode.TooManyRequests, null);

        async Task<double> Wait()
        {
            var e = await Fails(OneDriveFailure.Busy, () => drive.GetAppFolderAsync(connection, default));
            time.Advance(e.RetryAfter!.Value);
            return e.RetryAfter.Value.TotalSeconds;
        }

        var waits = new List<double>();
        for (var i = 0; i < 7; i++) waits.Add(await Wait());

        Assert.Equal([10, 20, 40, 80, 160, 300, 300], waits);
        microsoft.Instead = null;
        await drive.GetAppFolderAsync(connection, default);
        microsoft.Instead = _ => FakeMicrosoft.Throttle(HttpStatusCode.TooManyRequests, null);
        Assert.Equal(10, await Wait());
    }

    [Fact]
    public async Task The_requests_of_one_user_are_at_least_300_ms_apart()
    {
        var connection = await Connect();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => drive.GetAppFolderAsync(connection, default)));

        var times = microsoft.Calls.Select(c => c.At).ToList();
        Assert.Equal(5, times.Count);
        Assert.All(times.Zip(times.Skip(1)), p => Assert.True(p.Second - p.First >= TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task One_request_at_a_time_goes_out_for_a_user()
    {
        var held = new Held(microsoft);
        using var wired = Services(held);
        var slow = wired.GetRequiredService<IOneDrive>();
        var connection = await Connect();
        await slow.GetAppFolderAsync(connection, default);
        held.Hold();

        var both = new[] { slow.GetAppFolderAsync(connection, default), slow.GetAppFolderAsync(connection, default) };
        await TestWait.UntilAsync(() => held.Waiting > 0);
        await Task.Delay(100);

        Assert.Equal(1, held.Waiting);
        held.Release();
        await Task.WhenAll(both);
    }

    [Fact]
    public async Task No_secret_and_no_name_of_a_note_is_in_a_span()
    {
        var traced = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "System.Net.Http",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => traced.Enqueue(string.Join(' ', a.TagObjects.Select(t => $"{t.Key}={t.Value}")) + a.DisplayName),
        };
        ActivitySource.AddActivityListener(listener);
        using var server = new Loopback(microsoft);
        using var wired = Services(new Loopback.Route(server.Port));
        var real = wired.GetRequiredService<IOneDrive>();

        var code = await real.StartSignInAsync(One, default);
        var signedIn = await real.PollSignInAsync(One, code.Code, default);
        Assert.True(await store.SignInAsync(One, signedIn.AccountId!, "", signedIn.RefreshToken!, time.GetUtcNow(), default));
        var connection = (await store.GetConnectionAsync(One, default))!;
        var file = await real.CreateAsync(connection, Root, "Meeting.md", Bytes("one"), default);
        await real.FindAsync(connection, Root, "Meeting.md", default);
        await real.ReadAsync(connection, file.Id, default);

        Assert.Contains(microsoft.Calls, c => c.Address.Host == FakeMicrosoft.DownloadHost);
        Assert.Contains(traced, t => t.Contains("url.full=") && t.Contains("/oauth2/v2.0/token"));
        Assert.Contains(traced, t => t.Contains("/v1.0/me/drive"));
        Assert.DoesNotContain(traced, t => t.Contains("Meeting"));
        Assert.DoesNotContain(traced, t => t.Contains("/personal/"));
        NoSecretIn([.. log.All, .. traced]);
    }

    /// <summary>A real server on this machine, so that the real handler writes its real telemetry.</summary>
    private sealed class Loopback : IDisposable
    {
        private readonly HttpListener listener = new();

        public Loopback(FakeMicrosoft microsoft)
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            listener.Start();
            _ = Serve(new HttpMessageInvoker(microsoft, disposeHandler: false));
        }

        public int Port { get; }

        private async Task Serve(HttpMessageInvoker microsoft)
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                var original = new Uri(context.Request.Headers["X-Original"]!);
                var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), original)
                {
                    Content = new ByteArrayContent(body.ToArray()),
                };
                if (context.Request.Headers["Authorization"] is { } authorization)
                    request.Headers.TryAddWithoutValidation("Authorization", authorization);
                using var answer = await microsoft.SendAsync(request, default);

                context.Response.StatusCode = (int)answer.StatusCode;
                if (answer.Headers.Location is { } location) context.Response.RedirectLocation = location.AbsoluteUri;
                context.Response.ContentType = answer.Content.Headers.ContentType?.ToString();
                await context.Response.OutputStream.WriteAsync(await answer.Content.ReadAsByteArrayAsync());
                context.Response.Close();
            }
        }

        public void Dispose() => listener.Close();

        public sealed class Route(int port) : DelegatingHandler(OneDriveClientExtensions.Guard(new SocketsHttpHandler()))
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var original = request.RequestUri!;
                request.Headers.Remove("X-Original");
                request.Headers.Add("X-Original", original.AbsoluteUri);
                request.RequestUri = new UriBuilder(original) { Scheme = "http", Host = "127.0.0.1", Port = port }.Uri;
                return base.SendAsync(request, cancellationToken);
            }
        }
    }

    private sealed class Held(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private TaskCompletionSource? gate;
        private int waiting;

        public int Waiting => waiting;

        public void Hold() => gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => gate?.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (gate is { Task.IsCompleted: false } held)
            {
                Interlocked.Increment(ref waiting);
                await held.Task;
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>A clock that moves on by the length of each delay at once.</summary>
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            now += dueTime;
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Done();
        }

        private sealed class Done : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IReadOnlyList<string> All => [.. lines];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
