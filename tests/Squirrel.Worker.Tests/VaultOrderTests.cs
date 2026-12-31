using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Adapters.Tests;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker.Tests;

namespace Squirrel.Tests;

/// <summary>
/// Random orders of the events of formal/VaultSync.tla and formal/VaultWrite.tla on the real <see cref="VaultSyncJob"/>, the vault
/// store and the stand-in of OneDrive: one link, its note, two accounts and two workers. A run stops before it lists the folder,
/// before it downloads a file and before it changes one, so the other events happen while it works.
/// </summary>
public class VaultOrderTests
{
    private static readonly ItemOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Item = "a";
    private const string NoLine = "(the line was here)";

    [Theory]
    [InlineData(OrderStores.InMemory)]
    [InlineData(OrderStores.Postgres)]
    public async Task The_vault_sync_keeps_the_rules_of_the_model(string adapter)
    {
        var stores = new OrderStores(adapter);
        List<OrderEvent<World>> events =
        [
            .. Times(3, "the link is deleted", w => w.DeleteLinkAsync()),
            .. Times(3, "the link comes back", w => w.ReturnLinkAsync()),
            .. Times(5, "the link changes", w => w.ChangeLinkAsync()),
            .. Times(5, "the user writes in the note", w => w.UserWritesAsync()),
            .. Times(2, "the user removes the line", w => w.RemovesLineAsync()),
            .. Times(1, "the user puts the line back", w => w.PutsLineBackAsync()),
            .. Times(2, "the user deletes the note", w => w.UserDeletesAsync()),
            .. Times(2, "the user renames the note", w => w.RenamesAsync()),
            .. Times(1, "the user moves the note out of the folder", w => w.MovesOutAsync()),
            .. Times(1, "the user moves the note back", w => w.MovesBackAsync()),
            .. Times(1, "the user disconnects", w => w.DisconnectAsync()),
            .. Times(1, "the user signs in to the first account", w => w.SignInAsync(0)),
            .. Times(1, "the user signs in to the second account", w => w.SignInAsync(1)),
        ];
        foreach (var run in new[] { 0, 1 })
        {
            var name = run == 0 ? "run 1" : "run 2";
            events.AddRange(Times(run == 0 ? 8 : 2, $"{name} starts", w => w.Runs[run].StartAsync()));
            events.AddRange(Times(run == 0 ? 12 : 4, $"{name} does its next request", w => w.Runs[run].ResumeAsync(Command.Pass)));
            events.AddRange(Times(run == 0 ? 6 : 1, $"{name} goes on to its end", w => w.Runs[run].FinishAsync()));
            events.AddRange(Times(1, $"{name}: OneDrive takes the change and the answer is lost", w => w.Runs[run].ResumeAsync(Command.LoseAnswer)));
            events.AddRange(Times(1, $"{name}: the request never arrives", w => w.Runs[run].ResumeAsync(Command.Drop)));
            events.AddRange(Times(1, $"{name} stops", w => w.Runs[run].StopAsync()));
        }

        await EventOrders.CheckAsync(async () => await World.CreateAsync(stores), events, 40, w => w.RulesAsync(), w => w.AtEndAsync());
    }

    private static IEnumerable<OrderEvent<World>> Times(int weight, string name, Func<World, Task<bool>> run) =>
        Enumerable.Repeat(new OrderEvent<World>(name, run), weight);

    private enum Command { Pass, LoseAnswer, Drop }

    /// <summary>What the user knows about one file of the note of the link.</summary>
    private sealed class Seen
    {
        public List<string> Words { get; } = [];

        public byte[]? WithoutLine { get; set; }

        public bool TakenAway { get; set; }

        public FakeMicrosoft.Entry? MovedOut { get; set; }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly VaultSyncJobTests.Clock clock = new();
        private readonly Dictionary<(int Account, string Id), Seen> files = [];
        private readonly HashSet<(int Account, int Version)> deletedByUser = [];
        private readonly int[] writesAfterDisconnect = [0, 0];
        private ServiceProvider services = null!;
        private RuleBrokenException? broken;
        private int? connected;
        private int version = 1;
        private int words;
        private bool exists = true;

        public FakeMicrosoft[] Clouds { get; }

        public Run[] Runs { get; }

        private World()
        {
            Clouds = [new FakeMicrosoft(clock), new FakeMicrosoft(clock)];
            Runs = [new Run(this), new Run(this)];
        }

        private IVaultStore Vault => services.GetRequiredService<IVaultStore>();

        private ICaptureStore Captures => services.GetRequiredService<ICaptureStore>();

