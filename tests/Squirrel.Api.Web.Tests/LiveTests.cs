using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET /api/live: handshake checks, the message sequence, the idle loop and allow-list removal.</summary>
public sealed class LiveTests : IDisposable
{
    private readonly FakeTimeProvider time = new();
    private readonly FakeStore store = new();
    private AllowList allowList = AllowList.Parse("github:42");
    private readonly WebHostFactory factory = new("Development", true);
    private readonly WebApplicationFactoryHolder host;

    public LiveTests() => host = new(factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<ICaptureStore>(store);
        services.AddSingleton<Func<AllowList>>(_ => () => allowList);
    })));

    public void Dispose() => factory.Dispose();

    private sealed record WebApplicationFactoryHolder(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory);

    private sealed class FakeStore : ICaptureStore
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public List<CaptureListItem> Items { get; } = [];

        public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => ListPage(query);

        public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken) => ListPage(query);

        private Task<CapturePage> ListPage(CaptureQuery query)
        {
            if (query.Statuses.Count > 0)
            {
                Interlocked.Increment(ref calls); // one tick = one processing read
            }

            lock (Items)
            {
                return Task.FromResult(new CapturePage([.. Items.Where(i => query.Statuses.Count == 0 || query.Statuses.Contains(i.Status))], null));
            }
        }

        public Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<TagSummary>> ListTagsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static CaptureListItem Item(string id, string status, RunProgress? progress) =>
        new(id, 2, "https://example.com/x", null, null, "url", status, "2026-12-03T10:00:00Z", "2026-12-03T10:00:00Z", "test/1", null, [], null,
            "2026-12-03T10:00:00Z", Progress: progress);

    private void SetItems(params CaptureListItem[] items)
    {
        lock (store.Items)
        {
            store.Items.Clear();
            store.Items.AddRange(items);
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

    private static async Task<string?> Receive(WebSocket socket, int milliseconds = 5000)
    {
        using var cts = new CancellationTokenSource(milliseconds);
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

    private async Task WaitForCalls(int calls)
    {
        using var cts = new CancellationTokenSource(5000);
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
        await Task.Delay(300);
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
}
