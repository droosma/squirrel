using System.Net;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// Random orders of the events of formal/Logins.tla on the real web host and its stores. Person p1 holds the accounts a (aad) and b
/// (GitHub), person p2 holds the account c (GitHub). Each event is a whole request of a browser.
/// </summary>
public class LoginOrderTests
{
    private static readonly string[] Persons = ["p1", "p2"];

    private static readonly Dictionary<string, (string Person, ItemOwner Key)> Accounts = new()
    {
        ["a"] = ("p1", new("aad", "tid:a")),
        ["b"] = ("p1", new("github", "77")),
        ["c"] = ("p2", new("github", "88")),
    };

    [Theory]
    [InlineData(OrderStores.InMemory)]
    [InlineData(OrderStores.Postgres)]
    public async Task The_logins_keep_the_rules_of_the_model(string adapter)
    {
        var stores = new OrderStores(adapter);
        List<OrderEvent<World>> events = [];
        foreach (var (name, account) in Accounts)
        {
            events.AddRange(Times(3, $"{account.Person} signs in with account {name}", w => w.SignInAsync(name)));
        }

        foreach (var person in Persons)
        {
            events.Add(new($"{person} saves a link", w => w.SaveAsync(person)));
            events.Add(new($"{person} asks for access", w => w.SendAsync(person, HttpMethod.Post, "/api/access-request", "{}")));
            events.AddRange(Times(3, $"{person} starts to add a GitHub account", w => w.TicketAsync(person)));
            events.AddRange(Times(3, $"{person} comes back from GitHub", w => w.ReturnAsync(person)));
            events.AddRange(Times(3, $"{person} merges the other user", w => w.SendAsync(person, HttpMethod.Post, "/api/logins/merge")));
            foreach (var provider in new[] { "aad", "github" })
            {
                events.AddRange(Times(2, $"{person} removes the {provider} login", w => w.SendAsync(person, HttpMethod.Delete, $"/api/logins/{provider}")));
            }

            foreach (var (name, account) in Accounts)
            {
                var path = $"/api/users/{account.Key.Provider}/{account.Key.UserId}";
                foreach (var (body, words) in new[]
                {
                    ("""{"status":"active"}""", "accepts"), ("""{"status":"blocked"}""", "blocks"), ("""{"status":"declined"}""", "declines"),
                    ("""{"role":"admin"}""", "makes an admin of"), ("""{"role":"user"}""", "takes the admin role from"),
                })
                {
                    events.Add(new($"{person} {words} user {name}", w => w.SendAsync(person, HttpMethod.Patch, path, body)));
                }

                events.Add(new($"{person} deletes user {name}", w => w.SendAsync(person, HttpMethod.Delete, path)));
            }
        }

        await EventOrders.CheckAsync(() => World.CreateAsync(stores), events, 30, w => w.RulesAsync());
    }

    private static IEnumerable<OrderEvent<World>> Times(int weight, string name, Func<World, Task<bool>> run) =>
        Enumerable.Repeat(new OrderEvent<World>(name, run), weight);

    private sealed class Browser
    {
        public HttpClient Client = null!;
        public string Login = "";
        public string? Ticket;

        /// <summary>True when the login of this session was removed after the sign-in.</summary>
        public bool Old;
    }

    private sealed class World : LoginHost, IAsyncDisposable
    {
        private readonly Dictionary<string, Browser> browsers = [];
        private readonly Dictionary<string, string> saved = [];
        private HashSet<(ItemOwner Login, ItemOwner User)> gone = [];
        private WebApplicationFactory<Program> host = null!;

        private IUserStore Users => host.Services.GetRequiredService<IUserStore>();

        private IUserLogins Logins => host.Services.GetRequiredService<IUserLogins>();

