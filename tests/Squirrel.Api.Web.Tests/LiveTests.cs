using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET /api/live: handshake checks, the message sequence (items and asks), the per-caller scoping, the idle loop and allow-list removal.</summary>
public sealed class LiveTests : IDisposable
{
    private readonly FakeTimeProvider time = new();
    private readonly FakeStore store = new();
    private readonly FakeAskStore askStore;
    private AllowList allowList = AllowList.Parse("github:42");

    // github:42 is the instance owner (Auth:Owner), so the items of the tests that carry no owner (stored before
    // ownership, D98) stay visible to the socket of github:42. The allow-list carries both test users for the scoping test.
    private readonly WebHostFactory factory = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43"), ("Auth:Owner", "github:42"));
    private readonly WebApplicationFactoryHolder host;

    public LiveTests()
    {
        askStore = new(new InMemoryAskStore(time));
        host = new(factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<ICaptureStore>(store);
            services.AddSingleton<IAskStore>(askStore);
            services.AddSingleton<Func<IAccessPolicy>>(_ => () => allowList);
        })));
    }

    public void Dispose() => factory.Dispose();

    private sealed record WebApplicationFactoryHolder(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory);

    private sealed class FakeStore : ICaptureStore
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        /// <summary>Makes every scoped read throw.</summary>
        public bool FailReads { get; set; }

        /// <summary>Every item with its owner, as the real store stores it (D97). A null owner: stored before ownership (D98).</summary>
        public List<(ItemOwner? Owner, CaptureListItem Item)> Items { get; } = [];

        private readonly ConcurrentDictionary<OwnerScope, int> reads = new();

        /// <summary>The scoped processing reads the loop made for one scope. One per tick per distinct scope, whatever the number of open sockets.</summary>
        public int ReadsOf(OwnerScope scope) => reads.GetOrAdd(scope, _ => 0);

        public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => ListPage(scope, query);

        /// <summary>The live loop reads with the scope of the caller only (contract v8); an unscoped read here is a bug.</summary>
        public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

        private Task<CapturePage> ListPage(OwnerScope scope, CaptureQuery query)
        {
            if (FailReads)
            {
                throw new InvalidOperationException("capture store down");
            }

            if (query.Statuses.Count > 0)
            {
                Interlocked.Increment(ref calls); // one tick = one processing read
                reads.AddOrUpdate(scope, 1, (_, count) => count + 1);
            }

            lock (Items)
            {
                return Task.FromResult(new CapturePage(
                    [.. Items.Where(e => InScope(e.Owner, scope) && (query.Statuses.Count == 0 || query.Statuses.Contains(e.Item.Status))).Select(e => e.Item)],
                    null));
            }
        }

        private static bool InScope(ItemOwner? owner, OwnerScope scope) =>
            (owner is { } itemOwner && itemOwner == scope.Owner) || (scope.IncludeUnowned && owner is null);

        public Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>The in-memory ask store, with a switch that makes the page read throw.</summary>
    private sealed class FakeAskStore(IAskStore inner) : IAskStore
    {
        public bool FailReads { get; set; }

        public Task<AskPage> ListAsync(ItemOwner owner, string? continuationToken, int pageSize, CancellationToken ct) =>
            FailReads ? throw new InvalidOperationException("ask store down") : inner.ListAsync(owner, continuationToken, pageSize, ct);

        public Task<Ask> CreateAsync(ItemOwner owner, string question, CancellationToken ct) => inner.CreateAsync(owner, question, ct);
        public Task<Ask?> GetAsync(ItemOwner owner, string id, CancellationToken ct) => inner.GetAsync(owner, id, ct);
        public Task<Ask?> GetForWorkerAsync(string id, CancellationToken ct) => inner.GetForWorkerAsync(id, ct);
        public Task<bool> SetStatusAsync(string id, string status, string? error, CancellationToken ct) => inner.SetStatusAsync(id, status, error, ct);
        public Task<bool> CompleteAsync(string id, string answer, IReadOnlyList<string> citations, string evidenceJson, CancellationToken ct) =>
            inner.CompleteAsync(id, answer, citations, evidenceJson, ct);
    }

    private static (ItemOwner? Owner, CaptureListItem Item) Item(string id, string status, RunProgress? progress, ItemOwner? owner = null) =>
        (owner, new CaptureListItem(id, 2, "https://example.com/x", null, null, "url", status, "2026-12-03T10:00:00Z", "2026-12-03T10:00:00Z", "test/1", null, [], null,
            "2026-12-03T10:00:00Z", Progress: progress));

    private void SetItems(params (ItemOwner? Owner, CaptureListItem Item)[] entries)
    {
        lock (store.Items)
        {
            store.Items.Clear();
            store.Items.AddRange(entries);
        }
    }

    private async Task<WebSocket> Connect(string? user = "github:42", string? origin = "https://localhost")
    {
        var client = host.Factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            if (user is not null)
            {
                request.Headers[WebHostFactory.TestUserHeader] = user;
            }

            if (origin is not null)
            {
                request.Headers.Origin = origin;
            }
        };
        return await client.ConnectAsync(new Uri("wss://localhost/api/live"), CancellationToken.None);
    }

    private static async Task<string?> Receive(WebSocket socket, int? milliseconds = null)
    {
        using var cts = new CancellationTokenSource(milliseconds is { } quiet ? TimeSpan.FromMilliseconds(quiet) : TestWait.Hang);
        var buffer = new byte[4096];
        try
        {
            var result = await socket.ReceiveAsync(buffer, cts.Token);
            return result.MessageType == WebSocketMessageType.Close ? $"close:{(int?)result.CloseStatus}" : Encoding.UTF8.GetString(buffer, 0, result.Count);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns when the server has answered the client's close frame. It does so only after the loop has dropped the client, so no
    /// tick starts after this. A fixed delay here was too short on a busy runner.
    /// </summary>
    private static async Task WaitForServerToClose(WebSocket socket) =>
        Assert.Equal($"close:{(int)WebSocketCloseStatus.NormalClosure}", await Receive(socket));

    private async Task WaitForCalls(int calls)
    {
        using var cts = TestWait.Limit();
        while (store.Calls < calls)
        {
            await Task.Delay(10, cts.Token);
        }
    }

    private async Task Tick(int calls)
    {
        time.Advance(LiveProgressHub.Interval);
        await WaitForCalls(calls);
    }

    /// <summary>Advances the clock until the condition holds. A socket joins the loop a moment after its handshake, so the first tick after a connect can miss it.</summary>
    private async Task AdvanceUntil(Func<bool> condition)
    {
        using var cts = TestWait.Limit();
        while (!condition())
        {
            time.Advance(LiveProgressHub.Interval);
            await Task.Delay(10, cts.Token);
        }
    }

    /// <summary>The calls once no tick is still due. <see cref="AdvanceUntil"/> can leave one behind, and only an idle loop gives an exact count.</summary>
    private async Task<int> IdleCalls()
    {
        using var cts = TestWait.Limit();
        int calls;
        do
        {
            calls = store.Calls;
            await Task.Delay(100, cts.Token);
        }
        while (store.Calls != calls);
        return calls;
    }

    [Theory]
    [InlineData(null, "https://localhost", "401")]
    [InlineData("github:7", "https://localhost", "403")]
    [InlineData("github:42", "https://evil.example", "403")]
    public async Task The_handshake_is_refused_before_the_upgrade(string? user, string origin, string status) =>
        Assert.Contains($"status code: {status}", (await Assert.ThrowsAsync<InvalidOperationException>(() => Connect(user, origin))).Message);

    [Fact]
    public async Task Messages_follow_the_progress_of_an_item()
    {
        var log = new List<string>();
        SetItems(Item("a", "processing", new("summarise", 3, 4)));
        using var socket = await Connect();
        log.Add((await Receive(socket))!);

        await Tick(2);
        Assert.Null(await Receive(socket, 200)); // no change, no message

        SetItems(Item("a", "processing", new("summarise", 4, 4)));
        await Tick(3);
        log.Add((await Receive(socket))!);

        SetItems(Item("a", "summarised", null));
        await Tick(4);
        log.Add((await Receive(socket))!);

        Assert.Equal(
        [
            """{"type":"progress","id":"a","status":"processing","progress":{"step":"summarise","index":3,"total":4}}""",
            """{"type":"progress","id":"a","status":"processing","progress":{"step":"summarise","index":4,"total":4}}""",
            """{"type":"settled","id":"a"}""",
        ], log);
        Assert.Null(await Receive(socket, 200));
    }

    [Fact]
    public async Task A_capture_stored_after_the_connect_gets_one_created_message()
    {
        SetItems(Item("old", "captured", null));
        using var socket = await Connect();
        await WaitForCalls(1);
        await Tick(2);
        Assert.Null(await Receive(socket, 200)); // "old" was there before the connect

        SetItems(Item("new", "captured", null), Item("old", "captured", null));
        await Tick(3);
        Assert.Equal("{\"type\":\"created\",\"id\":\"new\"}", await Receive(socket));
        await Tick(4);
        Assert.Null(await Receive(socket, 200)); // once only
    }

    [Fact]
    public async Task The_store_is_read_only_while_a_socket_is_open()
    {
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, store.Calls);

        var socket = await Connect();
        await WaitForCalls(1);
        await Tick(2);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await WaitForServerToClose(socket);
        var calls = store.Calls;
        time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(calls, store.Calls);
    }

    [Fact]
    public async Task A_user_who_leaves_the_allow_list_loses_the_socket()
    {
        using var socket = await Connect();
        await WaitForCalls(1);
        await Tick(2);
        allowList = AllowList.Parse("github:7");
        time.Advance(LiveProgressHub.Interval);
        Assert.Equal($"close:{(int)WebSocketCloseStatus.PolicyViolation}", await Receive(socket));
    }

    [Fact]
    public async Task Stopping_the_host_closes_an_open_socket()
    {
        using var socket = await Connect();
        await WaitForCalls(1);
        host.Factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        Assert.Equal($"close:{(int)WebSocketCloseStatus.EndpointUnavailable}", await Receive(socket));
    }

    [Fact]
    public async Task A_socket_reports_only_the_callers_items()
    {
        var a = new ItemOwner("github", "42");
        var b = new ItemOwner("github", "43");
        var scopeA = new OwnerScope(a, true); // Auth:Owner is github:42, so its scope also carries the unowned items (D98)
        var scopeB = new OwnerScope(b, false);
        allowList = AllowList.Parse("github:42,github:43");
        SetItems(Item("b1", "captured", null, b));

        using var socketA = await Connect("github:42");
        await WaitForCalls(1); // the first tick of A only fills its seen set
        using var socketB = await Connect("github:43");
        await AdvanceUntil(() => store.ReadsOf(scopeB) >= 1); // B is on the loop; its first tick only fills its seen set

        Assert.Null(await Receive(socketA, 200));
        Assert.Null(await Receive(socketB, 200));

        // A stores a capture while both sockets are open: only A's socket hears of it, in every message type.
        // The wait is relative to a baseline: every tick while the test waited for B's first read also read
        // scope A, so an absolute count can already be reached before the items change here.
        SetItems(Item("b1", "captured", null, b), Item("a1", "processing", new("summarise", 1, 2), a));
        var beforeCreate = store.ReadsOf(scopeA);
        await AdvanceUntil(() => store.ReadsOf(scopeA) > beforeCreate);
        Assert.Equal("""{"type":"created","id":"a1"}""", await Receive(socketA));
        Assert.Equal("""{"type":"progress","id":"a1","status":"processing","progress":{"step":"summarise","index":1,"total":2}}""", await Receive(socketA));
        Assert.Null(await Receive(socketB, 200));

        // A's item settles: only A's socket hears of it; B's pages never carried a1.
        SetItems(Item("b1", "captured", null, b), Item("a1", "captured", null, a));
        var beforeSettle = store.ReadsOf(scopeA);
        await AdvanceUntil(() => store.ReadsOf(scopeA) > beforeSettle);
        Assert.Equal("""{"type":"settled","id":"a1"}""", await Receive(socketA));
        Assert.Null(await Receive(socketB, 200));
    }

    [Fact]
    public async Task Two_sockets_of_one_user_share_the_reads_and_both_hear_of_a_capture()
    {
        // An item that already runs gives each socket one progress message on its first tick: it shows that the socket is on the loop.
        var running = Item("p", "processing", new("summarise", 1, 2));
        const string runningMessage = """{"type":"progress","id":"p","status":"processing","progress":{"step":"summarise","index":1,"total":2}}""";
        SetItems(running);
        using var socketA = await Connect("github:42");
        Assert.Equal(runningMessage, await Receive(socketA));
        using var socketB = await Connect("github:42");
        var firstOfB = Receive(socketB);
        await AdvanceUntil(() => firstOfB.IsCompleted);
        Assert.Equal(runningMessage, await firstOfB);

        // The scope is read once per tick, not once per socket: the two sockets of one user share the read pair.
        var calls = await IdleCalls();
        SetItems(Item("a1", "captured", null, new ItemOwner("github", "42")), running);
        await Tick(calls + 1);
        Assert.Equal("""{"type":"created","id":"a1"}""", await Receive(socketA));
        Assert.Equal("""{"type":"created","id":"a1"}""", await Receive(socketB));
        Assert.Equal(calls + 1, store.Calls); // the sends come after all reads of a tick
    }

    private IAskStore Asks => host.Factory.Services.GetRequiredService<IAskStore>();

    private static string AskMessage(string id, string status) => $$"""{"type":"ask","id":"{{id}}","status":"{{status}}"}""";

    [Fact]
    public async Task An_ask_status_change_reaches_only_the_asking_user()
    {
        var scopeA = new OwnerScope(new("github", "42"), true);
        var scopeB = new OwnerScope(new("github", "43"), false);
        allowList = AllowList.Parse("github:42,github:43");
        using var socketA = await Connect("github:42");
        await WaitForCalls(1);
        using var socketB = await Connect("github:43");
        await AdvanceUntil(() => store.ReadsOf(scopeB) >= 1);

        var ask = await Asks.CreateAsync(scopeA.Owner, "What do I know?", default);
        var before = store.ReadsOf(scopeA);
        await AdvanceUntil(() => store.ReadsOf(scopeA) > before);
        Assert.Equal(AskMessage(ask.Id, "pending"), await Receive(socketA));

        await Asks.CompleteAsync(ask.Id, "Nothing.", [], "{}", default);
        before = store.ReadsOf(scopeA);
        await AdvanceUntil(() => store.ReadsOf(scopeA) > before);
        Assert.Equal(AskMessage(ask.Id, "answered"), await Receive(socketA));
        Assert.Null(await Receive(socketB, 200));
    }

    [Fact]
    public async Task The_first_read_reports_only_open_asks_and_an_unchanged_status_sends_nothing()
    {
        var owner = new ItemOwner("github", "42");
        var ids = new Dictionary<string, string>();
        foreach (var status in new[] { "pending", "answering", "waiting-quota", "answered", "failed" })
        {
            var ask = await Asks.CreateAsync(owner, status, default);
            await Asks.SetStatusAsync(ask.Id, status, null, default);
            ids[ask.Id] = status;
            time.Advance(TimeSpan.FromSeconds(1)); // distinct createdAt: the messages come oldest first
        }

        using var socket = await Connect();
        foreach (var (id, status) in ids.Take(3))
        {
            Assert.Equal(AskMessage(id, status), await Receive(socket));
        }

        var calls = store.Calls;
        await Tick(calls + 1);
        await Tick(calls + 2);
        Assert.Null(await Receive(socket, 200));
    }

    private IResearchStore Research => host.Factory.Services.GetRequiredService<IResearchStore>();

    private static string ResearchChange(string id, string status) => $$"""{"type":"research","id":"{{id}}","status":"{{status}}"}""";

    [Fact]
    public async Task A_research_status_change_reaches_only_the_owner()
    {
        var scopeA = new OwnerScope(new("github", "42"), true);
        var scopeB = new OwnerScope(new("github", "43"), false);
        allowList = AllowList.Parse("github:42,github:43");
        using var socketA = await Connect("github:42");
        await WaitForCalls(1);
        using var socketB = await Connect("github:43");
        await AdvanceUntil(() => store.ReadsOf(scopeB) >= 1);

        var research = (await Research.StartAsync(new KnowledgeOwner("github", "42"), "topic", "Why?", false, default))!;
        var before = store.ReadsOf(scopeA);
        await AdvanceUntil(() => store.ReadsOf(scopeA) > before);
        Assert.Equal(ResearchChange(research.Id, "pending"), await Receive(socketA));

        await Research.FailRunAsync(research.Id, "boom", null, default);
        before = store.ReadsOf(scopeA);
        await AdvanceUntil(() => store.ReadsOf(scopeA) > before);
        Assert.Equal(ResearchChange(research.Id, "failed"), await Receive(socketA));
        Assert.Null(await Receive(socketB, 200));
    }

    [Fact]
    public async Task A_new_suggestion_sends_the_research_again()
    {
        var research = (await Research.StartAsync(new KnowledgeOwner("github", "42"), "topic", "Why?", true, default))!;
        using var socket = await Connect();
        Assert.Equal(ResearchChange(research.Id, "pending"), await Receive(socket));

        await Research.AddSuggestionsAsync(research.Id, [new ResearchSuggestion("", "Widget", "https://example.com/w", "github", "r", "", "", null)], 5, default);
        var before = store.Calls;
        await Tick(before + 1);

        Assert.Equal(ResearchChange(research.Id, "pending"), await Receive(socket));
    }

    [Fact]
    public async Task The_first_read_reports_only_research_that_is_not_final()
    {
        var owner = new KnowledgeOwner("github", "42");
        var open = new List<string>();
        foreach (var status in new[] { "pending", "running", "waiting-quota", "ready", "failed" })
        {
            var research = (await Research.StartAsync(owner, status, status, false, default))!;
            if (status != "pending")
            {
                await Research.RequestRunAsync(research.Id, default);
                var run = (await Research.BeginRunAsync(research.Id, default))!.Value;
                _ = status switch
                {
                    "waiting-quota" => await Research.WaitRunAsync(research.Id, run, default),
                    "ready" => await Research.FinishRunAsync(research.Id, run, new ResearchResult(null, [], [], [], []), default),
                    "failed" => await Research.FailRunAsync(research.Id, "boom", run, default),
                    _ => false,
                };
            }

            if (status is not ("ready" or "failed"))
            {
                open.Add(ResearchChange(research.Id, status));
            }

            time.Advance(TimeSpan.FromSeconds(1)); // distinct createdAt: the messages come oldest first
        }

        using var socket = await Connect();
        foreach (var message in open)
        {
            Assert.Equal(message, await Receive(socket));
        }

        var calls = store.Calls;
        await Tick(calls + 1);
        await Tick(calls + 2);
        Assert.Null(await Receive(socket, 200));
    }

    [Fact]
    public async Task A_research_message_change_reaches_only_the_owner()
    {
        var owner = new KnowledgeOwner("github", "42");
        var scopeA = new OwnerScope(new("github", "42"), true);
        var scopeB = new OwnerScope(new("github", "43"), false);
        allowList = AllowList.Parse("github:42,github:43");
        var research = (await Research.StartAsync(owner, "topic", "Why?", false, default))!;
        var done = (await Research.AddMessageAsync(owner, research.Id, "done", default))!;
        await Research.CompleteMessageAsync(done.Id, "Yes.", [], false, FindingKind.OneSource, default);
        time.Advance(TimeSpan.FromSeconds(1));
        var waiting = (await Research.AddMessageAsync(owner, research.Id, "waiting", default))!;
        static string Change(string researchId, string id, string status) =>
            $$"""{"type":"research-message","researchId":"{{researchId}}","id":"{{id}}","status":"{{status}}"}""";

        using var socketA = await Connect("github:42");
        Assert.Equal(ResearchChange(research.Id, "pending"), await Receive(socketA));
        Assert.Equal(Change(research.Id, waiting.Id, "pending"), await Receive(socketA));
        using var socketB = await Connect("github:43");
        await AdvanceUntil(() => store.ReadsOf(scopeB) >= 1);

        await Research.SetMessageStatusAsync(waiting.Id, "answering", null, default);
        var before = store.ReadsOf(scopeA);
        await AdvanceUntil(() => store.ReadsOf(scopeA) > before);
        Assert.Equal(Change(research.Id, waiting.Id, "answering"), await Receive(socketA));
        Assert.Null(await Receive(socketB, 200));
    }

    [Fact]
    public async Task A_failing_ask_store_does_not_stop_the_item_messages()
    {
        askStore.FailReads = true;
        SetItems(Item("a", "processing", new("summarise", 1, 2)));
        using var socket = await Connect();
        Assert.Equal("""{"type":"progress","id":"a","status":"processing","progress":{"step":"summarise","index":1,"total":2}}""", await Receive(socket));

        SetItems(Item("new", "captured", null), Item("a", "processing", new("summarise", 1, 2)));
        await Tick(2);
        Assert.Equal("""{"type":"created","id":"new"}""", await Receive(socket));
    }

    [Fact]
    public async Task A_failing_capture_store_does_not_stop_the_ask_messages()
    {
        store.FailReads = true;
        var ask = await Asks.CreateAsync(new("github", "42"), "What do I know?", default);
        using var socket = await Connect();
        Assert.Equal(AskMessage(ask.Id, "pending"), await Receive(socket));
    }
}