        public static async Task<World> CreateAsync(OrderStores stores)
        {
            var world = new World();
            var cipher = new SettingsCipher(new byte[32]);
            world.services = await stores.EmptyAsync(s =>
            {
                s.AddSingleton<TimeProvider>(world.clock);
                if (s.Any(d => d.ServiceType == typeof(IVaultStore) && d.ImplementationFactory is not null))
                {
                    Func<CancellationToken, Task<SettingsCipher?>> key = _ => Task.FromResult<SettingsCipher?>(cipher);
                    s.AddSingleton<IVaultStore>(sp => sp.GetService<Microsoft.EntityFrameworkCore.IDbContextFactory<Squirrel.Adapters.Postgres.SquirrelDbContext>>() is { } db
                        ? new Squirrel.Adapters.Postgres.PostgresVaultStore(db, key)
                        : new InMemoryVaultStore(key));
                }
            });
            await world.PutLinkAsync();
            await world.SignInAsync(0);
            return world;
        }

        private Task PutLinkAsync()
        {
            var at = CaptureValidator.FormatTimestamp(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            return Captures.CreateIfAbsentAsync(new CaptureItem(Item, 2, "https://example.com/a", "A link", null, $"version {version}.", "web",
                CaptureStatus.Processed, at, at, "web", null, [], [], null, at) { Owner = Me }, Ct);
        }

        public async Task<bool> DeleteLinkAsync()
        {
            if (!exists)
            {
                return false;
            }

            exists = false;
            return await Captures.DeleteAsync(new OwnerScope(Me, false), Item, Ct);
        }

        public async Task<bool> ReturnLinkAsync()
        {
            if (exists)
            {
                return false;
            }

            exists = true;
            await PutLinkAsync();
            return true;
        }

        public async Task<bool> ChangeLinkAsync()
        {
            if (!exists)
            {
                return false;
            }

            version++;
            await Captures.UpdateAsync(new OwnerScope(Me, false), Item, i => i with { Note = $"version {version}." }, Ct);
            return true;
        }

        public async Task<bool> SignInAsync(int account)
        {
            if (connected == account)
            {
                return false;
            }

            connected = account;
            writesAfterDisconnect[account] = 0;
            clock.Now += TimeSpan.FromSeconds(1);
            await Vault.SignInAsync(Me, $"tenant:{account}", "name", Clouds[account].NewRefreshToken(), clock.Now, Ct);
            return true;
        }

        public async Task<bool> DisconnectAsync()
        {
            if (connected is null)
            {
                return false;
            }

            connected = null;
            await Vault.DisconnectAsync(Me, Ct);
            return true;
        }

        private static string Text(FakeMicrosoft.Entry file) => Encoding.UTF8.GetString(file.Content);

        private static bool IsLink(FakeMicrosoft.Entry file) => !file.IsFolder && VaultNote.Identity(file.Content) == ("link", Item);

        // The account that the user looks at: the connected one, else the first.
        private int Account => connected ?? 0;

        private FakeMicrosoft.Entry? Note => Clouds[Account].Entries.FirstOrDefault(IsLink);

        private Seen Of(int account, string id) => files.TryGetValue((account, id), out var seen) ? seen : files[(account, id)] = new Seen();

        private bool Edit(Func<string, Seen, string?> change)
        {
            if (Note is not { } note)
            {
                return false;
            }

            var seen = Of(Account, note.Id);
            if (change(Text(note), seen) is not { } text)
            {
                return false;
            }

            Clouds[Account].Edit(note.Id, text);
            seen.WithoutLine = VaultNote.LineStart(Encoding.UTF8.GetBytes(text)) < 0 ? Encoding.UTF8.GetBytes(text) : null;
            return true;
        }

        public Task<bool> UserWritesAsync() => Task.FromResult(Edit((text, seen) =>
        {
            seen.Words.Add($"word-{++words}.");
            return $"{text}{seen.Words[^1]}\n";
        }));

        public Task<bool> RemovesLineAsync() => Task.FromResult(Edit((text, _) =>
            text.Contains(VaultNote.Line, StringComparison.Ordinal) ? text.Replace(VaultNote.Line, NoLine, StringComparison.Ordinal) : null));

        public Task<bool> PutsLineBackAsync() => Task.FromResult(Edit((text, _) =>
            text.Contains(NoLine, StringComparison.Ordinal) ? text.Replace(NoLine, VaultNote.Line, StringComparison.Ordinal) : null));

        public async Task<bool> UserDeletesAsync()
        {
            if (Note is not { } note)
            {
                return false;
            }

            var seen = Of(Account, note.Id);
            // The model leaves out a delete of a note that Squirrel has not confirmed yet (#1099).
            var rows = await Vault.ListNotesAsync(Me, $"tenant:{Account}", Ct);
            if (Runs.All(r => r.Idle) && !seen.TakenAway && Text(note).Contains($"version {version}.", StringComparison.Ordinal)
                && rows.Any(r => r.ItemId == note.Id && r.Sending is null && r.State == VaultNoteStates.Synced))
            {
                deletedByUser.Add((Account, version));
            }

            seen.TakenAway = true;
            seen.Words.Clear();
            seen.WithoutLine = null;
            Clouds[Account].Remove(note.Id);
            return true;
        }

        public Task<bool> RenamesAsync()
        {
            if (Note is not { } note)
            {
                return Task.FromResult(false);
            }

            var entries = Clouds[Account].Entries;
            entries[entries.IndexOf(note)] = note with { Name = $"Mine {++words}.md", ETag = $"\"user-{words}\"" };
            return Task.FromResult(true);
        }

        public Task<bool> MovesOutAsync()
        {
            if (Note is not { } note)
            {
                return Task.FromResult(false);
            }

            var seen = Of(Account, note.Id);
            (seen.MovedOut, seen.TakenAway) = (note, true);
            Clouds[Account].MoveOut(note.Id);
            return Task.FromResult(true);
        }

        public Task<bool> MovesBackAsync()
        {
            var moved = files.FirstOrDefault(f => f.Key.Account == Account && f.Value.MovedOut is not null).Value;
            if (moved is null)
            {
                return Task.FromResult(false);
            }

            Clouds[Account].Entries.Add(moved.MovedOut! with { ETag = $"\"user-{++words}\"" });
            moved.MovedOut = null;
            return Task.FromResult(true);
        }

        private void Break(string rule, string detail) => broken ??= new RuleBrokenException(rule, detail);

        public Task RulesAsync()
        {
            if (broken is not null)
            {
                throw broken;
            }

            foreach (var ((account, id), seen) in files)
            {
                var file = seen.MovedOut ?? Clouds[account].Entries.FirstOrDefault(e => e.Id == id);
                if (seen.Words.Count > 0)
                {
                    RuleBrokenException.Unless(file is not null && seen.Words.All(w => Text(file).Contains(w, StringComparison.Ordinal)),
                        "NoWordIsLost", "A word that the user wrote is gone.");
                }

                if (seen.WithoutLine is { } yours)
                {
                    RuleBrokenException.Unless(file is not null && file.Content.AsSpan().SequenceEqual(yours), "YoursNeverWritten",
                        "A note without the line changed.");
                }
            }

            foreach (var (account, deleted) in deletedByUser)
            {
                RuleBrokenException.Unless(!Clouds[account].Entries.Any(e => IsLink(e)
                        && !(files.TryGetValue((account, e.Id), out var seen) && seen.TakenAway)
                        && Text(e).Contains($"version {deleted}.", StringComparison.Ordinal)),
                    "DeletedStaysDeleted", "A note that the user deleted is written again with the same content.");
            }

            for (var account = 0; account < Clouds.Length; account++)
            {
                var notes = Clouds[account].Entries.Count(e => IsLink(e) && !(files.TryGetValue((account, e.Id), out var seen) && seen.TakenAway));
                RuleBrokenException.Unless(notes <= 1, "OneFilePerNode", $"{notes} notes of the link in one account.");
            }

            return Task.CompletedTask;
        }

        public async Task AtEndAsync()
        {
            foreach (var run in Runs)
            {
                await run.FinishAsync();
            }

            await RulesAsync();
            if (connected is not { } account)
            {
                return;
            }

            var quiet = false;
            for (var round = 0; round < 8 && !quiet; round++)
            {
                var before = Changes(account);
                await Runs[0].StartAsync();
                await Runs[0].FinishAsync();
                await RulesAsync();
                quiet = Changes(account) == before;
            }

            RuleBrokenException.Unless(quiet, "EndsQuiet", "Each run still changes a file.");
            var row = (await Vault.ListNotesAsync(Me, $"tenant:{account}", Ct)).FirstOrDefault(r => r.Node == new VaultNode(VaultNodes.Link, Item));
            if (exists && row is { State: VaultNoteStates.Synced, NotThere: false }
                && Clouds[account].Entries.FirstOrDefault(e => e.Id == row.ItemId) is { } file
                && VaultNote.LineStart(file.Content) >= 0)
            {
                RuleBrokenException.Unless(Text(file).Contains($"version {version}.", StringComparison.Ordinal), "NotDueIsCurrent",
                    "A note that no run looks at again is old.");
            }
        }

        private int Changes(int account) => Clouds[account].Calls.Count(c => IsChange(c.Method) && c.Address.Host == "graph.microsoft.com");

        private static bool IsChange(HttpMethod method) => method == HttpMethod.Put || method == HttpMethod.Patch || method == HttpMethod.Delete;

        public async ValueTask DisposeAsync()
        {
            foreach (var run in Runs)
            {
                await run.StopAsync();
            }

            await services.DisposeAsync();
        }

        public sealed class Run(World world)
        {
            private CancellationTokenSource cancel = new();
            private TaskCompletionSource paused = new();
            private TaskCompletionSource<Command>? resume;
            private Task? run;
            private bool free;
            private bool pausedAtChange;

            public bool Idle => run is null;

            public async Task<bool> StartAsync()
            {
                if (run is not null)
                {
                    return false;
                }

                var services = world.services;
                var drive = new OneDriveClient(new HttpClient(new Gate(this)), world.Vault, "client", world.clock, NullLogger<OneDriveClient>.Instance);
                var job = new VaultSyncJob(world.Vault, drive,
                    new VaultGraphReader(world.Captures, services.GetRequiredService<IKnowledgeStore>(), services.GetRequiredService<ILearningStore>(),
                        services.GetRequiredService<IExtractStore>(), services.GetRequiredService<IStepStore>(), ExtractKinds.Default, new OwnerPolicy(null)),
                    services.GetRequiredService<IStepStore>(), services.GetRequiredService<IProcessingQueue>(),
                    services.GetRequiredService<IJobQueries>(), world.clock, NullLogger<VaultSyncJob>.Instance);
                (paused, free) = (new TaskCompletionSource(), false);
                run = job.RunAsync(JobKinds.VaultSyncMessage(Me), false, cancel.Token);
                await WaitAsync();
                return true;
            }

            public async Task<bool> ResumeAsync(Command command)
            {
                if (resume is not { } waiting || (command == Command.LoseAnswer && !pausedAtChange))
                {
                    return false;
                }

                resume = null;
                paused = new TaskCompletionSource();
                waiting.SetResult(command);
                await WaitAsync();
                return true;
            }

            public async Task<bool> FinishAsync()
            {
                if (run is null)
                {
                    return false;
                }

                free = true;
                return await ResumeAsync(Command.Pass);
            }

            public async Task<bool> StopAsync()
            {
                if (run is null)
                {
                    return false;
                }

                await cancel.CancelAsync();
                var ended = run;
                (run, resume, cancel) = (null, null, new CancellationTokenSource());
                try
                {
                    await ended;
                }
                catch (OperationCanceledException)
                {
                }

                return true;
            }

            private async Task WaitAsync()
            {
                if (await Task.WhenAny(run!, paused.Task) == run)
                {
                    var ended = run!;
                    run = null;
                    await ended;
                }
            }

            /// <summary>The way to the two accounts: it stops the run before the requests that an event can come between.</summary>
            private sealed class Gate(Run owner) : HttpMessageHandler
            {
                private readonly HttpMessageInvoker router = new(new VaultSyncJobTests.Router(owner.World.Clouds), false);

                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    var path = request.RequestUri!.AbsolutePath;
                    var graph = request.RequestUri.Host == "graph.microsoft.com";
                    var change = graph && IsChange(request.Method);
                    var command = Command.Pass;
                    if (!owner.free && (change || request.RequestUri.Host == FakeMicrosoft.DownloadHost || path.EndsWith("/children", StringComparison.Ordinal)))
                    {
                        owner.pausedAtChange = change;
                        var answer = owner.resume = new TaskCompletionSource<Command>(TaskCreationOptions.RunContinuationsAsynchronously);
                        owner.paused.TrySetResult();
                        command = await answer.Task.WaitAsync(cancellationToken);
                    }

                    if (command == Command.Drop)
                    {
                        throw new HttpRequestException("The request never arrives.");
                    }

                    var before = owner.World.Clouds.Select((_, i) => owner.World.Changes(i)).ToArray();
                    var response = await router.SendAsync(request, cancellationToken);
                    if (change && response.IsSuccessStatusCode)
                    {
                        owner.World.CountAfterDisconnect(before);
                    }

                    return change && command == Command.LoseAnswer ? throw new HttpRequestException("The answer is lost.") : response;
                }
            }

            private World World => world;
        }

        private void CountAfterDisconnect(int[] before)
        {
            for (var account = 0; account < Clouds.Length; account++)
            {
                if (account != connected && Changes(account) > before[account] && ++writesAfterDisconnect[account] > 1)
                {
                    Break("OneWriteAfterDisconnect", "A run goes on to write after the user left the account.");
                }
            }
        }
    }
}
