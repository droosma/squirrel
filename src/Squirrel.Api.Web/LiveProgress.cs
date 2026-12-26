using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>GET /api/live (docs/capture-contract.md, "Live updates"): a WebSocket that pushes the progress of running items, new captures and ask and research status changes.</summary>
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
            switch (context.RequestServices.GetRequiredService<IAccessPolicy>().Check(caller))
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

/// <summary>The live message for a new or changed ask status (capture contract v11, "Live updates").</summary>
public sealed record AskLiveMessage(string Type, string Id, string Status);

/// <summary>The live message for a new or changed research: its status, suggestions or question states (capture contract v19, "Live message research").</summary>
public sealed record ResearchLiveMessage(string Type, string Id, string Status);

/// <summary>The live message for a new or changed research chat message status (capture contract v18, "Live messages").</summary>
public sealed record ResearchMessageLiveMessage(string Type, string ResearchId, string Id, string Status);

/// <summary>
/// One shared loop for all open sockets. It runs only while a socket is open. Once per second it reads, for each distinct caller scope, the items in status
/// processing and the newest page of items, compares them with the last result of every socket of that scope and sends the changes to those sockets
/// (progress, settled, created): a socket never learns of another caller's items (contract v8, D97), and several sockets of one scope share the read. A socket
/// whose user lost access (<see cref="IAccessPolicy"/>) closes with 1008, and each socket closes with 1001 when the host stops. With an ask store, the loop also reads the newest page of the caller's asks and sends each new or
/// changed status (ask, contract v11). With a research store, it does the same for the caller's research (research, contract v18)
/// and for the newest chat messages of that research (research-message, contract v18).
/// </summary>
/// <param name="asks">Null on a store with no asks (Cosmos, D47): no ask messages.</param>
/// <param name="research">Null on a store with no research: no research messages.</param>
public sealed class LiveProgressHub(ICaptureStore captures, TimeProvider time, Func<IAccessPolicy> policy, OwnerPolicy owners, ILogger<LiveProgressHub> logger,
    IHostApplicationLifetime lifetime, IAskStore? asks = null, IResearchStore? research = null)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>The longest a stopping host waits for one client to answer its close frame.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(1);

    private readonly object gate = new();
    private readonly List<Client> clients = [];
    private CancellationTokenSource? loopStop;

    /// <summary>One socket and what the loop has already reported to it. The state is per socket: a socket that connects later fills its own seen set on its first tick.</summary>
    private sealed class Client(WebSocket socket, CallerIdentity caller, OwnerScope scope, TaskCompletionSource done)
    {
        public WebSocket Socket { get; } = socket;
        public CallerIdentity Caller { get; } = caller;

        /// <summary>The caller's scope (D97): the pages the loop reads for this socket carry only these items. Sockets of one scope share the read.</summary>
        public OwnerScope Scope { get; } = scope;

        public TaskCompletionSource Done { get; } = done;

        /// <summary>The progress of the processing items at the last tick. Empty until the first tick: the first message reports the items that already run.</summary>
        public Dictionary<string, RunProgress?> Last { get; set; } = [];

        /// <summary>Ids of the newest page at the last tick; null until the first tick, which only fills the set.</summary>
        public HashSet<string>? Seen { get; set; }

        /// <summary>The status of each ask of the newest page at the last tick; null until the first tick, which reports only the open asks.</summary>
        public Dictionary<string, string>? Asks { get; set; }

        /// <summary>The status and change count of each research at the last tick; null until the first tick, which reports only the research that is not final.</summary>
        public Dictionary<string, (string Status, int Changes)>? Research { get; set; }

        /// <summary>The status of each chat message of the newest page at the last tick; null until the first tick, which reports only the open messages.</summary>
        public Dictionary<string, string>? Chat { get; set; }
    }

    /// <summary>The pages one tick read for one scope: the ids of the newest page and the progress of the processing items.</summary>
    private sealed record ScopePage(List<string> Newest, Dictionary<string, RunProgress?> Processing);

    /// <summary>Returns when the socket closes, its user loses access or the host stops.</summary>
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
        // An upgraded request is not aborted when the host stops: without this the host waits for its whole shutdown timeout.
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStopping.Register(stopping.SetResult);
        await Task.WhenAny(client.Done.Task, reader, stopping.Task);
        lock (gate)
        {
            clients.Remove(client);
            if (clients.Count == 0)
            {
                loopStop?.Cancel();
                loopStop = null;
            }
        }

        if (stopping.Task.IsCompleted)
        {
            await CloseGoingAwayAsync(socket, reader);
        }
        else if (socket.State == WebSocketState.CloseReceived)
        {
            // Answers the client's close frame: without ours the client sees an abnormal closure.
            await TryAsync(() => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None));
        }
    }

    /// <summary>Sends the close frame and gives the client <see cref="CloseTimeout"/> to answer it. A silent client does not hold the host.</summary>
    private static async Task CloseGoingAwayAsync(WebSocket socket, Task reader)
    {
        using var timeout = new CancellationTokenSource(CloseTimeout);
        try
        {
            await TryAsync(() => socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "server stopping", timeout.Token));
            await reader.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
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

        var access = policy();
        foreach (var client in open.Where(c => access.Check(c.Caller) != Access.Allowed))
        {
            await TryAsync(() => client.Socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "not allowed", CancellationToken.None));
            client.Done.TrySetResult();
        }

        open = [.. open.Where(c => !c.Done.Task.IsCompleted)];
        if (open.Length == 0)
        {
            return;
        }

        // One read pair per distinct scope, not per socket: the pages of one scope carry the same items for every
        // socket of that scope, so several tabs of one user cost one read pair, not one per tab. Each socket still
        // keeps its own last result and seen set, and a socket never learns of another caller's items (contract v8).
        var pages = new Dictionary<OwnerScope, ScopePage>();
        var askPages = new Dictionary<OwnerScope, IReadOnlyList<Ask>>();
        var researchPages = new Dictionary<OwnerScope, IReadOnlyList<Research>>();
        var chatPages = new Dictionary<OwnerScope, IReadOnlyList<ResearchMessage>>();
        foreach (var scope in open.Select(c => c.Scope).Distinct())
        {
            if (research is not null)
            {
                try
                {
                    var owner = new KnowledgeOwner(scope.Owner.Provider, scope.Owner.UserId);
                    researchPages[scope] = await research.ListAsync(owner, stop);
                    chatPages[scope] = await research.ListRecentMessagesAsync(owner, ResearchLimits.MaxListedMessages, stop);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "Live progress: reading the research store failed.");
                }
            }

            // Its own try: a failing ask store must not stop the item messages, and the other way round.
            if (asks is not null)
            {
                try
                {
                    askPages[scope] = (await asks.ListAsync(scope.Owner, null, AskEndpoints.MaxPageSize, stop)).Items;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "Live progress: reading the ask store failed.");
                }
            }

            try
            {
                var first = await captures.ListAsync(scope, new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All }, stop);
                var now = new Dictionary<string, RunProgress?>();
                var query = new CaptureQuery(["processing"], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
                do
                {
                    var page = await captures.ListAsync(scope, query, stop);
                    foreach (var item in page.Items)
                    {
                        now[item.Id] = item.Progress;
                    }

                    query = query with { ContinuationToken = page.ContinuationToken };
                }
                while (query.ContinuationToken is not null);

                pages[scope] = new ScopePage([.. first.Items.Select(i => i.Id)], now);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Keep the last result: a store error must not report every item as settled. The sockets of this
                // scope keep their last result and seen set for this tick.
                logger.LogWarning(e, "Live progress: reading the store failed.");
            }
        }

        foreach (var client in open)
        {
            var messages = new List<string>();
            if (pages.TryGetValue(client.Scope, out var page))
            {
                AddItemMessages(client, page, messages);
            }

            if (askPages.TryGetValue(client.Scope, out var newestAsks))
            {
                AddAskMessages(client, newestAsks, messages);
            }

            if (researchPages.TryGetValue(client.Scope, out var allResearch))
            {
                AddResearchMessages(client, allResearch, messages);
            }

            if (chatPages.TryGetValue(client.Scope, out var newestChat))
            {
                AddChatMessages(client, newestChat, messages);
            }

            foreach (var message in messages)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(message);
                await TryAsync(() => client.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, stop));
            }
        }
    }

    private static void AddItemMessages(Client client, ScopePage page, List<string> messages)
    {
        if (client.Seen is not null)
        {
            // The page is newest first: send the oldest new item first.
            messages.AddRange(page.Newest.Where(id => !client.Seen.Contains(id)).Reverse().Select(id => JsonSerializer.Serialize(new { type = "created", id }, SquirrelJson.Options)));
        }

        client.Seen = [.. page.Newest];
        foreach (var (id, progress) in page.Processing)
        {
            if (!client.Last.TryGetValue(id, out var before) || before != progress)
            {
                messages.Add(JsonSerializer.Serialize(new { type = "progress", id, status = "processing", progress }, SquirrelJson.Options));
            }
        }

        messages.AddRange(client.Last.Keys.Where(id => !page.Processing.ContainsKey(id)).Select(id => JsonSerializer.Serialize(new { type = "settled", id }, SquirrelJson.Options)));
        client.Last = new Dictionary<string, RunProgress?>(page.Processing);
    }

    private static void AddAskMessages(Client client, IReadOnlyList<Ask> newest, List<string> messages)
    {
        // The page is newest first: send the oldest ask first.
        foreach (var ask in newest.Reverse())
        {
            var changed = client.Asks is null
                ? ask.Status is AskStatus.Pending or AskStatus.Answering or AskStatus.WaitingQuota
                : !client.Asks.TryGetValue(ask.Id, out var before) || before != ask.Status;
            if (changed)
            {
                messages.Add(JsonSerializer.Serialize(new AskLiveMessage("ask", ask.Id, ask.Status), SquirrelJson.Options));
            }
        }

        client.Asks = newest.ToDictionary(a => a.Id, a => a.Status);
    }

    private static void AddResearchMessages(Client client, IReadOnlyList<Research> newest, List<string> messages)
    {
        // The list is newest first: send the oldest research first.
        foreach (var research in newest.Reverse())
        {
            var changed = client.Research is null
                ? research.Status is ResearchStatus.Pending or ResearchStatus.Running or ResearchStatus.WaitingQuota
                : !client.Research.TryGetValue(research.Id, out var before) || before != (research.Status, research.Changes);
            if (changed)
            {
                messages.Add(JsonSerializer.Serialize(new ResearchLiveMessage("research", research.Id, research.Status), SquirrelJson.Options));
            }
        }

        client.Research = newest.ToDictionary(r => r.Id, r => (r.Status, r.Changes));
    }

    private static void AddChatMessages(Client client, IReadOnlyList<ResearchMessage> newest, List<string> messages)
    {
        // The page is newest first: send the oldest message first.
        foreach (var turn in newest.Reverse())
        {
            var changed = client.Chat is null
                ? turn.Status is AskStatus.Pending or AskStatus.Answering or AskStatus.WaitingQuota
                : !client.Chat.TryGetValue(turn.Id, out var before) || before != turn.Status;
            if (changed)
            {
                messages.Add(JsonSerializer.Serialize(new ResearchMessageLiveMessage("research-message", turn.ResearchId, turn.Id, turn.Status), SquirrelJson.Options));
            }
        }

        client.Chat = newest.ToDictionary(m => m.Id, m => m.Status);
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
