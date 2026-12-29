using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET, POST and PATCH /api/users (capture contract v14): the guards, the answers and the GitHub lookup.</summary>
public sealed class UsersTests : IDisposable
{
    private const string Admin = "github:42";
    private const string Plain = "github:43";

    private readonly FakeGitHub gitHub = new();
    private readonly WebHostFactory factory = new("Development", true, ("Auth:AllowedUsers", $"{Admin},{Plain}"));
    private readonly WebApplicationFactory<Program> host;
    private readonly HttpClient client;

    public UsersTests()
    {
        host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IGitHubUsers>(gitHub)));
        client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    public void Dispose()
    {
        client.Dispose();
        host.Dispose();
        factory.Dispose();
    }

    [Fact]
    public async Task An_admin_sees_no_item_of_another_user()
    {
        var id = Guid.NewGuid().ToString();
        var capture = $$"""{"id":"{{id}}","schemaVersion":2,"url":"https://example.org/private","capturedAt":"2026-12-23T10:00:00Z","client":"extension/1"}""";
        Assert.Equal(HttpStatusCode.Created, (await Send("POST", "/api/captures", Plain, capture)).Status);

        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/api/captures/" + id, Plain)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send("GET", "/api/captures/" + id, Admin)).Status);
        Assert.DoesNotContain(id, (await Send("GET", "/api/captures", Admin)).Body);
    }

    private async Task<(HttpStatusCode Status, string Body)> Send(string method, string path, string? user, string? body = null, string? origin = null)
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

    private static string Error(string body) => JsonDocument.Parse(body).RootElement.GetProperty("error").GetString()!;

    private Task<IReadOnlyList<AppUser>> Stored() => host.Services.GetRequiredService<IUserStore>().ListAsync(default);

    [Theory]
    [InlineData("GET", "/api/users")]
    [InlineData("POST", "/api/users")]
    [InlineData("PATCH", "/api/users/github/42")]
    [InlineData("DELETE", "/api/users/github/42")]
    public async Task Only_an_admin_reaches_the_users_routes(string method, string path)
    {
        var body = method == "GET" ? null : """{"login":"octocat","role":"user"}""";

        Assert.Equal((HttpStatusCode.Unauthorized, ""), await Send(method, path, null, body));
        Assert.Equal((HttpStatusCode.Forbidden, ""), await Send(method, path, Plain, body));
        Assert.Equal((HttpStatusCode.Forbidden, ""), await Send(method, path, "github:99", body));
        // The admin check comes before the write checks, so a user learns nothing from another site either.
        Assert.Equal((HttpStatusCode.Forbidden, ""), await Send(method, path, Plain, body, "https://evil.example"));
        Assert.Empty(gitHub.Asked);
    }

    [Fact]
    public async Task A_cross_site_write_is_refused()
    {
        foreach (var (method, path) in new[] { ("POST", "/api/users"), ("PATCH", "/api/users/github/43"), ("DELETE", "/api/users/github/43") })
        {
            var (status, body) = await Send(method, path, Admin, """{"login":"octocat","role":"admin"}""", "https://evil.example");

            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Equal("forbidden-origin", Error(body));
        }

        Assert.Equal(2, (await Stored()).Count);
    }

    [Fact]
    public async Task The_list_holds_every_user_and_marks_only_the_caller()
    {
        var (status, body) = await Send("GET", "/api/users", Admin);

        Assert.Equal(HttpStatusCode.OK, status);
        var users = JsonDocument.Parse(body).RootElement.GetProperty("users").EnumerateArray().ToList();
        Assert.Equal(
            [("42", "admin", "active", true), ("43", "user", "active", false)],
            users.Select(u => (u.GetProperty("userId").GetString()!, u.GetProperty("role").GetString()!,
                u.GetProperty("status").GetString()!, u.GetProperty("isMe").GetBoolean())));
        Assert.Equal("github", users[0].GetProperty("provider").GetString());
        Assert.Equal(JsonValueKind.Null, users[0].GetProperty("login").ValueKind);
        Assert.EndsWith("Z", users[0].GetProperty("createdAt").GetString());
    }

    [Fact]
    public async Task An_added_user_has_access_at_once_and_adding_again_changes_nothing()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("GET", "/api/captures", "github:583231")).Status);

        var (status, body) = await Send("POST", "/api/users", Admin, """{"login":"octocat"}""");

        Assert.Equal(HttpStatusCode.Created, status);
        var user = JsonDocument.Parse(body).RootElement;
        Assert.Equal("583231", user.GetProperty("userId").GetString());
        Assert.Equal("octocat", user.GetProperty("login").GetString());
        Assert.Equal("The Octocat", user.GetProperty("name").GetString());
        Assert.Equal("user", user.GetProperty("role").GetString());
        Assert.Equal("active", user.GetProperty("status").GetString());
        Assert.False(user.GetProperty("isMe").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/api/captures", "github:583231")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send("POST", "/api/users", Admin, """{"login":"octocat"}""")).Status);
        Assert.Equal(3, (await Stored()).Count);
    }

    [Fact]
    public async Task A_role_or_status_change_counts_at_once()
    {
        var (status, body) = await Send("PATCH", "/api/users/github/43", Admin, """{"role":"admin"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"role\":\"admin\"", body);
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/api/users", Plain)).Status);

        Assert.Equal(HttpStatusCode.OK, (await Send("PATCH", "/api/users/github/43", Admin, """{"status":"blocked"}""")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("GET", "/api/captures", Plain)).Status);

        Assert.Equal(HttpStatusCode.OK, (await Send("PATCH", "/api/users/github/43", Admin, """{"status":"declined"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send("PATCH", "/api/users/github/43", Admin, """{"status":"active"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/api/captures", Plain)).Status);
    }

    [Fact]
    public async Task A_percent_encoded_id_with_a_colon_is_found()
    {
        await host.Services.GetRequiredService<IUserStore>()
            .AddAsync(new AppUser("aad", "tid:oid", null, null, UserRole.User, UserStatus.Requested, DateTimeOffset.UnixEpoch), default);

        var (status, body) = await Send("PATCH", "/api/users/aad/tid%3Aoid", Admin, """{"status":"active"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"userId\":\"tid:oid\"", body);
    }

    [Theory]
    [InlineData("""{"role":"user"}""")]
    [InlineData("""{"status":"blocked"}""")]
    public async Task The_last_admin_gets_409(string change)
    {
        var (status, body) = await Send("PATCH", "/api/users/github/42", Admin, change);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("last-admin", Error(body));
        Assert.Equal((UserRole.Admin, UserStatus.Active), (await Stored()).Where(u => u.UserId == "42").Select(u => (u.Role, u.Status)).Single());
    }

    [Theory]
    [InlineData("POST", "")]
    [InlineData("POST", "[]")]
    [InlineData("POST", "{}")]
    [InlineData("POST", """{"login":1}""")]
    [InlineData("POST", """{"login":"\ud800"}""")]
    [InlineData("PATCH", "nonsense")]
    [InlineData("PATCH", "{}")]
    [InlineData("PATCH", """{"role":"admin","status":"active"}""")]
    [InlineData("PATCH", """{"role":null,"status":"active"}""")]
    [InlineData("PATCH", """{"role":"owner"}""")]
    [InlineData("PATCH", """{"status":"requested"}""")]
    public async Task A_bad_body_is_400(string method, string sent)
    {
        var (status, body) = await Send(method, method == "POST" ? "/api/users" : "/api/users/github/43", Admin, sent);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid-body", Error(body));
    }

    [Fact]
    public async Task An_unknown_user_or_login_is_404()
    {
        var (status, body) = await Send("PATCH", "/api/users/github/99", Admin, """{"role":"admin"}""");
        Assert.Equal((HttpStatusCode.NotFound, "not-found"), (status, Error(body)));

        (status, body) = await Send("POST", "/api/users", Admin, """{"login":"nobody"}""");
        Assert.Equal((HttpStatusCode.NotFound, "unknown-login"), (status, Error(body)));
    }

    private async Task StoreItemAsync(string id, ItemOwner? owner) =>
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, null, null, null,
            "web", CaptureStatus.Summarised, "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", null, [], [], null,
            "2026-12-01T00:00:00.000Z") { Owner = owner }, default);

    private async Task<bool> HasItemAsync(string id) => await host.Services.GetRequiredService<ICaptureStore>().GetAsync(id, default) is not null;

    [Fact]
    public async Task A_deleted_user_loses_access_and_data_and_a_second_delete_is_404()
    {
        await StoreItemAsync("mine", new ItemOwner("github", "43"));
        await StoreItemAsync("theirs", new ItemOwner("github", "42"));
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/api/captures", Plain)).Status);

        Assert.Equal((HttpStatusCode.NoContent, ""), await Send("DELETE", "/api/users/github/43", Admin));

        Assert.Equal(HttpStatusCode.Forbidden, (await Send("GET", "/api/captures", Plain)).Status);
        Assert.Equal(["42"], (await Stored()).Select(u => u.UserId));
        Assert.False(await HasItemAsync("mine"));
        Assert.True(await HasItemAsync("theirs"));
        var (status, body) = await Send("DELETE", "/api/users/github/43", Admin);
        Assert.Equal((HttpStatusCode.NotFound, "not-found"), (status, Error(body)));
    }

    [Fact]
    public async Task The_last_admin_cannot_be_deleted_and_keeps_the_data()
    {
        await StoreItemAsync("mine", new ItemOwner("github", "42"));

        var (status, body) = await Send("DELETE", "/api/users/github/42", Admin);

        Assert.Equal((HttpStatusCode.Conflict, "last-admin"), (status, Error(body)));
        Assert.True(await HasItemAsync("mine"));
        Assert.Equal(UserStatus.Active, (await Stored()).Single(u => u.UserId == "42").Status);
    }

    [Fact]
    public async Task The_instance_owner_is_deleted_only_without_items_that_have_no_owner()
    {
        using var owned = new WebHostFactory("Development", true, ("Auth:AllowedUsers", $"{Admin},{Plain}"), ("Auth:Owner", Plain));
        using var ownedClient = owned.Client();
        var items = owned.Services.GetRequiredService<ICaptureStore>();
        var users = owned.Services.GetRequiredService<IUserStore>();
        await items.CreateIfAbsentAsync(new CaptureItem("old", 2, "https://example.com/old", null, null, null, "web", CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-12-01T00:00:00.000Z"), default);
        // The instance owner is the admin of the first fill. A second admin, so the last-admin rule does not decide.
        var promote = new HttpRequestMessage(HttpMethod.Patch, "/api/users/github/42")
        {
            Content = new StringContent("""{"role":"admin"}""", Encoding.UTF8, "application/json"),
        };
        promote.Headers.Add(WebHostFactory.TestUserHeader, Plain);
        Assert.Equal(HttpStatusCode.OK, (await ownedClient.SendAsync(promote)).StatusCode);
        async Task<HttpResponseMessage> DeleteOwnerAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, "/api/users/github/43");
            request.Headers.Add(WebHostFactory.TestUserHeader, Admin);
            return await ownedClient.SendAsync(request);
        }

        var response = await DeleteOwnerAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("owns-legacy-items", Error(await response.Content.ReadAsStringAsync()));
        Assert.Equal(UserStatus.Active, (await users.ListAsync(default)).Single(u => u.UserId == "43").Status);

        await items.AssignMissingOwnerAsync(new ItemOwner("github", "43"), 10, default);

        Assert.Equal(HttpStatusCode.NoContent, (await DeleteOwnerAsync()).StatusCode);
    }

    [Fact]
    public async Task A_failed_delete_leaves_the_user_blocked_and_can_be_repeated()
    {
        var data = new FailingUserData();
        using var failing = host.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IUserDataStore>(data)));
        using var failingClient = failing.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var store = failing.Services.GetRequiredService<IUserStore>();
        async Task<HttpStatusCode> DeleteAsync()
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, "/api/users/github/43");
            request.Headers.Add(WebHostFactory.TestUserHeader, Admin);
            return (await failingClient.SendAsync(request)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.InternalServerError, await DeleteAsync());
        Assert.Equal(UserStatus.Blocked, (await store.ListAsync(default)).Single(u => u.UserId == "43").Status);

        data.Fail = false;
        Assert.Equal(HttpStatusCode.NoContent, await DeleteAsync());
        Assert.DoesNotContain(await store.ListAsync(default), u => u.UserId == "43");
    }

    private sealed class FailingUserData : IUserDataStore
    {
        public Task<MergeCounts> CountAsync(ItemOwner from, ItemOwner into, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> MergeAsync(ItemOwner from, ItemOwner into, CancellationToken ct) => throw new NotSupportedException();

        public bool Fail { get; set; } = true;

        public Task DeleteAllAsync(ItemOwner owner, CancellationToken ct) => Fail ? throw new InvalidOperationException("no database") : Task.CompletedTask;
    }

    [Fact]
    public async Task With_GitHub_down_nothing_is_stored()
    {
        gitHub.Down = true;

        var (status, body) = await Send("POST", "/api/users", Admin, """{"login":"octocat"}""");

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "github-unavailable"), (status, Error(body)));
        Assert.Equal(2, (await Stored()).Count);
    }

    private static readonly ItemOwner Account = new("github", "583231");
    private static readonly ItemOwner Person = new("aad", "tid:oid");
    private static readonly IReadOnlySet<string> Providers = new HashSet<string> { "github", "aad" };

    private IUserLogins Logins => host.Services.GetRequiredService<IUserLogins>();

    /// <summary>A Microsoft user who added the GitHub account as a second login.</summary>
    private async Task AddPersonAsync(UserStatus status = UserStatus.Active)
    {
        await host.Services.GetRequiredService<IUserStore>().AddAsync(
            new AppUser(Person.Provider, Person.UserId, "person", null, UserRole.User, status, DateTimeOffset.UtcNow), default);
        Assert.Equal(LoginChange.Done, await Logins.AddAsync(
            new UserLogin(Account.Provider, Account.UserId, Person, "octocat", DateTimeOffset.UtcNow, false), default));
    }

    [Theory]
    [InlineData(UserStatus.Active, "active")]
    [InlineData(UserStatus.Declined, "active")]
    [InlineData(UserStatus.Blocked, "blocked")]
    public async Task An_added_login_of_a_user_is_that_user(UserStatus status, string after)
    {
        await AddPersonAsync(status);

        var (code, body) = await Send("POST", "/api/users", Admin, """{"login":"octocat"}""");

        Assert.Equal(HttpStatusCode.OK, code);
        var user = JsonDocument.Parse(body).RootElement;
        Assert.Equal(("aad", "tid:oid", after), (user.GetProperty("provider").GetString(), user.GetProperty("userId").GetString(),
            user.GetProperty("status").GetString()));
        Assert.Equal(3, (await Stored()).Count);
    }

    [Fact]
    public async Task A_removed_first_login_is_not_added_again()
    {
        await Send("POST", "/api/users", Admin, """{"login":"octocat"}""");
        await Logins.AddAsync(new UserLogin("aad", "tid:oid", Account, null, DateTimeOffset.UtcNow, false), default);
        Assert.Equal(LoginChange.Done, await Logins.RemoveAsync(Account, "github", Providers, default));
        await host.Services.GetRequiredService<IUserStore>().SetStatusAsync("github", "583231", UserStatus.Declined, default);

        var (code, body) = await Send("POST", "/api/users", Admin, """{"login":"octocat"}""");

        Assert.Equal(HttpStatusCode.Conflict, code);
        Assert.Equal("login-removed", Error(body));
        Assert.Equal(UserStatus.Declined, (await Stored()).Single(u => u.UserId == "583231").Status);
        Assert.True((await Logins.StoredAsync("github", "583231", default))!.Removed);
    }

    [Fact]
    public async Task A_removed_second_login_becomes_a_new_user()
    {
        await AddPersonAsync();
        Assert.Equal(LoginChange.Done, await Logins.RemoveAsync(Person, "github", Providers, default));

        var (code, _) = await Send("POST", "/api/users", Admin, """{"login":"octocat"}""");

        Assert.Equal(HttpStatusCode.Created, code);
        var login = (await Logins.StoredAsync("github", "583231", default))!;
        Assert.Equal((Account, false), (login.User, login.Removed));
        Assert.NotNull(login.SessionsEndedAt);
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/api/captures", "github:583231")).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_second_call_completes_a_new_user_whose_removed_login_did_not_move(bool throws)
    {
        var fail = true;
        using var flaky = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IGitHubUsers>(gitHub);
            services.AddSingleton<IUserLogins>(sp => FailingAdd.Wrap((IUserLogins)sp.GetRequiredService<IUserStore>(), () =>
            {
                if (!fail)
                {
                    return null;
                }

                fail = false;
                return throws ? throw new InvalidOperationException("no database") : LoginChange.NotFound;
            }));
        }));
        using var caller = flaky.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var users = flaky.Services.GetRequiredService<IUserStore>();
        var real = (IUserLogins)users;
        await users.AddAsync(new AppUser(Person.Provider, Person.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow), default);
        await real.AddAsync(new UserLogin("github", "583231", Person, null, DateTimeOffset.UtcNow, false), default);
        Assert.Equal(LoginChange.Done, await real.RemoveAsync(Person, "github", Providers, default));

        async Task<HttpStatusCode> Post() => (await caller.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/users")
        {
            Content = new StringContent("""{"login":"octocat"}""", Encoding.UTF8, "application/json"),
            Headers = { { WebHostFactory.TestUserHeader, Admin } },
        })).StatusCode;

        Assert.Equal(HttpStatusCode.InternalServerError, await Post());
        Assert.Equal(Person, (await real.StoredAsync("github", "583231", default))!.User);

        Assert.Equal(HttpStatusCode.OK, await Post());
        var login = (await real.StoredAsync("github", "583231", default))!;
        Assert.Equal((Account, false), (login.User, login.Removed));
    }

    /// <summary>Gives the result of <c>answer</c> for an AddAsync, unless that is null.</summary>
    public class FailingAdd : System.Reflection.DispatchProxy
    {
        private IUserLogins inner = null!;
        private Func<LoginChange?> answer = null!;

        public static IUserLogins Wrap(IUserLogins inner, Func<LoginChange?> answer)
        {
            var proxy = Create<IUserLogins, FailingAdd>();
            var self = (FailingAdd)(object)proxy;
            (self.inner, self.answer) = (inner, answer);
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IUserLogins.AddAsync) && answer() is { } change
                ? Task.FromResult(change)
                : targetMethod.Invoke(inner, args);
    }

    [Fact]
    public async Task A_held_login_stays_with_its_user_when_the_account_also_has_its_own_user()
    {
        using var held = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Auth:Owner", "github:583231");
            builder.ConfigureTestServices(services => services.AddSingleton<IGitHubUsers>(gitHub));
        });
        using var caller = held.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var users = held.Services.GetRequiredService<IUserStore>();
        var logins = held.Services.GetRequiredService<IUserLogins>();
        await users.AddAsync(new AppUser(Person.Provider, Person.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow), default);
        await logins.AddAsync(new UserLogin("github", "583231", Person, null, DateTimeOffset.UtcNow, false), default);
        Assert.Equal(LoginChange.Done, await logins.RemoveAsync(Person, "github", Providers, default));
        // As a release before v29 does.
        await users.AddAsync(new AppUser("github", "583231", null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow), default);

        var response = await caller.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/users")
        {
            Content = new StringContent("""{"login":"octocat"}""", Encoding.UTF8, "application/json"),
            Headers = { { WebHostFactory.TestUserHeader, Admin } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Person, (await logins.StoredAsync("github", "583231", default))!.User);
    }

    [Fact]
    public async Task A_held_login_of_the_instance_owner_is_not_added()
    {
        using var held = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Auth:Owner", "github:583231");
            builder.ConfigureTestServices(services => services.AddSingleton<IGitHubUsers>(gitHub));
        });
        using var caller = held.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var users = held.Services.GetRequiredService<IUserStore>();
        var logins = held.Services.GetRequiredService<IUserLogins>();
        await users.AddAsync(new AppUser(Person.Provider, Person.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow), default);
        await logins.AddAsync(new UserLogin("github", "583231", Person, null, DateTimeOffset.UtcNow, false), default);
        Assert.Equal(LoginChange.Done, await logins.RemoveAsync(Person, "github", Providers, default));
        await held.Services.GetRequiredService<UserAccess>().ReloadAsync(default);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/users")
        {
            Content = new StringContent("""{"login":"octocat"}""", Encoding.UTF8, "application/json"),
            Headers = { { WebHostFactory.TestUserHeader, Admin } },
        };

        var response = await caller.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("login-removed", Error(await response.Content.ReadAsStringAsync()));
        Assert.DoesNotContain(await users.ListAsync(default), u => u.UserId == "583231");
    }

    [Fact]
    public async Task The_items_without_an_owner_follow_the_login_of_the_instance_owner()
    {
        using var owned = new WebHostFactory("Development", true, ("Auth:AllowedUsers", $"{Admin},{Plain}"), ("Auth:Owner", Plain));
        using var caller = owned.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var access = owned.Services.GetRequiredService<UserAccess>();
        var logins = owned.Services.GetRequiredService<IUserLogins>();
        var id = Guid.NewGuid().ToString();
        await owned.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, null, null, null,
            "web", CaptureStatus.Summarised, "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", null, [], [], null,
            "2026-12-01T00:00:00.000Z"), default);

        async Task<bool> Sees(string user) => (await caller.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/captures/" + id)
        {
            Headers = { { WebHostFactory.TestUserHeader, user } },
        })).StatusCode == HttpStatusCode.OK;

        Assert.Equal((false, true), (await Sees(Admin), await Sees(Plain)));

        await owned.Services.GetRequiredService<IUserDataStore>().MergeAsync(new ItemOwner("github", "43"), new ItemOwner("github", "42"), default);
        await access.ReloadAsync(default);

        // The merged account is a second login of the same provider, so it is removed: it gets nothing.
        Assert.Equal((true, false), (await Sees(Admin), await Sees(Plain)));
    }

    [Fact]
    public async Task Removing_the_first_login_of_the_instance_owner_changes_nothing_for_the_owner()
    {
        using var owned = new WebHostFactory("Development", true, ("Auth:AllowedUsers", Admin), ("Auth:Owner", Admin));
        var access = owned.Services.GetRequiredService<UserAccess>();
        var logins = owned.Services.GetRequiredService<IUserLogins>();
        var me = new ItemOwner("github", "42");
        await logins.AddAsync(new UserLogin("aad", "tid:oid", me, null, DateTimeOffset.UtcNow, false), default);
        Assert.Equal(LoginChange.Done, await logins.RemoveAsync(me, "github", Providers, default));

        await access.ReloadAsync(default);

        Assert.Equal(me, owned.Services.GetRequiredService<OwnerPolicy>().InstanceOwner);
        Assert.Equal(Access.Forbidden, access.Check(new SessionCaller("github", "42", null, me, DateTimeOffset.UtcNow)));
        Assert.Equal(Access.Allowed, access.Check(new SessionCaller("github", "42", null, Person, DateTimeOffset.UtcNow)));
    }

    private sealed class FakeGitHub : IGitHubUsers
    {
        public bool Down { get; set; }

        public List<string> Asked { get; } = [];

        public Task<GitHubUser?> FindAsync(string login, CancellationToken ct)
        {
            Asked.Add(login);
            return Down ? throw new GitHubUnavailableException("down")
                : Task.FromResult(login == "octocat" ? new GitHubUser("583231", "octocat", "The Octocat") : null);
        }
    }
}
