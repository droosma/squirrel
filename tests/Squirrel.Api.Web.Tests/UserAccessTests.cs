using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>Access from the stored users (D113, D115): the first fill, the reads, a failing store and a block.</summary>
public sealed class UserAccessTests
{
    private readonly FakeTimeProvider time = new();
    private readonly SwitchStore store = new();
    private readonly LogList log = new();

    private UserAccess NewAccess(string? setting, string? instanceOwner = null) =>
        new(store, store, () => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "github", "aad" }), AllowList.Parse(setting), OwnerPolicy.FromConfiguration(instanceOwner, null), time, log);

    private static CallerIdentity Caller(string id) => new("github", id, null);

    private async Task<IEnumerable<(string, UserRole, UserStatus)>> Stored() =>
        (await store.ListAsync(default)).Select(u => (u.UserId, u.Role, u.Status));

    [Theory]
    [InlineData("github:1,github:2", "github:2", "2")] // the instance owner, when listed
    [InlineData("github:2,github:1", null, "2")] // else the first entry of the setting
    [InlineData("github:2,github:1", "github:9", "2")] // an owner that is not listed does not get in
    public async Task The_first_fill_copies_every_user_and_makes_one_admin(string setting, string? instanceOwner, string admin)
    {
        var access = NewAccess(setting, instanceOwner);

        await access.ReloadAsync(default);

        Assert.Equal(
            [("1", admin == "1" ? UserRole.Admin : UserRole.User, UserStatus.Active), ("2", admin == "2" ? UserRole.Admin : UserRole.User, UserStatus.Active)],
            (await Stored()).OrderBy(u => u.Item1));
        foreach (var id in new[] { "1", "2" })
        {
            Assert.Equal(Access.Allowed, access.Check(Caller(id)));
            Assert.Equal(id == admin, access.IsAdmin(Caller(id)));
        }

        Assert.Equal(Access.Forbidden, access.Check(Caller("9")));
        Assert.Equal(Access.Unauthenticated, access.Check(null));
        Assert.False(access.IsAdmin(null));
    }

    [Fact]
    public async Task A_filled_table_ignores_the_setting_and_says_so_once()
    {
        await store.SeedAsync([new AppUser("github", "7", null, null, UserRole.Admin, UserStatus.Active, time.GetUtcNow())], default);
        var access = NewAccess("github:1");

        await access.ReloadAsync(default);
        await access.ReloadAsync(default);

        Assert.Equal(Access.Forbidden, access.Check(Caller("1")));
        Assert.Equal(Access.Allowed, access.Check(Caller("7")));
        Assert.Equal(["7"], (await Stored()).Select(u => u.Item1));
        Assert.Single(log.Messages, m => m.Contains("Auth:AllowedUsers has no effect"));
    }

    [Fact]
    public async Task An_empty_setting_and_an_empty_table_deny_everyone_with_a_warning()
    {
        var access = NewAccess("");

        await access.ReloadAsync(default);

        Assert.Equal(Access.Forbidden, access.Check(Caller("1")));
        Assert.Contains("Auth:AllowedUsers is empty", Assert.Single(log.Messages));
    }

    [Theory]
    [InlineData(UserStatus.Blocked)]
    [InlineData(UserStatus.Requested)]
    [InlineData(UserStatus.Declined)]
    public async Task Only_an_active_user_has_access(UserStatus status)
    {
        var access = NewAccess("github:1,github:2", "github:1");
        await access.ReloadAsync(default);

        await store.SetStatusAsync("github", "2", status, default);
        await access.ReloadAsync(default);

        Assert.Equal(Access.Forbidden, access.Check(Caller("2")));
    }

    [Fact]
    public async Task A_failing_store_denies_everyone_until_the_next_good_read()
    {
        var access = NewAccess("github:1");
        await access.ReloadAsync(default);

        store.Fail = true;
        await access.ReloadAsync(default);
        await access.ReloadAsync(default);
        Assert.Equal(Access.Forbidden, access.Check(Caller("1")));
        Assert.False(access.IsAdmin(Caller("1")));
        Assert.Single(log.Messages, m => m.Contains("Reading the users failed"));

        store.Fail = false;
        await access.ReloadAsync(default);
        Assert.Equal(Access.Allowed, access.Check(Caller("1")));
    }

    [Fact]
    public async Task A_failing_read_of_the_logins_denies_everyone_until_it_succeeds_and_says_so_once()
    {
        var access = NewAccess("github:1");
        await access.ReloadAsync(default);

        store.FailLogins = true;
        await access.ReloadAsync(default);
        await access.ReloadAsync(default);
        Assert.Equal(Access.Forbidden, access.Check(Caller("1")));
        Assert.Single(log.Messages, m => m.Contains("Reading the users failed"));

        store.FailLogins = false;
        await access.ReloadAsync(default);
        Assert.Equal(Access.Allowed, access.Check(Caller("1")));
    }

    [Fact]
    public async Task A_failing_read_of_the_logins_keeps_the_last_known_instance_owner_and_says_so_once()
    {
        var owners = OwnerPolicy.FromConfiguration("aad:a", null);
        var access = new UserAccess(store, store, () => Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "github", "aad" }),
            AllowList.Parse("github:1"), owners, time, log);
        await access.ReloadAsync(default);
        Assert.Equal(new ItemOwner("aad", "a"), owners.InstanceOwner);
        await store.Inner.AddAsync(new UserLogin("aad", "a", new ItemOwner("github", "1"), null, time.GetUtcNow(), false), default);
        await access.ReloadAsync(default);
        Assert.Equal(new ItemOwner("github", "1"), owners.InstanceOwner);

        store.FailLogins = true;
        await access.ReloadAsync(default);
        await access.ReloadAsync(default);

        Assert.Equal(new ItemOwner("github", "1"), owners.InstanceOwner);
        Assert.Equal(new ItemOwner("aad", "a"), owners.Setting);
        Assert.Single(log.Messages, m => m.Contains("Reading the users failed"));
    }

    [Fact]
    public async Task A_first_read_that_fails_fills_the_table_at_the_next_read()
    {
        var access = NewAccess("github:1");
        store.Fail = true;
        await access.ReloadAsync(default);
        Assert.Equal(Access.Forbidden, access.Check(Caller("1")));

        store.Fail = false;
        await access.ReloadAsync(default);

        Assert.Equal(Access.Allowed, access.Check(Caller("1")));
    }

    [Fact]
    public async Task A_read_that_hangs_counts_as_failed()
    {
        var access = NewAccess("github:1");
        await access.ReloadAsync(default);
        store.Hang = true;

        var reload = access.ReloadAsync(default);
        time.Advance(UserAccess.Interval);
        await reload.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Access.Forbidden, access.Check(Caller("1")));
    }

    [Fact]
    public async Task A_cancelled_reload_keeps_the_last_read()
    {
        var access = NewAccess("github:1");
        await access.ReloadAsync(default);
        store.Hang = true;
        using var cancel = new CancellationTokenSource();

        var reload = access.ReloadAsync(cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reload);
        Assert.Equal(Access.Allowed, access.Check(Caller("1")));
    }

    [Fact]
    public async Task A_blocked_user_loses_the_socket_the_api_and_the_token_without_a_restart()
    {
        using var factory = new WebHostFactory("Development", true, ("Auth:AllowedUsers", "github:42,github:43"), ("Auth:Owner", "github:42"));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(time)));
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var users = host.Services.GetRequiredService<IUserStore>();
        var token = (await host.Services.GetRequiredService<AccessTokenService>().CreateAsync("github", "43", "t", default)).Secret;
        var sockets = host.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request => request.Headers[WebHostFactory.TestUserHeader] = "github:43";
        using var socket = await sockets.ConnectAsync(new Uri("wss://localhost/api/live"), default);

        async Task<string> Get(string path, string user)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path) { Headers = { { WebHostFactory.TestUserHeader, user } } };
            var response = await client.SendAsync(request);
            return path == "/.auth/me" ? await response.Content.ReadAsStringAsync() : response.StatusCode.ToString();
        }

        async Task<HttpStatusCode> Mcp()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"),
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            return (await client.SendAsync(request)).StatusCode;
        }

        Assert.Equal("OK", await Get("/api/captures", "github:43"));
        Assert.Equal(HttpStatusCode.OK, await Mcp());
        Assert.Contains("\"userRoles\":[\"anonymous\",\"authenticated\",\"admin\"]", await Get("/.auth/me", "github:42"));
        Assert.Contains("\"userRoles\":[\"anonymous\",\"authenticated\"]", await Get("/.auth/me", "github:43"));

        await users.SetStatusAsync("github", "43", UserStatus.Blocked, default);

        // The socket closes after the next read of the users: advance the clock until it does.
        var closed = socket.ReceiveAsync(new byte[4096], default);
        using var limit = new CancellationTokenSource(10000);
        while (!closed.IsCompleted)
        {
            time.Advance(LiveProgressHub.Interval);
            await Task.Delay(20, limit.Token);
        }

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, (await closed).CloseStatus);
        Assert.Equal("Forbidden", await Get("/api/captures", "github:43"));
        Assert.Equal(HttpStatusCode.Forbidden, await Mcp());
        Assert.Equal("OK", await Get("/api/captures", "github:42"));
    }

    /// <summary>The in-memory user store, with switches that make the list read throw or hang, or the login write throw.</summary>
    internal sealed class SwitchStore(TimeProvider? time = null) : IUserStore, IUserLogins
    {
        private readonly InMemoryUserStore inner = new(time ?? TimeProvider.System);

        public InMemoryUserStore Inner => inner;

        public bool Fail { get; set; }

        public bool Hang { get; set; }

        public bool FailLogins { get; set; }

        public bool FailLogin { get; set; }

        /// <summary>Answers in place of the store when a login is added.</summary>
        public Func<Task<LoginChange>>? OnAddLogin { get; set; }

        public async Task<IReadOnlyList<AppUser>> ListAsync(CancellationToken ct)
        {
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return Fail ? throw new InvalidOperationException("user store down") : await inner.ListAsync(ct);
        }

        private InMemoryUserStore Logins => FailLogins ? throw new InvalidOperationException("login store down") : inner;

        public Task<UserLogin?> FindAsync(string provider, string loginId, IReadOnlySet<string> on, CancellationToken ct) =>
            Logins.FindAsync(provider, loginId, on, ct);
        public Task<UserLogin?> StoredAsync(string provider, string loginId, CancellationToken ct) => Logins.StoredAsync(provider, loginId, ct);
        public Task<IReadOnlyList<UserLogin>> AllAsync(IReadOnlySet<string> on, CancellationToken ct) => Logins.AllAsync(on, ct);
        public Task SetNameAsync(string provider, string loginId, string name, CancellationToken ct) => Logins.SetNameAsync(provider, loginId, name, ct);
        public Task<IReadOnlyList<UserLogin>> ListAsync(ItemOwner user, IReadOnlySet<string> on, CancellationToken ct) => Logins.ListAsync(user, on, ct);
        public Task<LoginChange> AddAsync(UserLogin login, CancellationToken ct) => OnAddLogin?.Invoke() ?? Logins.AddAsync(login, ct);
        public Task<LoginChange> RemoveAsync(ItemOwner user, string provider, IReadOnlySet<string> on, CancellationToken ct) =>
            Logins.RemoveAsync(user, provider, on, ct);
        public Task<int> SeedAsync(IReadOnlyList<AppUser> users, CancellationToken ct) => inner.SeedAsync(users, ct);
        public Task<bool> AddAsync(AppUser user, CancellationToken ct) => inner.AddAsync(user, ct);
        public Task FillLoginAsync(string provider, string userId, string login, CancellationToken ct) =>
            FailLogin ? throw new InvalidOperationException("user store down") : inner.FillLoginAsync(provider, userId, login, ct);
        public Task<UserChange> SetRoleAsync(string provider, string userId, UserRole role, CancellationToken ct) => inner.SetRoleAsync(provider, userId, role, ct);
        public Task<UserChange> SetStatusAsync(string provider, string userId, UserStatus status, CancellationToken ct) => inner.SetStatusAsync(provider, userId, status, ct);
        public Task<UserChange> DeleteAsync(string provider, string userId, CancellationToken ct) => inner.DeleteAsync(provider, userId, ct);

        /// <summary>Runs before an access request is deleted.</summary>
        public Func<Task>? OnDeleteRequested { get; set; }

        public async Task<bool> DeleteRequestedAsync(string provider, string userId, CancellationToken ct)
        {
            if (OnDeleteRequested is { } before)
            {
                await before();
            }

            return await inner.DeleteRequestedAsync(provider, userId, ct);
        }
    }

    private sealed class LogList : ILogger<UserAccess>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