        public static async Task<World> CreateAsync(OrderStores stores)
        {
            var world = new World();
            var factory = new WebHostFactory("Development", false,
            [
                .. await stores.EmptySettingsAsync(),
                ("Auth:AllowedUsers", "aad:tid:a,github:88"), ("Auth:Owner", "aad:tid:a"),
                ("Auth:GitHub:ClientId", "id"), ("Auth:GitHub:ClientSecret", "secret"),
                ("Auth:Microsoft:ClientId", "id"), ("Auth:Microsoft:ClientSecret", "secret"),
            ]);
            world.host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(world.time);
                services.PostConfigure<GitHubAuthenticationOptions>("github", options => options.Backchannel = new HttpClient(new FakeGitHub()));
            }));
            world.disposables.Add(factory);
            world.disposables.Add(world.host);
            await Reload(world.host);
            return world;
        }

        public async Task<bool> SignInAsync(string name)
        {
            var (person, key) = Accounts[name];
            Tick();
            var client = key.Provider == "github" ? await SignInAtGitHub(key.UserId) : SignedInNow(host, key, key);
            browsers[person] = new Browser { Client = client, Login = name };
            return true;
        }

        private async Task<HttpClient> SignInAtGitHub(string id) => (await SignInWithCookie(host, id)).Client;

        // Less than the interval of the reads of the users, so only the requests read them again.
        private void Tick() => time.Advance(TimeSpan.FromMilliseconds(1));

        public async Task<bool> SendAsync(string person, HttpMethod method, string path, string? body = null)
        {
            if (!browsers.TryGetValue(person, out var browser))
            {
                return false;
            }

            Tick();
            using var request = new HttpRequestMessage(method, path)
            {
                Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
            };
            using var response = await browser.Client.SendAsync(request);
            NoServerError(response, $"{method} {path}");
            return response.IsSuccessStatusCode;
        }

        private static void NoServerError(HttpResponseMessage response, string request) =>
            RuleBrokenException.Unless((int)response.StatusCode < 500, "NoServerError", $"{request} gives {(int)response.StatusCode}.");

        public async Task<bool> SaveAsync(string person)
        {
            var id = Guid.NewGuid().ToString();
            var added = await SendAsync(person, HttpMethod.Post, "/api/captures",
                $$"""{"schemaVersion":2,"id":"{{id}}","url":"https://example.com/{{person}}/{{id}}","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""");
            if (added)
            {
                saved[id] = person;
            }

            return added;
        }

        public async Task<bool> TicketAsync(string person)
        {
            if (!browsers.TryGetValue(person, out var browser))
            {
                return false;
            }

            Tick();
            using var response = await browser.Client.PostAsync("/api/logins/github", null);
            NoServerError(response, "POST /api/logins/github");
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            browser.Ticket = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("url").GetString();
            return true;
        }

        public async Task<bool> ReturnAsync(string person)
        {
            if (!browsers.TryGetValue(person, out var browser) || browser.Ticket is not { } url)
            {
                return false;
            }

            Tick();
            browser.Ticket = null;
            using var challenge = await browser.Client.GetAsync(url);
            NoServerError(challenge, "The challenge");
            if (challenge.Headers.Location is not { IsAbsoluteUri: true, Host: "github.com" } github)
            {
                return false;
            }

            var id = Accounts.Values.Single(a => a.Person == person && a.Key.Provider == "github").Key.UserId;
            var state = QueryHelpers.ParseQuery(github.Query)["state"].ToString();
            using var response = await browser.Client.GetAsync($"/signin-github?code={id}&state={Uri.EscapeDataString(state)}");
            RuleBrokenException.Unless(response.StatusCode == HttpStatusCode.Redirect, "NoServerError", $"The return gives {(int)response.StatusCode}.");
            return true;
        }

        public async Task RulesAsync()
        {
            var users = await Users.ListAsync(default);
            var keys = users.Select(u => new ItemOwner(u.Provider, u.UserId)).ToHashSet();
            RuleBrokenException.Unless(users.Any(u => u.IsAdmin), "ThereIsAnAdmin");

            var removed = new HashSet<(ItemOwner, ItemOwner)>();
            foreach (var user in users)
            {
                var key = new ItemOwner(user.Provider, user.UserId);
                var logins = await Logins.ListAsync(key, Both, default);
                RuleBrokenException.Unless(user.Status == UserStatus.Requested || logins.Any(l => !l.Removed), "UserKeepsALogin",
                    $"User {key.Provider}:{key.UserId} has no login.");
                removed.UnionWith(logins.Where(l => l.Removed).Select(l => (new ItemOwner(l.Provider, l.LoginId), key)));
            }

            foreach (var browser in browsers.Values)
            {
                browser.Old |= removed.Except(gone).Any(g => g.Item1 == Accounts[browser.Login].Key);
            }

            gone = removed;

            var captures = host.Services.GetRequiredService<ICaptureStore>();
            foreach (var id in saved.Keys)
            {
                if (await captures.GetAsync(id, default) is { Owner: { } owner })
                {
                    RuleBrokenException.Unless(keys.Contains(owner), "NothingWithoutUser", "A link of a user that is gone stays.");
                }
            }

            foreach (var (person, browser) in browsers)
            {
                using var list = await browser.Client.GetAsync("/api/captures");
                NoServerError(list, "GET /api/captures");
                if (!list.IsSuccessStatusCode)
                {
                    continue;
                }

                var urls = JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray()
                    .Select(i => i.GetProperty("url").GetString()!);
                RuleBrokenException.Unless(urls.All(u => u.Contains($"/{person}/", StringComparison.Ordinal)), "OwnDataOnly",
                    $"{person} sees the links of the other person.");

                var me = await Principal(browser.Client);
                var user = new ItemOwner(me.GetProperty("identityProvider").GetString()!, me.GetProperty("userId").GetString()!);
                RuleBrokenException.Unless(!browser.Old && !gone.Contains((Accounts[browser.Login].Key, user)), "RemovedHasNoAccess",
                    $"A removed login of account {browser.Login} still has access.");
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
