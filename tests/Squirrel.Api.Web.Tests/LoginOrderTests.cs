using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// Random orders of the events of formal/Logins.tla on the real web host and its stores. Person p1 holds the accounts a (aad) and b
/// (GitHub), person p2 holds the account c (GitHub). An event is a request of a browser: whole, or one that stops before or after a
/// store call, where the model has a step of its own, until a later event lets it go on. One request stops at a time.
/// formal/README.md lists the events of the model that are no event here.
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

    // The steps that TLC prints for a planted fault of formal/Logins.tla, as events of this test.
    private static readonly string[] AddForAGoneUser =
    [
        // Logins.planted-NothingWithoutUser-add-for-a-gone-user. The second admin can delete the user of a.
        "p1 makes an admin of user c",
        "p1 adds a GitHub account, and the request stops before it stores the login",
        "p2 deletes user a",
        "the stopped request goes on",
    ];

    public static TheoryData<string, string[]> FixedOrders => new()
    {
        { OrderStores.InMemory, AddForAGoneUser },
        { OrderStores.Postgres, AddForAGoneUser },
    };

    [Theory]
    [MemberData(nameof(FixedOrders))]
    public async Task The_logins_keep_the_rules_of_the_model_in_a_fixed_order(string adapter, string[] order)
    {
        var free = new ConcurrentBag<OrderStores>();
        await EventOrders.CheckFixedAsync(() => World.CreateAsync(new OrderStores(adapter), free), Events(), order,
            w => w.RulesAsync(), w => w.AtEndAsync());
    }

    [Theory]
    [InlineData(OrderStores.InMemory)]
    [InlineData(OrderStores.Postgres)]
    public async Task The_logins_keep_the_rules_of_the_model(string adapter)
    {
        // Orders run side by side, so CI does not take longer (#1192). Each one takes stores that no other order has now.
        var free = new ConcurrentBag<OrderStores>();
        await EventOrders.CheckAsync(() => World.CreateAsync(free.TryTake(out var stores) ? stores : new OrderStores(adapter), free),
            Events(), 40, w => w.RulesAsync(), w => w.AtEndAsync(), atOnce: 4);
    }

    private static List<OrderEvent<World>> Events()
    {
        List<OrderEvent<World>> events = [];

        // A whole request, and the same request with a stop at each of its steps. The weight is for the whole one.
        void Request(int weight, int stopWeight, string name, Func<World, Task<bool>> run, params (string Words, Point At)[] stops)
        {
            events.AddRange(Times(weight, name, run));
            foreach (var (words, at) in stops)
            {
                events.AddRange(Times(stopWeight, $"{name}, and the request stops {words}", w => w.StopAsync(at, () => run(w))));
            }
        }

        foreach (var (name, account) in Accounts)
        {
            events.AddRange(Times(9, $"{account.Person} signs in with account {name}", w => w.SignInAsync(name)));
        }

        // The way to a second user of p1, which a merge and the end of an access request need.
        events.AddRange(Times(9, "p1 signs in with account b, asks for access and signs in with account a", w => w.SecondUserAsync(false)));
        events.AddRange(Times(18, "p1 signs in with account b, asks for access, signs in with account a and accepts it",
            w => w.SecondUserAsync(true)));
        events.AddRange(Times(18, "p1 gets an offer to merge a second user with account b", async w =>
        {
            await w.SecondUserAsync(true);
            return await w.AddAccountAsync("p1");
        }));

        foreach (var person in Persons)
        {
            Request(3, 3, $"{person} saves a link", w => w.SaveAsync(person), ("before the link is stored", Before<ICaptureStore>("CreateIfAbsentAsync")));
            Request(3, 1, $"{person} asks for access", w => w.SendAsync(person, HttpMethod.Post, "/api/access-request", "{}"),
                ("before the request is stored", Before<IUserStore>("AddAsync")));
            Request(9, 1, $"{person} starts to add a GitHub account", w => w.TicketAsync(person),
                ("before it reads the logins", Before<IUserLogins>("ListAsync")));
            Request(9, 2, $"{person} comes back from GitHub", w => w.ReturnAsync(person),
                ("before it looks up the account", Before<IUserLogins>("FindAsync")),
                ("before it counts what the other user has", Before<IUserDataStore>("CountAsync")),
                ("before it deletes the access request", Before<IUserStore>("DeleteRequestedAsync")),
                ("before it stores the login", Before<IUserLogins>("AddAsync")),
                ("after it stores the login", After<IUserLogins>("AddAsync")));
            Request(18, 2, $"{person} adds a GitHub account", w => w.AddAccountAsync(person),
                ("before it looks up the account", Before<IUserLogins>("FindAsync")),
                ("before it counts what the other user has", Before<IUserDataStore>("CountAsync")),
                ("before it deletes the access request", Before<IUserStore>("DeleteRequestedAsync")),
                ("before it stores the login", Before<IUserLogins>("AddAsync")),
                ("after it stores the login", After<IUserLogins>("AddAsync")));
            Request(9, 3, $"{person} merges the other user", w => w.SendAsync(person, HttpMethod.Post, "/api/logins/merge"),
                ("before it moves everything", Before<IUserDataStore>("MergeAsync")),
                ("after it moves everything", After<IUserDataStore>("MergeAsync")));
            foreach (var provider in new[] { "aad", "github" })
            {
                Request(6, 2, $"{person} removes the {provider} login", w => w.SendAsync(person, HttpMethod.Delete, $"/api/logins/{provider}"),
                    ("before it removes the login", Before<IUserLogins>("RemoveAsync")),
                    ("after it removes the login", After<IUserLogins>("RemoveAsync")));
            }

            foreach (var (name, account) in Accounts)
            {
                var path = $"/api/users/{account.Key.Provider}/{account.Key.UserId}";
                foreach (var (body, words, call) in new[]
                {
                    ("""{"status":"active"}""", "accepts", "SetStatusAsync"), ("""{"status":"blocked"}""", "blocks", "SetStatusAsync"),
                    ("""{"status":"declined"}""", "declines", null), ("""{"role":"admin"}""", "makes an admin of", null),
                    ("""{"role":"user"}""", "takes the admin role from", "SetRoleAsync"),
                })
                {
                    Request(3, 1, $"{person} {words} user {name}", w => w.SendAsync(person, HttpMethod.Patch, path, body),
                        call is null ? [] : [("before it stores the change", Before<IUserStore>(call)), ("after it stores the change", After<IUserStore>(call))]);
                }

                Request(3, 2, $"{person} deletes user {name}", w => w.SendAsync(person, HttpMethod.Delete, path),
                    ("after it blocks the user", After<IUserStore>("SetStatusAsync")),
                    ("before it deletes everything", Before<IUserDataStore>("DeleteAllAsync")),
                    ("before it deletes the user", Before<IUserStore>("DeleteAsync")),
                    ("after it deletes the user", After<IUserStore>("DeleteAsync")));
            }
        }

        events.AddRange(Times(40, "the stopped request goes on", w => w.GoOnAsync()));
        events.AddRange(Times(9, "the web host reads the users and their logins", w => w.ReadUsersAsync()));
        return events;
    }

    private static Point Before<T>(string method) => new(typeof(T), method, false);

    private static Point After<T>(string method) => new(typeof(T), method, true);

    private static IEnumerable<OrderEvent<World>> Times(int weight, string name, Func<World, Task<bool>> run) =>
        Enumerable.Repeat(new OrderEvent<World>(name, run), weight);

    /// <summary>A place where a request can stop: a call of a store.</summary>
    private sealed record Point(Type Store, string Method, bool After);

    /// <summary>One request on its way.</summary>
    private sealed class Flight
    {
        public Task Task = Task.CompletedTask;
        public TaskCompletionSource Go = New();

        public static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// The requests that wait for another one: for the turn of a merge or a delete, for the requests of a user to end, or for another
    /// request for access. The host says nothing about them, so this reads its private fields.
    /// </summary>
    private sealed class Queues(IServiceProvider services)
    {
        private readonly UserRequests requests = services.GetRequiredService<UserRequests>();
        private readonly SemaphoreSlim turn = Field<SemaphoreSlim>(services.GetRequiredService<UserRequests>(), "one")!;
        private readonly SemaphoreSlim merging = Field<SemaphoreSlim>(services.GetRequiredService<LoginEndpoints>(), "merging")!;

        private readonly SemaphoreSlim asking = Field<SemaphoreSlim>(services.GetRequiredService<AccessRequests>(), "gate")!;

        public int Count => Queued(turn) + Queued(merging) + Queued(asking)
            + (Field<TaskCompletionSource>(requests, "drained") is { Task.IsCompleted: false } ? 1 : 0);

        private static int Queued(SemaphoreSlim semaphore)
        {
            var count = 0;
            lock (Field<object>(semaphore, "m_lockObjAndDisposed") ?? semaphore)
            {
                for (var node = Field<object>(semaphore, "m_asyncHead"); node is not null; node = Field<object>(node, "Next"))
                {
                    count++;
                }
            }

            return count;
        }

        private static T? Field<T>(object holder, string name)
            where T : class => (T?)(holder.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingFieldException(holder.GetType().Name, name)).GetValue(holder);
    }

    /// <summary>The store around the real one: it holds a request at the named call until the order lets it go on.</summary>
    public class Stops<T> : DispatchProxy
        where T : class
    {
        private T store = null!;
        private Func<Type, string, bool, Task?> stop = null!;
        private Func<object?[], Task, Task> stored = null!;

        public static T Around(T store, Func<Type, string, bool, Task?> stop, Func<object?[], Task, Task> stored)
        {
            var proxy = Create<T, Stops<T>>();
            var stops = (Stops<T>)(object)proxy;
            (stops.store, stops.stop, stops.stored) = (store, stop, stored);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? Call() => method!.Invoke(store, BindingFlags.DoNotWrapExceptions, null, args, null);
            if (stop(typeof(T), method!.Name, false) is { } before)
            {
                return Held(method.ReturnType, async () =>
                {
                    await before;
                    var held = (Task)Call()!;
                    await held;
                    await stored(args!, held);
                    return held;
                });
            }

            var result = Call();
            // The stop after the call: only when the store has done its work.
            return result is Task done
                ? Held(method.ReturnType, async () =>
                {
                    await done;
                    await stored(args!, done);
                    await (stop(typeof(T), method.Name, true) ?? Task.CompletedTask);
                    return done;
                })
                : result;
        }

        private static object Held(Type type, Func<Task<Task>> call) => type == typeof(Task)
            ? call().Unwrap()
            : typeof(Stops<T>).GetMethod(nameof(Typed), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(type.GetGenericArguments()).Invoke(null, [call])!;

        private static async Task<TResult> Typed<TResult>(Func<Task<Task>> call) => await (Task<TResult>)await call();
    }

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
        private readonly AsyncLocal<Flight?> current = new();
        private readonly List<Flight> flights = [];
        private readonly Lock gate = new();
        private Point? armed;
        private RuleBrokenException? broken;
        private Flight? stopped;
        private Queues queues = null!;
        private OrderStores stores = null!;
        private ConcurrentBag<OrderStores> free = null!;
        private TaskCompletionSource stopSignal = Flight.New();
        private HashSet<(ItemOwner Login, ItemOwner User)> gone = [];
        private WebApplicationFactory<Program> host = null!;

        private IUserStore Users => host.Services.GetRequiredService<IUserStore>();

        private IUserLogins Logins => host.Services.GetRequiredService<IUserLogins>();

        public static async Task<World> CreateAsync(OrderStores stores, ConcurrentBag<OrderStores> free)
        {
            var world = new World { stores = stores, free = free };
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
                world.PutStoresAround(services);
            }));
            world.disposables.Add(factory);
            world.disposables.Add(world.host);
            // So a store call knows the request that it belongs to.
            world.host.Server.PreserveExecutionContext = true;
            world.queues = new Queues(world.host.Services);
            await Reload(world.host);
            // Each order starts with both browsers signed in, so more of its events can happen.
            await world.SignInAsync("a");
            await world.SignInAsync("c");
            return world;
        }

        // Only the classes that handle the requests of the model get the stores around the real ones: the sign-in and the read of the
        // users keep the real ones, so a stopped request holds no lock of them.
        private void PutStoresAround(IServiceCollection services)
        {
            T Around<T>(IServiceProvider provider)
                where T : class => Stops<T>.Around(provider.GetRequiredService<T>(), Stop, StoredAsync);

            services.AddSingleton(p => ActivatorUtilities.CreateInstance<CaptureService>(p, Around<ICaptureStore>(p)));
            services.AddSingleton(p => ActivatorUtilities.CreateInstance<AccessRequests>(p, Around<IUserStore>(p)));
            services.AddSingleton(p => ActivatorUtilities.CreateInstance<LoginEndpoints>(p,
                Around<IUserLogins>(p), Around<IUserStore>(p), Around<IUserDataStore>(p)));
            services.AddTransient(p => ActivatorUtilities.CreateInstance<UserEndpoints>(p,
                Around<IUserStore>(p), Around<IUserDataStore>(p), Around<ICaptureStore>(p), Around<IUserLogins>(p)));
        }

        // Checked at the write: the store deletes a login of a user that is gone at its next read, so no later look finds it.
        private async Task StoredAsync(object?[] args, Task done)
        {
            if (args is [UserLogin login, ..] && done is Task<LoginChange> { Result: LoginChange.Done }
                && !(await Users.ListAsync(default)).Any(u => new ItemOwner(u.Provider, u.UserId) == login.User))
            {
                broken ??= new RuleBrokenException("NothingWithoutUser", "The store takes a login of a user that is gone.");
            }
        }

        private Task? Stop(Type store, string method, bool after)
        {
            lock (gate)
            {
                if (current.Value is not { } flight || stopped is not null || armed != new Point(store, method, after))
                {
                    return null;
                }

                (stopped, armed) = (flight, null);
                stopSignal.TrySetResult();
                return flight.Go.Task;
            }
        }

        /// <summary>Runs the request until it ends, stops at a named call or waits for another one.</summary>
        private async Task<bool> FlyAsync(Func<Task> request)
        {
            async Task RunAsync(Flight flight)
            {
                current.Value = flight;
                await request();
            }

            var flight = new Flight();
            flight.Task = RunAsync(flight);
            flights.Add(flight);
            await SettleAsync();
            return true;
        }

        // Until each request that did not end is the stopped one or waits for another one. A request that ends or stops ends the
        // short wait at once.
        private async Task SettleAsync()
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                foreach (var ended in flights.Where(f => f.Task.IsCompleted).ToList())
                {
                    flights.Remove(ended);
                    await ended.Task;
                }

                if (flights.Count == (stopped is null ? 0 : 1) + queues.Count)
                {
                    return;
                }

                Assert.True(waited.Elapsed < TestWait.Hang, "A request does not end and waits for no other one.");
                // The signal of a stop that is over would end each wait at once.
                var signal = stopped is null ? stopSignal.Task : Task.Delay(1);
                await Task.WhenAny([.. flights.Where(f => f != stopped).Select(f => f.Task), signal, Task.Delay(1)]);
            }
        }

        public async Task<bool> StopAsync(Point at, Func<Task<bool>> request)
        {
            if (stopped is not null)
            {
                return false;
            }

            armed = at;
            var ran = await request();
            armed = null;
            return ran;
        }

        public async Task<bool> GoOnAsync()
        {
            if (stopped is not { } flight)
            {
                return false;
            }

            var go = flight.Go;
            (flight.Go, stopped, stopSignal) = (Flight.New(), null, Flight.New());
            go.SetResult();
            await SettleAsync();
            return true;
        }

        public async Task<bool> ReadUsersAsync()
        {
            await Reload(host);
            return true;
        }

        public async Task AtEndAsync()
        {
            while (await GoOnAsync())
            {
            }

            await RulesAsync();
        }

        public async Task<bool> SecondUserAsync(bool accepted)
        {
            await SignInAsync("b");
            await SendAsync("p1", HttpMethod.Post, "/api/access-request", "{}");
            await SignInAsync("a");
            if (accepted)
            {
                var (_, key) = Accounts["b"];
                await SendAsync("p1", HttpMethod.Patch, $"/api/users/{key.Provider}/{key.UserId}", """{"status":"active"}""");
            }

            return true;
        }

        public async Task<bool> AddAccountAsync(string person)
        {
            await TicketAsync(person);
            // A request that stopped before the ticket left the browser with none.
            return await ReturnAsync(person);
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

            return await FlyAsync(() => CallAsync(browser, method, path, body));
        }

        private async Task CallAsync(Browser browser, HttpMethod method, string path, string? body)
        {
            Tick();
            using var request = new HttpRequestMessage(method, path)
            {
                Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
            };
            using var response = await browser.Client.SendAsync(request);
            NoServerError(response, $"{method} {path}");
        }

        private static void NoServerError(HttpResponseMessage response, string request) =>
            RuleBrokenException.Unless((int)response.StatusCode < 500, "NoServerError", $"{request} gives {(int)response.StatusCode}.");

        public async Task<bool> SaveAsync(string person)
        {
            if (!browsers.ContainsKey(person))
            {
                return false;
            }

            var id = Guid.NewGuid().ToString();
            saved[id] = person;
            return await SendAsync(person, HttpMethod.Post, "/api/captures",
                $$"""{"schemaVersion":2,"id":"{{id}}","url":"https://example.com/{{person}}/{{id}}","capturedAt":"2026-12-28T11:00:00.000Z","client":"pwa/1"}""");
        }

        public async Task<bool> TicketAsync(string person)
        {
            if (!browsers.TryGetValue(person, out var browser))
            {
                return false;
            }

            return await FlyAsync(() => AskForTicketAsync(browser));
        }

        private async Task AskForTicketAsync(Browser browser)
        {
            Tick();
            using var response = await browser.Client.PostAsync("/api/logins/github", null);
            NoServerError(response, "POST /api/logins/github");
            if (response.IsSuccessStatusCode)
            {
                browser.Ticket = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("url").GetString();
            }
        }

        public async Task<bool> ReturnAsync(string person)
        {
            if (!browsers.TryGetValue(person, out var browser) || browser.Ticket is not { } url)
            {
                return false;
            }

            browser.Ticket = null;
            return await FlyAsync(() => ComeBackAsync(person, browser, url));
        }

        private async Task ComeBackAsync(string person, Browser browser, string url)
        {
            Tick();
            using var challenge = await browser.Client.GetAsync(url);
            NoServerError(challenge, "The challenge");
            if (challenge.Headers.Location is not { IsAbsoluteUri: true, Host: "github.com" } github)
            {
                return;
            }

            var id = Accounts.Values.Single(a => a.Person == person && a.Key.Provider == "github").Key.UserId;
            var state = QueryHelpers.ParseQuery(github.Query)["state"].ToString();
            using var response = await browser.Client.GetAsync($"/signin-github?code={id}&state={Uri.EscapeDataString(state)}");
            RuleBrokenException.Unless(response.StatusCode == HttpStatusCode.Redirect, "NoServerError", $"The return gives {(int)response.StatusCode}.");
        }

        public async Task RulesAsync()
        {
            if (broken is not null)
            {
                throw broken;
            }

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

            foreach (var (_, key) in Accounts.Values)
            {
                if (await Logins.StoredAsync(key.Provider, key.UserId, default) is { } login)
                {
                    RuleBrokenException.Unless(keys.Contains(login.User), "NothingWithoutUser", "A login of a user that is gone stays.");
                }
            }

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
                // The model asks this only when the web host has read the latest users: a request on its way can be before that read.
                RuleBrokenException.Unless(flights.Count > 0 || (!browser.Old && !gone.Contains((Accounts[browser.Login].Key, user))), "RemovedHasNoAccess",
                    $"A removed login of account {browser.Login} still has access.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            // An order that failed can leave requests on their way.
            armed = null;
            stopped?.Go.TrySetResult();
            foreach (var flight in flights)
            {
                await flight.Task.WaitAsync(TestWait.Hang).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            Dispose();
            free.Add(stores);
        }
    }
}
