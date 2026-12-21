using System.Net.WebSockets;
using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>GET /api/live (docs/capture-contract.md, "Live updates"): a WebSocket that pushes the progress of running items and new captures.</summary>
public static class LiveEndpoints
{
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Refuses before the upgrade: 401 or 403 for the caller (same check as /api), 403 for an Origin that is not this site.
    /// A request without Origin is not from a browser, so it passes (same rule as <see cref="RequestGuards.IsAllowedOrigin"/>).
    /// </summary>
    public static IEndpointRouteBuilder MapSquirrelLive(this IEndpointRouteBuilder app)
    {
        app.Map("/api/live", async (HttpContext context, LiveProgressHub hub) =>
        {
            var caller = SquirrelAuth.Caller(context.User);
            switch (context.RequestServices.GetRequiredService<AllowList>().Check(caller))
            {
                case Access.Unauthenticated:
                    return Results.StatusCode(StatusCodes.Status401Unauthorized);
                case Access.Forbidden:
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var origin = context.Request.Headers.Origin;
            if (origin.Count > 1 || origin.Count == 1
                && !string.Equals(origin[0], $"{context.Request.Scheme}://{context.Request.Host.Value}", StringComparison.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!context.WebSockets.IsWebSocketRequest)
            {
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await hub.RunSocketAsync(socket, caller!, context.RequestAborted);
            return Results.Empty;
        });
        return app;
    }
}

/// <summary>
/// One shared loop for all open sockets. It runs only while a socket is open. Once per second it reads, for each open socket, the items in status processing
/// and the newest page of items in the scope of that socket's caller, compares them with the last result of that socket and sends the changes only to that socket
/// (progress, settled, created): a socket never learns of another caller's items (contract v8, D97). A socket whose user left the allow-list closes with 1008.
/// </summary>
public sealed class LiveProgressHub(ICaptureStore captures, TimeProvider time, Func<AllowList> allowList, OwnerPolicy owners, ILogger<LiveProgressHub> logger)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly object gate = new();
    private readonly List<Client> clients = [];
    private CancellationTokenSource? loopStop;

    /// <summary>One socket and what the loop has already reported to it. The state is per socket: a socket that connects later fills its own seen set on its first tick.</summary>
    private sealed class Client(WebSocket socket, CallerIdentity caller, OwnerScope scope, TaskCompletionSource done)
    {
        public WebSocket Socket { get; } = socket;
        public CallerIdentity Caller { get; } = caller;

        /// <summary>The caller's scope (D97): the pages the loop reads for this socket carry only these items.</summary>
        public OwnerScope Scope { get; } = scope;

        public TaskCompletionSource Done { get; } = done;

        /// <summary>The progress of the processing items at the last tick. Empty until the first tick: the first message reports the items that already run.</summary>
        public Dictionary<string, RunProgress?> Last { get; set; } = [];

        /// <summary>Ids of the newest page at the last tick; null until the first tick, which only fills the set.</summary>
        public HashSet<string>? Seen { get; set; }
    }

    /// <summary>Returns when the socket closes or its user leaves the allow-list.</summary>
    public async Task RunSocketAsync(WebSocket socket, CallerIdentity caller, CancellationToken ct)
    {
        var client = new Client(socket, caller, owners.ScopeFor(caller), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (gate)
        {
            clients.Add(client);
            if (loopStop is null)
            {
                loopStop = new CancellationTokenSource();
                _ = Task.Run(() => LoopAsync(loopStop.Token));
            }
        }

        // The server ignores what the client sends. Reading is needed to see a close frame and to answer pings.
        var reader = ReadUntilCloseAsync(client, ct);
        await Task.WhenAny(client.Done.Task, reader);
        lock (gate)
        {
            clients.Remove(client);
            if (clients.Count == 0)
            {
                loopStop?.Cancel();
                loopStop = null;
            }
        }

        if (socket.State == WebSocketState.Open)
        {
            await TryAsync(() => socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None));
        }
    }

    private static async Task ReadUntilCloseAsync(Client client, CancellationToken ct)
    {
        var buffer = new byte[256];
        try
        {
            while (client.Socket.State == WebSocketState.Open
                && (await client.Socket.ReceiveAsync(buffer, ct)).MessageType != WebSocketMessageType.Close)
            {
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                await TickAsync(stop);
            }
            while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task TickAsync(CancellationToken stop)
    {
        Client[] open;
        lock (gate)
        {
            open = [.. clients];
        }

        var list = allowList();
        foreach (var client in open.Where(c => list.Check(c.Caller) != Access.Allowed))
        {
            await TryAsync(() => client.Socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "not allowed", CancellationToken.None));
            client.Done.TrySetResult();
        }

        open = [.. open.Where(c => !c.Done.Task.IsCompleted)];
        if (open.Length == 0)
        {
            return;
        }

        // One read pair per socket, in the scope of its caller: the pages carry only the caller's items, so a socket
        // never learns of another caller's items (contract v8). Each socket keeps its own last result and seen set.
        foreach (var client in open)
        {
            Dictionary<string, RunProgress?> now = [];
            List<string> newest;
            try
            {
                var first = await captures.ListAsync(client.Scope, new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All }, stop);
                newest = [.. first.Items.Select(i => i.Id)];

                var query = new CaptureQuery(["processing"], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
                do
                {
                    var page = await captures.ListAsync(client.Scope, query, stop);
                    foreach (var item in page.Items)
                    {
                        now[item.Id] = item.Progress;
                    }

                    query = query with { ContinuationToken = page.ContinuationToken };
                }
                while (query.ContinuationToken is not null);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Keep the last result: a store error must not report every item as settled.
                logger.LogWarning(e, "Live progress: reading the store failed.");
                continue;
            }

            var messages = new List<string>();
            if (client.Seen is not null)
            {
                // The page is newest first: send the oldest new item first.
                messages.AddRange(newest.Where(id => !client.Seen.Contains(id)).Reverse().Select(id => JsonSerializer.Serialize(new { type = "created", id }, SquirrelJson.Options)));
            }

            client.Seen = [.. newest];
            foreach (var (id, progress) in now)
            {
                if (!client.Last.TryGetValue(id, out var before) || before != progress)
                {
                    messages.Add(JsonSerializer.Serialize(new { type = "progress", id, status = "processing", progress }, SquirrelJson.Options));
                }
            }

            messages.AddRange(client.Last.Keys.Where(id => !now.ContainsKey(id)).Select(id => JsonSerializer.Serialize(new { type = "settled", id }, SquirrelJson.Options)));
            client.Last = now;
            foreach (var message in messages)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(message);
                await TryAsync(() => client.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, stop));
            }
        }
    }

    private static async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
