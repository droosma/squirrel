using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Adapters.Tests;
using Squirrel.Core;
using Squirrel.Pipeline;
using Xunit.Abstractions;

namespace Squirrel.Worker.Tests;

public partial class VaultSyncJobTests(ITestOutputHelper output)
{
    private static readonly ItemOwner Me = new("github", "1");
    private static readonly ItemOwner Other = new("github", "2");
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Below = "My own words.";

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Now += dueTime;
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

    internal sealed class Router(IReadOnlyList<FakeMicrosoft> accounts) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var all = $"{request.RequestUri} {request.Headers.Authorization?.Parameter} {body}";
            var account = accounts.FirstOrDefault(a => a.Secrets.Any(s => all.Contains(s, StringComparison.Ordinal))) ?? accounts[0];
            return await new HttpMessageInvoker(account, false).SendAsync(request, cancellationToken);
        }
    }

    private sealed class World
    {
        public readonly Clock Clock = new();
        public readonly FakeMicrosoft Cloud;
        public readonly FakeMicrosoft OtherCloud;
        public readonly InMemoryCaptureStore Captures = new();
        public readonly InMemoryKnowledgeStore Knowledge;
        public readonly InMemoryLearningStore Learnings;
        public readonly InMemoryExtractStore Extracts;
        public readonly InMemoryVaultStore Vault;
        public readonly InMemoryProcessingQueue Queue;
        private readonly OneDriveClient drive;
        private readonly SettingsCipher cipher = new(new byte[32]);

        public World()
        {
            Cloud = new FakeMicrosoft(Clock);
            OtherCloud = new FakeMicrosoft(Clock);
            Knowledge = new InMemoryKnowledgeStore(Captures);
            Learnings = new InMemoryLearningStore(Captures, Knowledge, Clock);
            Extracts = new InMemoryExtractStore(Captures);
            Vault = new InMemoryVaultStore(_ => Task.FromResult<SettingsCipher?>(cipher));
            Queue = new InMemoryProcessingQueue(Clock);
            drive = new OneDriveClient(new HttpClient(new Router([Cloud, OtherCloud])), Vault, "client", Clock, NullLogger<OneDriveClient>.Instance);
        }

        public Task MergeAsync() => new InMemoryUserDataStore(Captures, Knowledge, new InMemoryReadingQueueStore(Captures, Knowledge, Clock),
            new InMemoryAskStore(Clock), new InMemoryResearchStore(Clock), new InMemoryAccessTokenStore(), Learnings, Vault, Queue,
            time: Clock).MergeAsync(Other, Me, Ct);

        public Task SignInAsync(ItemOwner owner, int account, FakeMicrosoft cloud) =>
            Vault.SignInAsync(owner, $"tenant:{account}", "name", cloud.NewRefreshToken(), Clock.Now, Ct);

        public async Task TopicAsync(string itemId, string name, ItemOwner owner)
        {
            var graph = new KnowledgeOwner(owner.Provider, owner.UserId);
            var topic = await Knowledge.CreateTopicAsync(graph, name, "topic", "active", null, null, Ct)
                ?? (await Knowledge.ListTopicsAsync(graph, null, Ct)).Single(t => t.Topic.Name == name).Topic;
            await Knowledge.AddLinkAsync(graph, new KnowledgeLink("item-topic", itemId, topic.Id, "model", itemId), Ct);
        }

        public void WriteAll(FakeMicrosoft cloud)
        {
            foreach (var file in cloud.Entries.Where(e => !e.IsFolder && !Encoding.UTF8.GetString(e.Content).Contains("Words in ")).ToList())
            {
                cloud.Edit(file.Id, Encoding.UTF8.GetString(file.Content) + $"Words in {file.Id}.\n");
            }
        }

        public static Dictionary<string, string> Files(FakeMicrosoft cloud) =>
            cloud.Entries.Where(e => !e.IsFolder).ToDictionary(e => e.Id, e => Encoding.UTF8.GetString(e.Content));

        public VaultSyncJob Job() => new(Vault, drive,
            new VaultGraphReader(Captures, Knowledge, Learnings, Extracts, Captures, ExtractKinds.Default, new OwnerPolicy(null)),
            Captures, Queue, Queue, Clock, NullLogger<VaultSyncJob>.Instance);

        public Task ConnectAsync(ItemOwner owner, FakeMicrosoft cloud) =>
            Vault.SignInAsync(owner, $"tenant:{owner.UserId}", "name", cloud.NewRefreshToken(), Clock.Now, Ct);

        public async Task<World> ConnectedAsync()
        {
            await ConnectAsync(Me, Cloud);
            return this;
        }

        public async Task<OneDriveConnection> RunAsync(ItemOwner? owner = null)
        {
            var user = owner ?? Me;
            var result = await Job().RunAsync(JobKinds.VaultSyncMessage(user), false, Ct);
            Assert.Equal(KindJobResult.Done, result);
            return (await Vault.GetConnectionAsync(user, Ct))!;
        }

        public async Task<int> RunAllAsync()
        {
            var runs = 1;
            await RunAsync();
            while (await Queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct) is { } job)
            {
                await Queue.CompleteAsync(job, Ct);
                await RunAsync();
                Assert.True(++runs < 20, "The runs do not end.");
            }

            return runs;
        }

        public Task ItemAsync(string id, string title, ItemOwner? owner = null, string status = CaptureStatus.Processed, string? note = null,
            int minute = 0, DateTimeOffset? received = null)
        {
            var captured = CaptureValidator.FormatTimestamp(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute));
            return Captures.CreateIfAbsentAsync(new CaptureItem(id, 2, $"https://example.com/{id}", title, null, note, "web", status, captured,
                received is { } at ? CaptureValidator.FormatTimestamp(at) : captured, "web", null, [], [], null, captured)
            { Owner = owner ?? Me }, Ct);
        }

        public Task<bool> DeleteItemAsync(string id) => Captures.DeleteAsync(new OwnerScope(Me, false), id, Ct);

        public async Task<string> LearnAsync(string itemId, string text) =>
            (await Learnings.ReplaceForItemAsync(new KnowledgeOwner(Me.Provider, Me.UserId), itemId,
                [new LearningEntry(text, "Because.", null, null, 0)], Ct)).Ids[0];

        public Task NoteAsync(string id, string note) =>
            Captures.UpdateAsync(new OwnerScope(Me, false), id, i => i with { Note = note }, Ct);

        public FakeMicrosoft.Entry? File(string name, FakeMicrosoft? cloud = null) =>
            (cloud ?? Cloud).Entries.SingleOrDefault(e => !e.IsFolder && e.Name == name + ".md");

        public string Text(string name, FakeMicrosoft? cloud = null) => Encoding.UTF8.GetString(File(name, cloud)!.Content);

        public void Write(string name, string words = Below) => Cloud.Edit(File(name)!.Id, Text(name) + words + "\n");

        public string[] Names(FakeMicrosoft? cloud = null) =>
            [.. (cloud ?? Cloud).Entries.Where(e => !e.IsFolder).Select(e => e.Name[..^3]).Order(StringComparer.Ordinal)];

        public async Task<WrittenVaultNote> RowAsync(string name) =>
            (await Vault.ListNotesAsync(Me, "tenant:1", Ct)).Single(r => r.Name == name);

        public int Writes => Cloud.Calls.Count(c => c.Method == HttpMethod.Put || c.Method == HttpMethod.Delete);
    }

    private static Task<World> WorldAsync() => new World().ConnectedAsync();

    [Fact]
    public async Task The_whole_graph_is_written_and_a_change_follows()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "First link", minute: 1);
        await w.LearnAsync("a", "Keep it small");

        var connection = await w.RunAsync();

        Assert.Equal(["First link", "Keep it small", "Squirrel"], w.Names());
        Assert.Contains("[[Keep it small]]", w.Text("First link"));
        Assert.Contains(VaultNote.Line, w.Text("First link"));
        Assert.Equal((null, 0, "Apps/Squirrel", w.Clock.Now), (connection.Trouble, connection.Waiting, connection.Folder, connection.LastSyncedAt));
        Dump("After the first fill", w);

        var requests = w.Cloud.Calls.Count;
        await w.RunAsync();
        Assert.Equal(requests, w.Cloud.Calls.Count);

        await w.ItemAsync("b", "Second link", minute: 2);
        await w.RunAsync();

        Assert.Equal(["First link", "Keep it small", "Second link", "Squirrel"], w.Names());
        Assert.Contains("[[Second link]]", w.Text("Squirrel"));
        Dump("After a new link", w);

        await w.DeleteItemAsync("b");
        await w.RunAsync();

        Assert.Equal(["First link", "Keep it small", "Squirrel"], w.Names());
        Assert.DoesNotContain("[[Second link]]", w.Text("Squirrel"));
        Dump("After the link was deleted", w);
    }

    [Fact]
    public async Task A_first_fill_of_500_nodes_takes_several_runs_and_goes_on_after_a_restart_without_a_second_note()
    {
        var w = await WorldAsync();
        for (var i = 0; i < 500; i++)
        {
            await w.ItemAsync($"item-{i:000}", $"Link {i:000}", minute: i);
        }

        var uploads = 0;
        w.Cloud.Lost = call => call.Method == HttpMethod.Put && ++uploads == 250 ? throw new InvalidOperationException("stop") : false;
        await w.RunAsync();
        Assert.Equal(VaultSyncJob.MaxWrites, uploads);
        Assert.Equal("Link 499", w.Cloud.Entries.First(e => !e.IsFolder).Name[..^3]);
        Assert.NotNull(await w.Queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.RunAsync());
        w.Cloud.Lost = null;

        var connection = await w.RunAsync();
        connection = await w.RunAsync();

        Assert.Equal(501, w.Names().Distinct().Count());
        Assert.Equal(501, w.Names().Length);
        Assert.Equal(501, w.Cloud.Calls.Count(c => c.Method == HttpMethod.Put));
        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(VaultSyncJob.MaxRestarts + 1, false)]
    public async Task Text_that_the_user_writes_between_the_read_and_the_write_stays(int changes, bool written)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await w.RunAsync();
        await w.NoteAsync("a", "new note");
        var done = 0;
        w.Cloud.Instead = call =>
        {
            if (call.Method == HttpMethod.Put && call.IfMatch is not null && call.Address.AbsolutePath.Contains(Uri.EscapeDataString(w.File("A link")!.Id))
                && done < changes)
            {
                w.Write("A link", $"{Below} {++done}");
            }

            return null;
        };

        await w.RunAsync();

        Assert.Equal(changes, done);
        for (var i = 1; i <= changes; i++)
        {
            Assert.Contains($"{Below} {i}", w.Text("A link"));
        }

        Assert.Equal(written, w.Text("A link").Contains("> new note"));
        var connection = await w.RunAsync();
        Assert.Contains("> new note", w.Text("A link"));
        Assert.Contains($"{Below} {changes}", w.Text("A link"));
        Assert.Equal(0, connection.Waiting);
    }

    [Fact]
    public async Task A_deleted_link_takes_its_note_only_without_own_text()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "Empty one");
        await w.ItemAsync("b", "Written one", minute: 1);
        await w.ItemAsync("c", "Joined", minute: 2);
        await w.LearnAsync("c", "Gone soon");
        await w.RunAsync();
        w.Write("Written one");
        w.Write("Gone soon");

        await w.DeleteItemAsync("a");
        await w.DeleteItemAsync("b");
        await w.LearnAsync("c", "Another one");
        await w.RunAsync();

        Assert.Null(w.File("Empty one"));
        Assert.Contains("> Squirrel no longer has this link. It keeps this note because you wrote in it.", w.Text("Written one"));
        Assert.Contains(Below, w.Text("Written one"));
        Assert.Contains("> Squirrel no longer has this learning.", w.Text("Gone soon"));
        Assert.Contains(Below, w.Text("Gone soon"));
        var writes = w.Writes;
        await w.ItemAsync("d", "Later", minute: 3);
        await w.RunAsync();
        Assert.Single(w.Text("Written one").Split("Squirrel no longer has").Skip(1));
        Assert.Equal(writes + 2, w.Writes);
    }

    [Fact]
    public async Task A_note_that_the_user_deleted_comes_back_only_when_its_own_content_changes()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "Thrown away");
        await w.RunAsync();
        w.Cloud.Remove(w.File("Thrown away")!.Id);

        await w.ItemAsync("b", "Another", minute: 1);
        await w.RunAsync();
        await w.RunAsync();

        Assert.Null(w.File("Thrown away"));
        Assert.True((await w.RowAsync("Thrown away")).NotThere);

        await w.NoteAsync("a", "changed");
        await w.RunAsync();

        Assert.Contains("> changed", w.Text("Thrown away"));
        Assert.False((await w.RowAsync("Thrown away")).NotThere);
    }

    [Fact]
    public async Task A_renamed_note_keeps_its_name_and_the_links_follow_and_a_note_without_the_line_is_left_alone()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "Old name");
        await w.ItemAsync("b", "Mine now", minute: 1);
        await w.RunAsync();
        var renamed = w.File("Old name")!;
        w.Cloud.Entries[w.Cloud.Entries.IndexOf(renamed)] = renamed with { Name = "New name.md" };
        w.Cloud.Edit(w.File("Mine now")!.Id, "only my text\n");

        await w.ItemAsync("c", "Third", minute: 2);
        await w.RunAsync();

        Assert.Null(w.File("Old name"));
        Assert.Contains("[[New name]]", w.Text("Squirrel"));
        Assert.Equal("New name", (await w.RowAsync("New name")).Name);
        Assert.Equal("only my text\n", w.Text("Mine now"));

        await w.NoteAsync("b", "changed");
        await w.RunAsync();
        Assert.Equal("only my text\n", w.Text("Mine now"));
        Assert.Equal(VaultNoteStates.Yours, (await w.RowAsync("Mine now")).State);

        await w.DeleteItemAsync("b");
        await w.RunAsync();
        Assert.True((await w.RowAsync("Mine now")).LookedSinceGone);
        var reads = w.Cloud.Calls.Count;
        await w.RunAsync();
        Assert.Equal(reads, w.Cloud.Calls.Count);
        Assert.Equal("only my text\n", w.Text("Mine now"));
    }

    [Theory]
    [InlineData("First link>Same", "First learning>Same")]
    [InlineData("First link>First learning")]
    [InlineData("First link>Second link", "Second link>First learning")]
    public async Task A_new_name_that_two_notes_would_share_is_not_stored(params string[] renames)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "First link", minute: 1);
        await w.ItemAsync("b", "Second link", minute: 2);
        await w.LearnAsync("a", "First learning");
        await w.RunAsync();
        string[] stored = ["First link", "First learning", "Second link"];
        var ids = stored.ToDictionary(n => n, n => w.File(n)!.Id);
        foreach (var name in stored)
        {
            w.Write(name, $"Own words of {name}.");
        }

        foreach (var rename in renames.Select(r => r.Split('>')))
        {
            var file = w.Cloud.Entries.Single(e => e.Id == ids[rename[0]]);
            w.Cloud.Entries[w.Cloud.Entries.IndexOf(file)] = file with { Name = $"{rename[1]}.md" };
        }

        await w.ItemAsync("c", "Third link", minute: 3);
        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.NotNull(w.File("Third link"));
        var rows = await w.Vault.ListNotesAsync(Me, "tenant:1", Ct);
        foreach (var name in stored)
        {
            Assert.Equal(name, rows.Single(r => r.ItemId == ids[name]).Name);
            Assert.Contains(VaultNote.Line, Encoding.UTF8.GetString(w.Cloud.Entries.Single(e => e.Id == ids[name]).Content));
            Assert.Contains($"Own words of {name}.", Encoding.UTF8.GetString(w.Cloud.Entries.Single(e => e.Id == ids[name]).Content));
        }
    }

    [Fact]
    public async Task A_new_format_renews_all_notes_and_keeps_all_own_text()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "One");
        await w.ItemAsync("b", "Two", minute: 1);
        await w.ItemAsync("c", "Deleted", minute: 2);
        await w.RunAsync();
        w.Write("One", "kept one");
        w.Write("Two", "kept two");
        foreach (var name in new[] { "One", "Two", "Squirrel" })
        {
            var file = w.File(name)!;
            w.Cloud.Edit(file.Id, "the old format\n" + Encoding.UTF8.GetString(file.Content));
        }

        w.Cloud.Remove(w.File("Deleted")!.Id);
        var earlier = (await w.Vault.ListNotesAsync(Me, "tenant:1", Ct))
            .Select(r => r with { Format = 0, Written = new VaultHashes("old", "old") }).ToList();
        Assert.True(await w.Vault.ChangeNotesAsync(Me, "tenant:1", (await w.Vault.GetConnectionAsync(Me, Ct))!.SavedAt, [], earlier, Ct));

        await w.RunAsync();

        Assert.Equal(["One", "Squirrel", "Two"], w.Names());
        Assert.DoesNotContain("the old format", w.Text("One") + w.Text("Two") + w.Text("Squirrel"));
        Assert.Contains("kept one", w.Text("One"));
        Assert.Contains("kept two", w.Text("Two"));
        Assert.All(await w.Vault.ListNotesAsync(Me, "tenant:1", Ct), r => Assert.Equal(VaultWriter.FormatVersion, r.Format));
    }

    [Fact]
    public async Task A_note_with_no_record_of_its_write_is_looked_at_again()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "One");
        await w.RunAsync();
        var row = await w.RowAsync("One");
        Assert.True(await w.Vault.ChangeNotesAsync(Me, "tenant:1", (await w.Vault.GetConnectionAsync(Me, Ct))!.SavedAt, [],
            [row with { Written = null }], Ct));
        var writes = w.Writes;

        await w.RunAsync();

        Assert.Equal(row.Written, (await w.RowAsync("One")).Written);
        Assert.Equal(writes, w.Writes);
    }

    [Fact]
    public async Task A_name_that_is_taken_at_the_upload_is_no_refusal_and_gets_a_number()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "Taken");
        var added = false;
        w.Cloud.Instead = call =>
        {
            if (!added && call.Method == HttpMethod.Put && call.Address.AbsolutePath.Contains("Taken.md"))
            {
                added = true;
                var folder = w.Cloud.Entries.Single(e => e.IsFolder && e.Name == "Links").Id;
                w.Cloud.Add("Taken.md", "not of Squirrel\n", folder);
            }

            return null;
        };

        var connection = await w.RunAsync();

        Assert.Equal((null, 1, null), (connection.Trouble, connection.Waiting, connection.LastSyncedAt));
        connection = await w.RunAsync();

        Assert.Equal(["Squirrel", "Taken", "Taken (2)"], w.Names());
        Assert.Equal("not of Squirrel\n", w.Text("Taken"));
        Assert.Contains("[[Taken (2)]]", w.Text("Squirrel"));
        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
    }

    [Fact]
    public async Task A_note_that_comes_back_into_the_folder_is_due_once()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "Renamed later");
        await w.ItemAsync("b", "Moved away", minute: 1);
        await w.Knowledge.AddLinkAsync(new KnowledgeOwner(Me.Provider, Me.UserId), new KnowledgeLink("mentions", "b", "a", "model", "b"), Ct);
        await w.RunAsync();
        var moved = w.File("Moved away")!;
        w.Cloud.MoveOut(moved.Id);
        var target = w.File("Renamed later")!;
        w.Cloud.Entries[w.Cloud.Entries.IndexOf(target)] = target with { Name = "Renamed.md" };

        await w.ItemAsync("c", "Something", minute: 2);
        await w.RunAsync();
        Assert.True((await w.RowAsync("Moved away")).NotThere);
        Assert.Null(w.File("Moved away"));

        w.Cloud.Entries.Add(moved);
        await w.ItemAsync("d", "Something else", minute: 3);
        await w.RunAsync();

        Assert.Contains("[[Renamed]]", w.Text("Moved away"));
        Assert.False((await w.RowAsync("Moved away")).NotThere);
    }

    [Fact]
    public async Task A_note_of_a_name_goes_over_to_the_entity_that_made_a_link()
    {
        var w = await WorldAsync();
        var owner = new KnowledgeOwner(Me.Provider, Me.UserId);
        await w.ItemAsync("a", "One");
        await w.ItemAsync("b", "Two", minute: 1);
        var project = await w.Knowledge.UpsertEntityAsync(owner, "project", "Ada", [], Ct);
        await w.Knowledge.AddLinkAsync(owner, new KnowledgeLink("item-entity", "a", project.Id, "model", "a"), Ct);
        await w.Knowledge.AddLinkAsync(owner, new KnowledgeLink("item-entity", "b", project.Id, "model", "b"), Ct);
        await w.RunAsync();
        var file = w.File("Ada")!;
        w.Write("Ada");

        var person = await w.Knowledge.UpsertEntityAsync(owner, "person", "Ada", [], Ct);
        await w.Knowledge.AddLinkAsync(owner, new KnowledgeLink("created-by", "a", person.Id, "model", "a"), Ct);
        await w.RunAsync();

        Assert.Equal(file.Id, w.File("Ada")!.Id);
        Assert.Contains("squirrel: creator", w.Text("Ada"));
        Assert.Contains(Below, w.Text("Ada"));
        Assert.Equal(person.Id, (await w.RowAsync("Ada")).Node.Id);
    }

    [Theory]
    [InlineData(CaptureStatus.Summarised, 10, false, false)]
    [InlineData(CaptureStatus.Summarised, 10, true, true)]
    [InlineData(CaptureStatus.Summarised, 16, false, true)]
    [InlineData(CaptureStatus.Failed, 1, false, true)]
    public async Task A_new_link_waits_for_its_learnings(string status, int minutesAgo, bool learned, bool written)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "Young", status: status, received: w.Clock.Now.AddMinutes(-minutesAgo));
        if (learned)
        {
            await w.Captures.AddAsync("a", new CaptureStep(PipelineSteps.Learnings, "done", "ItemLearnings", "1",
                CaptureValidator.FormatTimestamp(w.Clock.Now), CaptureValidator.FormatTimestamp(w.Clock.Now), null, null), Ct);
        }

        var connection = await w.RunAsync();

        Assert.Equal(written, w.File("Young") is not null);
        Assert.Equal(written ? 0 : 1, connection.Waiting);
        Assert.Equal(written, connection.LastSyncedAt is not null);
    }

    [Theory]
    [InlineData(507, VaultTrouble.Full)]
    [InlineData(429, VaultTrouble.Busy)]
    [InlineData(500, VaultTrouble.OutOfReach)]
    public async Task A_trouble_at_an_upload_is_stored_and_a_later_run_writes(int status, string trouble)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        w.Cloud.Instead = call => call.Method == HttpMethod.Put ? FakeMicrosoft.Error((System.Net.HttpStatusCode)status, "x") : null;

        var connection = await w.RunAsync();

        Assert.Equal((trouble, 2), (connection.Trouble, connection.Waiting));
        w.Cloud.Instead = null;
        w.Clock.Now += TimeSpan.FromMinutes(10);
        connection = await w.RunAsync();
        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Equal(["A link", "Squirrel"], w.Names());
    }

    [Fact]
    public async Task A_run_stores_its_progress_at_the_start_and_at_most_once_a_second()
    {
        var w = await LinksAsync(20);
        var seen = new List<VaultProgress>();
        w.Cloud.Lost = call =>
        {
            if (call.Method == HttpMethod.Put)
            {
                seen.Add(w.Vault.GetConnectionAsync(Me, Ct).Result!.Progress!);
            }

            return false;
        };

        var connection = await w.RunAsync();

        Assert.Equal((0, 21, "Link 019"), (seen[0].Done, seen[0].Total, seen[0].Current));
        var stored = seen.Distinct().ToList();
        Assert.True(stored.Count is > 2 and < 21, $"{stored.Count} stores");
        Assert.All(stored.Zip(stored.Skip(1)), p => Assert.True(p.Second.At - p.First.At >= VaultSyncJob.ProgressPause));
        Assert.All(stored.Zip(stored.Skip(1)), p => Assert.True(p.Second.Done > p.First.Done));
        Assert.Null(connection.Progress);
        Assert.Equal("https://onedrive.live.com/squirrel", connection.FolderUrl);
    }

    [Fact]
    public async Task A_first_fill_of_two_runs_counts_on()
    {
        var w = await LinksAsync(VaultSyncJob.MaxWrites + 10);
        var seen = new List<VaultProgress>();
        w.Cloud.Lost = call =>
        {
            if (call.Method == HttpMethod.Put)
            {
                seen.Add(w.Vault.GetConnectionAsync(Me, Ct).Result!.Progress!);
            }

            return false;
        };

        var first = await w.RunAsync();
        Assert.Equal((VaultSyncJob.MaxWrites, 211, (string?)null, (DateTimeOffset?)w.Clock.Now),
            (first.Progress!.Done, first.Progress.Total, first.Progress.Current, first.Progress.At));
        var before = seen.Count;
        var second = await w.RunAsync();

        Assert.Equal((VaultSyncJob.MaxWrites, 211), (seen[before].Done, seen[before].Total));
        Assert.Null(second.Progress);
    }

    [Fact]
    public async Task A_trouble_ends_the_progress_and_the_next_run_counts_on()
    {
        var w = await LinksAsync(8);
        var uploads = 0;
        w.Cloud.Instead = call => call.Method == HttpMethod.Put && ++uploads > 3 ? FakeMicrosoft.Error((System.Net.HttpStatusCode)507, "x") : null;

        var connection = await w.RunAsync();

        Assert.Equal((VaultTrouble.Full, new VaultProgress(3, 9, null, null)), (connection.Trouble, connection.Progress));
        VaultProgress? resumed = null;
        w.Cloud.Instead = null;
        w.Cloud.Lost = call =>
        {
            if (call.Method == HttpMethod.Put)
            {
                resumed ??= w.Vault.GetConnectionAsync(Me, Ct).Result!.Progress;
            }

            return false;
        };
        connection = await w.RunAsync();
        Assert.Equal((3, 9), (resumed!.Done, resumed.Total));
        Assert.Null(connection.Progress);
    }

    [Fact]
    public async Task An_error_that_ends_a_run_ends_the_progress()
    {
        var w = await LinksAsync(8);
        var uploads = 0;
        w.Cloud.Lost = call => call.Method == HttpMethod.Put && ++uploads == 3 ? throw new InvalidOperationException("stop") : false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.RunAsync());

        var progress = (await w.Vault.GetConnectionAsync(Me, Ct))!.Progress!;
        Assert.Equal((2, 9, (string?)null, (DateTimeOffset?)null), (progress.Done, progress.Total, progress.Current, progress.At));
    }

    [Fact]
    public async Task An_error_before_the_first_report_of_a_next_run_ends_the_progress()
    {
        var w = await LinksAsync(VaultSyncJob.MaxWrites + 10);
        await w.RunAsync();
        w.Cloud.Lost = _ => throw new InvalidOperationException("stop");

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.RunAsync());

        var progress = (await w.Vault.GetConnectionAsync(Me, Ct))!.Progress!;
        Assert.Equal((VaultSyncJob.MaxWrites, 211, (DateTimeOffset?)null), (progress.Done, progress.Total, progress.At));
    }

    private static void FailUploads(World w, params string[] names) =>
        w.Cloud.Instead = call => call.Method == HttpMethod.Put
            && names.Any(n => Uri.UnescapeDataString(call.Address.AbsolutePath).Contains($"/{n}.md", StringComparison.Ordinal))
                ? FakeMicrosoft.Error(System.Net.HttpStatusCode.InternalServerError, "x")
                : null;

    private static async Task<World> LinksAsync(int count)
    {
        var w = await WorldAsync();
        for (var i = 0; i < count; i++)
        {
            await w.ItemAsync($"item-{i:000}", $"Link {i:000}", minute: i);
        }

        return w;
    }

    [Theory]
    [InlineData(new[] { 7, 6, 4, 3 }, new[] { 0, 1, 2, 5 }, true)]
    [InlineData(new[] { 6, 5, 4 }, new[] { 7 }, false)]
    public async Task A_note_out_of_reach_is_left_and_3_in_a_row_stop_the_run(int[] failing, int[] written, bool home)
    {
        var w = await LinksAsync(8);
        FailUploads(w, [.. failing.Select(i => $"Link {i:000}")]);

        var connection = await w.RunAsync();

        Assert.Equal([.. written.Select(i => $"Link {i:000}"), .. home ? ["Squirrel"] : Array.Empty<string>()], w.Names());
        Assert.Equal((VaultTrouble.OutOfReach, 9 - w.Names().Length), (connection.Trouble, connection.Waiting));
    }

    [Fact]
    public async Task A_note_out_of_reach_does_not_stop_the_next_run_of_a_full_one()
    {
        var w = await LinksAsync(VaultSyncJob.MaxWrites + 5);
        FailUploads(w, $"Link {VaultSyncJob.MaxWrites + 4:000}");

        var connection = await w.RunAsync();

        Assert.Equal(VaultTrouble.OutOfReach, connection.Trouble);
        Assert.Equal(VaultSyncJob.MaxWrites, w.Names().Length);
        Assert.True(await w.Queue.HasWaitingAsync(JobKinds.VaultSync, JobKinds.VaultSyncItemId(Me), Ct));
    }

    [Fact]
    public async Task A_note_that_goes_between_the_read_and_the_replace_is_not_there()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await w.RunAsync();
        await w.NoteAsync("a", "new note");
        var id = w.File("A link")!.Id;
        w.Cloud.Instead = call =>
        {
            if (call.Method == HttpMethod.Put && call.IfMatch is not null && call.Address.AbsolutePath.Contains(Uri.EscapeDataString(id))
                && w.Cloud.Entries.Any(e => e.Id == id))
            {
                w.Cloud.Remove(id);
                return FakeMicrosoft.Error(System.Net.HttpStatusCode.NotFound, "itemNotFound");
            }

            return null;
        };

        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Contains("> new note", w.Text("A link"));
    }

    [Fact]
    public async Task A_note_that_goes_between_the_read_and_the_delete_stays_deleted()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await w.RunAsync();
        await w.DeleteItemAsync("a");
        var id = w.File("A link")!.Id;
        w.Cloud.Instead = call =>
        {
            if (call.Method == HttpMethod.Delete)
            {
                w.Cloud.Remove(id);
                return FakeMicrosoft.Error(System.Net.HttpStatusCode.NotFound, "itemNotFound");
            }

            return null;
        };

        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        var row = await w.RowAsync("A link");
        Assert.Equal((true, VaultNoteStates.Synced), (row.NotThere, row.State));
    }

    [Fact]
    public async Task One_user_who_is_signed_out_does_not_stop_another_user()
    {
        var w = await WorldAsync();
        await w.ConnectAsync(Other, w.OtherCloud);
        await w.ItemAsync("a", "Mine");
        await w.ItemAsync("b", "Theirs", Other);
        w.Cloud.EndSignIns();

        var mine = await w.RunAsync(Me);
        var theirs = await w.RunAsync(Other);

        Assert.Equal(VaultTrouble.SignedOut, mine.Trouble);
        Assert.Null(theirs.Trouble);
        Assert.Empty(w.Names());
        Assert.Equal(["Squirrel", "Theirs"], w.Names(w.OtherCloud));
        var calls = w.Cloud.Calls.Count;
        await w.RunAsync(Me);
        Assert.Equal(calls, w.Cloud.Calls.Count);
    }

    [Fact]
    public async Task A_disconnect_during_a_run_stops_it_before_the_next_upload()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "One");
        await w.ItemAsync("b", "Two", minute: 1);
        w.Cloud.Lost = call =>
        {
            if (call.Method == HttpMethod.Put)
            {
                w.Vault.DisconnectAsync(Me, Ct).Wait();
            }

            return false;
        };

        await w.Job().RunAsync(JobKinds.VaultSyncMessage(Me), false, Ct);

        Assert.Equal(["Two"], w.Names());
    }

    [Fact]
    public async Task A_second_run_of_a_user_ends_without_work()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "One");
        await using var held = await w.Vault.TryLockRunAsync(Me, Ct);

        await w.RunAsync();

        Assert.Empty(w.Cloud.Calls);
    }

    [Fact]
    public async Task A_change_during_a_run_queues_the_next_run()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "One");
        w.Cloud.Lost = call =>
        {
            if (call.Method == HttpMethod.Put)
            {
                w.Cloud.Lost = null;
                w.ItemAsync("b", "Meanwhile", minute: 1).Wait();
            }

            return false;
        };

        Assert.Equal(2, await w.RunAllAsync());
        Assert.Equal(["Meanwhile", "One", "Squirrel"], w.Names());
    }

    private static async Task<World> TwoUsersAsync(int? mine, int? theirs, FakeMicrosoft? theirCloud = null, World? world = null)
    {
        var w = world ?? new World();
        await w.ItemAsync("a", "My link", minute: 1);
        await w.ItemAsync("b", "Their link", Other, minute: 2);
        await w.TopicAsync("a", "rust", Me);
        await w.TopicAsync("b", "rust", Other);
        if (mine is { } account)
        {
            await w.SignInAsync(Me, account, w.Cloud);
            await w.RunAsync(Me);
        }

        if (theirs is { } second)
        {
            await w.SignInAsync(Other, second, theirCloud ?? w.Cloud);
            await w.RunAsync(Other);
        }

        w.WriteAll(w.Cloud);
        w.WriteAll(w.OtherCloud);
        return w;
    }

    private static void KeptOwnWords(Dictionary<string, string> before, FakeMicrosoft cloud)
    {
        var after = World.Files(cloud);
        foreach (var (id, text) in before)
        {
            Assert.Contains($"Words in {id}.", text);
            Assert.Contains($"Words in {id}.", after[id]);
        }
    }

    private static async Task NoSecondNoteForANodeAsync(World w, int account)
    {
        var rows = await w.Vault.ListNotesAsync(Me, $"tenant:{account}", Ct);
        Assert.Equal(rows.Count, rows.Select(r => r.Node).Distinct().Count());
        Assert.Equal(rows.Count, rows.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task After_a_merge_with_one_account_no_note_is_written_twice_and_the_own_words_stay()
    {
        var w = await TwoUsersAsync(1, 1);
        var before = World.Files(w.Cloud);
        Assert.Equal(["My link", "Squirrel", "Squirrel (2)", "Their link", "rust", "rust (2)"], w.Names());
        Dump("Before the merge", w);

        await w.MergeAsync();
        await w.RunAsync();

        Dump("After the merge and a run", w);
        Assert.Equal(before.Keys.Order(), World.Files(w.Cloud).Keys.Order());
        KeptOwnWords(before, w.Cloud);
        await NoSecondNoteForANodeAsync(w, 1);
        Assert.Contains("> Squirrel no longer has this topic.", w.Text("rust (2)"));
        Assert.Contains("> Squirrel no longer has this start page.", w.Text("Squirrel (2)"));
        Assert.Contains("[[Their link]]", w.Text("Squirrel"));
        Assert.Contains("[[Their link]]", w.Text("rust"));
        Assert.Contains("[[rust]]", w.Text("Their link"));
        var writes = w.Writes;
        await w.RunAsync();
        Assert.Equal(writes, w.Writes);
    }

    [Fact]
    public async Task After_a_merge_a_second_note_without_own_words_is_deleted()
    {
        var w = new World();
        await w.ItemAsync("a", "My link", minute: 1);
        await w.ItemAsync("b", "Their link", Other, minute: 2);
        await w.TopicAsync("a", "rust", Me);
        await w.TopicAsync("b", "rust", Other);
        await w.SignInAsync(Me, 1, w.Cloud);
        await w.RunAsync(Me);
        await w.SignInAsync(Other, 1, w.Cloud);
        await w.RunAsync(Other);

        await w.MergeAsync();
        await w.RunAsync();

        Assert.Equal(["My link", "Squirrel", "Their link", "rust"], w.Names());
    }

    [Fact]
    public async Task After_a_merge_with_two_accounts_the_other_list_waits_and_no_note_of_it_is_written_twice()
    {
        var cloud = new World();
        var w = await TwoUsersAsync(1, 2, cloud.OtherCloud, cloud);
        var mine = World.Files(w.Cloud);
        var theirs = World.Files(w.OtherCloud);

        await w.MergeAsync();
        await w.RunAsync();

        KeptOwnWords(mine, w.Cloud);
        Assert.Equal(theirs, World.Files(w.OtherCloud));
        Assert.Equal(["My link", "Squirrel", "Their link", "rust"], w.Names());
        await NoSecondNoteForANodeAsync(w, 1);

        await w.SignInAsync(Me, 2, w.OtherCloud);
        await w.RunAsync();

        KeptOwnWords(theirs, w.OtherCloud);
        Assert.Equal(["My link", "Squirrel", "Their link", "rust"], w.Names(w.OtherCloud));
        Assert.All(theirs.Keys, id => Assert.Contains(w.OtherCloud.Entries, e => e.Id == id));
        await NoSecondNoteForANodeAsync(w, 2);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(null, 1)]
    public async Task After_a_merge_with_one_connected_user_the_notes_go_on(int? mine, int? theirs)
    {
        var w = await TwoUsersAsync(mine, theirs);
        var before = World.Files(w.Cloud);

        await w.MergeAsync();
        await w.RunAsync();

        KeptOwnWords(before, w.Cloud);
        Assert.Equal(["My link", "Squirrel", "Their link", "rust"], w.Names());
        Assert.All(before.Keys, id => Assert.Contains(w.Cloud.Entries, e => e.Id == id));
        await NoSecondNoteForANodeAsync(w, 1);
    }

    /// <summary>The user that stays has a note "Same" whose file is deleted, so the other user writes a file with that name.</summary>
    private static async Task<World> SameNameAsync(bool answerLost = false)
    {
        var w = new World();
        await w.ItemAsync("a", "Same", minute: 1);
        await w.SignInAsync(Me, 1, w.Cloud);
        await w.RunAsync(Me);
        w.Cloud.Remove(w.File("Same")!.Id);
        await w.ItemAsync("c", "Another", minute: 2);
        await w.RunAsync(Me);
        await w.ItemAsync("b", "Same", Other, minute: 3);
        await w.SignInAsync(Other, 1, w.Cloud);
        if (answerLost)
        {
            w.Cloud.Lost = call => Is(call, HttpMethod.Put, "Same.md") ? throw new Stopped() : false;
            await Assert.ThrowsAsync<Stopped>(() => w.RunAsync(Other));
        }
        else
        {
            await w.RunAsync(Other);
        }

        w.Cloud.Lost = null;
        w.Write("Same");
        return w;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_note_with_a_name_of_another_note_is_renamed_with_its_next_write(bool answerLost, bool gone)
    {
        var w = await SameNameAsync(answerLost);
        var file = w.File("Same")!.Id;
        var count = w.Names().Length;

        await w.MergeAsync();
        if (gone)
        {
            await w.DeleteItemAsync("b");
        }

        await w.RunAsync();
        await w.RunAsync();

        Assert.Null(w.File("Same"));
        Assert.Equal(file, w.File("Same (2)")!.Id);
        Assert.Contains(Below, w.Text("Same (2)"));
        Assert.Equal(gone, w.Text("Same (2)").Contains("Squirrel no longer has this link."));
        var row = await w.RowAsync("Same (2)");
        Assert.Equal((file, null, null), (row.ItemId, row.FileName, row.Sending));
        Assert.True(w.Names().Length <= count);
        await NoSecondNoteForANodeAsync(w, 1);
    }

    [Fact]
    public async Task A_new_name_that_a_file_of_the_user_has_gives_the_next_number()
    {
        var w = await SameNameAsync();
        var file = w.File("Same")!;
        await w.MergeAsync();
        w.Cloud.Add("Same (2).md", "not of Squirrel\n", file.ParentId);

        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Equal(file.Id, w.File("Same (3)")!.Id);
        Assert.Equal("not of Squirrel\n", w.Text("Same (2)"));
    }

    [Fact]
    public async Task A_merge_during_a_run_stops_it_and_the_next_run_writes_each_note_once()
    {
        var w = await TwoUsersAsync(null, 1);
        await w.SignInAsync(Me, 1, w.Cloud);
        var before = World.Files(w.Cloud);
        await w.ItemAsync("c", "Newer", minute: 3);
        var writes = w.Writes;
        w.Cloud.Lost = call =>
        {
            if (call.Method == HttpMethod.Put)
            {
                w.Cloud.Lost = null;
                w.MergeAsync().Wait();
            }

            return false;
        };

        await w.RunAsync();

        Assert.Equal(writes + 1, w.Writes);
        await w.RunAsync();
        KeptOwnWords(before, w.Cloud);
        await NoSecondNoteForANodeAsync(w, 1);
    }

    [Theory]
    [InlineData(VaultNoteStates.Yours)]
    [InlineData(VaultNoteStates.Gone)]
    public async Task A_note_that_is_not_synced_at_a_merge_is_renamed_too(string state)
    {
        var w = await SameNameAsync();
        var file = w.File("Same")!.Id;
        if (state == VaultNoteStates.Yours)
        {
            w.Cloud.Edit(file, "Only mine.\n");
            await w.Captures.UpdateAsync(new OwnerScope(Other, false), "b", i => i with { Note = "changed" }, Ct);
        }
        else
        {
            await w.Captures.DeleteAsync(new OwnerScope(Other, false), "b", Ct);
        }

        await w.RunAsync(Other);
        Assert.Equal(state, (await w.Vault.ListNotesAsync(Other, "tenant:1", Ct)).Single(r => r.ItemId == file).State);
        var text = w.Text("Same");

        await w.MergeAsync();
        await w.NoteAsync("a", "write it again");
        await w.RunAsync();
        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Equal(file, w.File("Same (2)")!.Id);
        Assert.Equal(text, w.Text("Same (2)"));
        Assert.Contains("> write it again", w.Text("Same"));
        var row = await w.RowAsync("Same (2)");
        Assert.Equal((state, (string?)null), (row.State, row.FileName));
    }

    [Fact]
    public async Task A_deleted_note_that_names_a_joined_topic_stays_deleted_after_a_merge()
    {
        var w = await TwoUsersAsync(1, 1);
        w.Cloud.Remove(w.File("Their link")!.Id);

        await w.MergeAsync();
        await w.RunAsync();
        await w.RunAsync();

        Assert.Null(w.File("Their link"));
        await w.Captures.UpdateAsync(new OwnerScope(Me, false), "b", i => i with { Note = "my own change" }, Ct);
        await w.RunAsync();
        Assert.Contains("> my own change", w.Text("Their link"));
    }

    [Fact]
    public async Task A_note_that_is_deleted_after_a_merge_stays_deleted_when_only_a_name_in_it_changes()
    {
        var w = new World();
        await w.ItemAsync("b", "Their link", Other);
        await w.TopicAsync("b", "rust", Other);
        await w.SignInAsync(Other, 1, w.Cloud);
        await w.RunAsync(Other);
        await w.Knowledge.CreateTopicAsync(new KnowledgeOwner(Me.Provider, Me.UserId), "rust", "topic", "active", null, null, Ct);

        await w.MergeAsync();
        await w.RunAsync();
        w.Cloud.Remove(w.File("Their link")!.Id);
        var topic = w.Cloud.Entries.FindIndex(e => e.Name == "rust.md");
        w.Cloud.Entries[topic] = w.Cloud.Entries[topic] with { Name = "Rust lang.md" };
        await w.ItemAsync("c", "Newer", minute: 3);
        await w.RunAsync();
        await w.RunAsync();

        Assert.NotNull(w.File("Newer"));
        Assert.Null(w.File("Their link"));
    }

    [Fact]
    public async Task A_new_sign_in_during_a_run_stores_no_pending_note_of_the_old_one()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "One");
        w.Cloud.Lost = call =>
        {
            if (call.Method == HttpMethod.Post && call.Address.AbsolutePath.EndsWith("/children", StringComparison.Ordinal))
            {
                w.Cloud.Lost = null;
                w.Clock.Now += TimeSpan.FromSeconds(1);
                w.SignInAsync(Me, int.Parse(Me.UserId), w.Cloud).Wait();
            }

            return false;
        };

        await w.RunAsync();

        Assert.Null(w.Cloud.Lost);
        Assert.Empty(await w.Vault.ListNotesAsync(Me, $"tenant:{Me.UserId}", Ct));
        Assert.Equal(0, w.Writes);
    }

    public enum UserDoes { Renames, RemovesLine, MovesOut, Deletes }

    private sealed class Stopped : Exception;

    private static bool Is(FakeMicrosoft.Call call, HttpMethod method, string file) =>
        call.Method == method && Uri.UnescapeDataString(call.Address.AbsolutePath).Contains($"/{file}", StringComparison.Ordinal);

    private static async Task StopAtAsync(World w, Func<FakeMicrosoft.Call, bool> at, bool arrives = true)
    {
        if (arrives)
        {
            w.Cloud.Lost = call => at(call) ? throw new Stopped() : false;
        }
        else
        {
            w.Cloud.Instead = call => at(call) ? throw new Stopped() : null;
        }

        await Assert.ThrowsAsync<Stopped>(() => w.RunAsync());
        w.Cloud.Lost = null;
        w.Cloud.Instead = null;
    }

    private static void Rename(World w, string name, string to)
    {
        var file = w.File(name)!;
        w.Cloud.Entries[w.Cloud.Entries.IndexOf(file)] = file with { Name = $"{to}.md", ETag = file.ETag + "r", Modified = w.Clock.Now };
    }

    private static void RemoveLine(World w, string name) =>
        w.Cloud.Edit(w.File(name)!.Id, w.Text(name).Replace(VaultNote.Line, "") + "Only mine.\n");

    private static void Do(World w, UserDoes does, string name)
    {
        switch (does)
        {
            case UserDoes.Renames:
                Rename(w, name, "Renamed");
                break;
            case UserDoes.RemovesLine:
                RemoveLine(w, name);
                break;
            case UserDoes.MovesOut:
                w.Cloud.MoveOut(w.File(name)!.Id);
                break;
            default:
                w.Cloud.Remove(w.File(name)!.Id);
                break;
        }
    }

    private static string FileWith(World w, string id) =>
        Assert.Single(w.Cloud.Entries, e => !e.IsFolder && Encoding.UTF8.GetString(e.Content).Contains($"squirrel_id: \"{id}\"")).Name[..^3];

    private static async Task<WrittenVaultNote> LinkRowAsync(World w, string id) =>
        (await w.Vault.ListNotesAsync(Me, "tenant:1", Ct)).Single(r => r.Node == new VaultNode(VaultNodes.Link, id));

    [Theory]
    [InlineData(UserDoes.Renames)]
    [InlineData(UserDoes.RemovesLine)]
    [InlineData(UserDoes.MovesOut)]
    [InlineData(UserDoes.Deletes)]
    public async Task A_new_note_without_a_confirmed_write_is_found_after_what_the_user_does(UserDoes does)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await StopAtAsync(w, call => Is(call, HttpMethod.Put, "A link.md"));
        Do(w, does, "A link");
        var left = World.Files(w.Cloud);

        var connection = await w.RunAsync();
        connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        var name = does == UserDoes.Renames ? "Renamed" : "A link";
        Assert.Equal(name, FileWith(w, "a"));
        var row = await LinkRowAsync(w, "a");
        Assert.Equal((w.File(name)!.Id, name, (VaultHashes?)null), (row.ItemId, row.Name, row.Sending));
        Assert.Equal(does == UserDoes.RemovesLine ? VaultNoteStates.Yours : VaultNoteStates.Synced, row.State);
        Assert.Contains($"[[{name}]]", w.Text("Squirrel"));
        if (does == UserDoes.RemovesLine)
        {
            Assert.Equal(left[row.ItemId!], w.Text(name));
        }

        Dump($"A new note without a confirmed write, the user {does}", w);
    }

    [Theory]
    [InlineData(UserDoes.Renames)]
    [InlineData(UserDoes.RemovesLine)]
    [InlineData(UserDoes.MovesOut)]
    [InlineData(UserDoes.Deletes)]
    public async Task A_present_note_without_a_confirmed_write_follows_what_the_user_does(UserDoes does)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await w.RunAsync();
        await w.NoteAsync("a", "second");
        await StopAtAsync(w, call => call.IfMatch is not null && call.Method == HttpMethod.Put);
        Do(w, does, "A link");

        var connection = await w.RunAsync();
        connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Null((await LinkRowAsync(w, "a")).Sending);
        var files = w.Cloud.Entries.Count(e => !e.IsFolder && Encoding.UTF8.GetString(e.Content).Contains("squirrel_id: \"a\""));
        Assert.Equal(does is UserDoes.MovesOut or UserDoes.Deletes ? 0 : 1, files);
        Dump($"A present note without a confirmed write, the user {does}", w);

        await w.NoteAsync("a", "third");
        await w.RunAsync();

        Assert.Equal(does != UserDoes.RemovesLine, w.Cloud.Entries.Any(e => Encoding.UTF8.GetString(e.Content).Contains("> third")));
    }

    [Theory]
    [InlineData("A learning", false)]
    [InlineData("A learning", true)]
    [InlineData("rust", false)]
    [InlineData("rust", true)]
    [InlineData("Ada", false)]
    [InlineData("Ada", true)]
    [InlineData("Squirrel", false)]
    [InlineData("Squirrel", true)]
    public async Task A_pending_new_note_of_each_kind_is_found_by_what_it_is(string name, bool removesLine)
    {
        var w = await WorldAsync();
        var owner = new KnowledgeOwner(Me.Provider, Me.UserId);
        await w.ItemAsync("a", "One");
        await w.ItemAsync("b", "Two", minute: 1);
        await w.LearnAsync("a", "A learning");
        await w.TopicAsync("a", "rust", Me);
        var entity = await w.Knowledge.UpsertEntityAsync(owner, "person", "Ada", [], Ct);
        await w.Knowledge.AddLinkAsync(owner, new KnowledgeLink("item-entity", "a", entity.Id, "model", "a"), Ct);
        await w.Knowledge.AddLinkAsync(owner, new KnowledgeLink("item-entity", "b", entity.Id, "model", "b"), Ct);
        await StopAtAsync(w, call => Is(call, HttpMethod.Put, $"{name}.md"));
        var id = w.File(name)!.Id;
        if (removesLine)
        {
            RemoveLine(w, name);
        }

        Rename(w, name, "Renamed");
        var count = w.Names().Length;
        await w.RunAsync();
        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Equal(id, w.File("Renamed")!.Id);
        Assert.Null(w.File(name));
        Assert.Equal(id, (await w.RowAsync("Renamed")).ItemId);
        Assert.Equal(6, w.Names().Length);
        Assert.True(count <= 6);
    }

    [Fact]
    public async Task A_pending_start_page_is_not_the_start_page_of_another_user()
    {
        var w = new World();
        await w.ItemAsync("a", "Mine");
        await w.ItemAsync("b", "Theirs", Other, minute: 1);
        await w.SignInAsync(Me, 1, w.Cloud);
        await w.RunAsync(Me);
        var mine = w.Text("Squirrel");
        await w.SignInAsync(Other, 1, w.Cloud);
        w.Cloud.Instead = call => Is(call, HttpMethod.Put, "Squirrel (2).md") ? throw new Stopped() : null;
        await Assert.ThrowsAsync<Stopped>(() => w.RunAsync(Other));
        w.Cloud.Instead = null;

        await w.RunAsync(Other);

        Assert.Equal(mine, w.Text("Squirrel"));
        Assert.Contains("[[Theirs]]", w.Text("Squirrel (2)"));
    }

    [Fact]
    public async Task A_pending_new_note_takes_the_next_number_when_another_file_has_its_name()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await StopAtAsync(w, call => Is(call, HttpMethod.Put, "A link.md"), arrives: false);
        w.Cloud.Add("A link.md", "not of Squirrel\n", w.Cloud.Entries.Single(e => e.IsFolder && e.Name == "Links").Id);

        await w.RunAsync();

        Assert.Equal("not of Squirrel\n", w.Text("A link"));
        Assert.Equal("A link (2)", FileWith(w, "a"));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public async Task At_most_50_unknown_files_are_read_in_a_run_newest_first(bool deleted, int foundInRun)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        for (var i = 0; i < 60; i++)
        {
            w.Cloud.Add($"Own {i:00}.md", "mine\n");
        }

        await StopAtAsync(w, call => Is(call, HttpMethod.Put, "A link.md"));
        w.Clock.Now += TimeSpan.FromMinutes(1);
        Do(w, deleted ? UserDoes.Deletes : UserDoes.Renames, "A link");
        if (foundInRun == 2 && !deleted)
        {
            w.Clock.Now += TimeSpan.FromMinutes(1);
            foreach (var own in w.Cloud.Entries.Where(e => e.Name.StartsWith("Own ", StringComparison.Ordinal)).ToList())
            {
                w.Cloud.Edit(own.Id, "mine, changed\n");
            }
        }

        var before = w.Cloud.Calls.Count;
        var connection = await w.RunAsync();

        var reads = w.Cloud.Calls.Skip(before).Count(c => c.Address.Host == FakeMicrosoft.DownloadHost);
        Assert.InRange(reads, 1, VaultSyncJob.MaxUnknownReads + 1);
        Assert.Equal(foundInRun == 1 ? 0 : 1, connection.Waiting);
        Assert.Equal(foundInRun == 1, (await LinkRowAsync(w, "a")).ItemId is not null);

        connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Equal(deleted ? "A link" : "Renamed", FileWith(w, "a"));
        Assert.Null((await LinkRowAsync(w, "a")).Searched);
    }

    [Theory]
    [InlineData("new", 0)]
    [InlineData("new", VaultSyncJob.MaxAsks - 1)]
    [InlineData("new", VaultSyncJob.MaxAsks)]
    [InlineData("replace", 0)]
    [InlineData("replace", VaultSyncJob.MaxAsks - 1)]
    [InlineData("replace", VaultSyncJob.MaxAsks)]
    [InlineData("delete", 0)]
    [InlineData("delete", VaultSyncJob.MaxAsks - 1)]
    [InlineData("delete", VaultSyncJob.MaxAsks)]
    public async Task The_run_asks_at_once_when_the_answer_of_a_write_is_lost(string write, int failingAsks)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        if (write != "new")
        {
            await w.RunAsync();
        }

        if (write == "replace")
        {
            await w.NoteAsync("a", "second");
        }
        else if (write == "delete")
        {
            await w.DeleteItemAsync("a");
        }

        var lost = false;
        var asks = 0;
        w.Cloud.Lost = call =>
        {
            var upload = write switch
            {
                "new" => Is(call, HttpMethod.Put, "A link.md"),
                "replace" => call.Method == HttpMethod.Put && call.IfMatch is not null && !lost,
                _ => call.Method == HttpMethod.Delete,
            };
            lost |= upload;
            return upload;
        };
        w.Cloud.Instead = call => lost && call.Method == HttpMethod.Get && asks < failingAsks && ++asks > 0
            ? FakeMicrosoft.Error(System.Net.HttpStatusCode.InternalServerError, "x")
            : null;

        var connection = await w.RunAsync();

        Assert.True(lost);
        Assert.Equal(failingAsks, asks);
        var confirmed = failingAsks < VaultSyncJob.MaxAsks;
        Assert.Equal(confirmed ? null : VaultTrouble.OutOfReach, connection.Trouble);
        var row = (await w.Vault.ListNotesAsync(Me, "tenant:1", Ct)).SingleOrDefault(r => r.Node == new VaultNode(VaultNodes.Link, "a"));
        if (write == "delete")
        {
            Assert.Equal(confirmed ? null : VaultNoteStates.Deleting, row?.State);
        }
        else
        {
            Assert.Equal(confirmed, row!.Sending is null);
        }
    }

    [Fact]
    public async Task A_found_note_without_the_line_whose_node_is_gone_stays_deleted_after_the_node_comes_back()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await StopAtAsync(w, call => Is(call, HttpMethod.Put, "A link.md"));
        RemoveLine(w, "A link");
        await w.DeleteItemAsync("a");
        await w.RunAsync();
        w.Cloud.Remove(w.File("A link")!.Id);

        await w.ItemAsync("a", "A link");
        await w.RunAsync();

        Assert.Null(w.File("A link"));
    }

    private static async Task<World> OneNoteAsync()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await w.RunAsync();
        return w;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_note_that_moves_out_between_the_list_and_the_read_is_left_alone(bool gone)
    {
        var w = await OneNoteAsync();
        if (gone)
        {
            await w.DeleteItemAsync("a");
        }
        else
        {
            await w.NoteAsync("a", "second");
        }

        var file = w.File("A link")!;
        w.Cloud.Instead = call =>
        {
            if (call.Method == HttpMethod.Get && Uri.UnescapeDataString(call.Address.AbsolutePath).EndsWith($"/items/{file.Id}", StringComparison.Ordinal))
            {
                var at = w.Cloud.Entries.FindIndex(e => e.Id == file.Id);
                w.Cloud.Entries[at] = w.Cloud.Entries[at] with { ParentId = "elsewhere" };
            }

            return null;
        };

        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        var left = w.Cloud.Entries.Single(e => e.Id == file.Id);
        Assert.Equal(("elsewhere", file.ETag), (left.ParentId, left.ETag));
        var row = await LinkRowAsync(w, "a");
        Assert.Equal((gone, gone), (row.NotThere, row.ItemId == file.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_note_that_the_user_deleted_stays_deleted_when_its_node_goes_and_comes_back(bool seenBefore)
    {
        var w = await OneNoteAsync();
        w.Cloud.Remove(w.File("A link")!.Id);
        if (seenBefore)
        {
            await w.ItemAsync("b", "Another", minute: 1);
            await w.RunAsync();
        }

        await w.DeleteItemAsync("a");
        await w.RunAsync();
        var requests = w.Cloud.Calls.Count;
        var connection = await w.RunAsync();

        Assert.Equal(requests, w.Cloud.Calls.Count);
        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.True((await LinkRowAsync(w, "a")).NotThere);

        await w.ItemAsync("a", "A link");
        await w.RunAsync();

        Assert.Null(w.File("A link"));
        Dump("A deleted note whose node came back", w);
        await w.NoteAsync("a", "changed");
        await w.RunAsync();
        Assert.Contains("> changed", w.Text("A link"));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    public async Task A_delete_without_an_answer_is_finished_by_the_next_run(bool arrives, bool nodeReturns, bool userWrites)
    {
        var w = await OneNoteAsync();
        var id = w.File("A link")!.Id;
        await w.DeleteItemAsync("a");
        await StopAtAsync(w, call => call.Method == HttpMethod.Delete, arrives);
        Assert.Equal(VaultNoteStates.Deleting, (await LinkRowAsync(w, "a")).State);
        if (userWrites)
        {
            w.Write("A link");
        }

        if (nodeReturns)
        {
            await w.ItemAsync("a", "A link");
        }

        var connection = await w.RunAsync();
        connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        var row = (await w.Vault.ListNotesAsync(Me, "tenant:1", Ct)).SingleOrDefault(r => r.Node == new VaultNode(VaultNodes.Link, "a"));
        if (nodeReturns)
        {
            Assert.Equal((VaultNoteStates.Synced, false), (row!.State, row.NotThere));
            Assert.Equal(arrives, id != w.File("A link")!.Id);
        }
        else if (userWrites)
        {
            Assert.Equal(VaultNoteStates.Gone, row!.State);
            Assert.Contains("Squirrel no longer has this link.", w.Text("A link"));
        }
        else
        {
            Assert.Null(row);
            Assert.Null(w.File("A link"));
        }

        Dump($"A delete without an answer: arrives {arrives}, node returns {nodeReturns}, user writes {userWrites}", w);
    }

    [Fact]
    public async Task A_delete_that_OneDrive_refuses_waits_no_more()
    {
        var w = await OneNoteAsync();
        await w.DeleteItemAsync("a");
        w.Cloud.Instead = call => call.Method == HttpMethod.Delete
            ? FakeMicrosoft.Error(System.Net.HttpStatusCode.PreconditionFailed, "resourceModified")
            : null;

        await w.RunAsync();

        Assert.Equal(VaultNoteStates.Synced, (await LinkRowAsync(w, "a")).State);
    }

    private static string NewFolder(World w, string id, string parentId = FakeMicrosoft.Root)
    {
        w.Cloud.Entries.Add(new FakeMicrosoft.Entry(id, id, $"\"{id}\"", [], parentId, true));
        return id;
    }

    private static void Move(World w, string id, string parentId)
    {
        var at = w.Cloud.Entries.FindIndex(e => e.Id == id);
        w.Cloud.Entries[at] = w.Cloud.Entries[at] with { ParentId = parentId };
    }

    private static bool Asks(FakeMicrosoft.Call call, string id) =>
        call.Method == HttpMethod.Get && Uri.UnescapeDataString(call.Address.AbsolutePath).EndsWith($"/items/{id}", StringComparison.Ordinal);

    private static void MoveIntoNewFolderAtTheRead(World w, string id, int depth)
    {
        var moved = false;
        w.Cloud.Instead = call =>
        {
            if (!moved && Asks(call, id))
            {
                moved = true;
                var folder = FakeMicrosoft.Root;
                for (var i = 0; i < depth; i++)
                {
                    folder = NewFolder(w, $"new!{i}", folder);
                }

                Move(w, id, folder);
            }

            return null;
        };
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task A_note_that_moves_into_a_new_folder_during_a_run_is_still_the_note(bool gone, int depth)
    {
        var w = await OneNoteAsync();
        if (gone)
        {
            await w.DeleteItemAsync("a");
        }
        else
        {
            await w.NoteAsync("a", "second");
        }

        var id = w.File("A link")!.Id;
        MoveIntoNewFolderAtTheRead(w, id, depth);

        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        var row = (await w.Vault.ListNotesAsync(Me, "tenant:1", Ct)).SingleOrDefault(r => r.Node == new VaultNode(VaultNodes.Link, "a"));
        if (gone)
        {
            Assert.Null(row);
            Assert.Null(w.File("A link"));
        }
        else
        {
            Assert.Equal((id, false), (row!.ItemId, row.NotThere));
            Assert.Equal(id, w.File("A link")!.Id);
            Assert.Contains("> second", w.Text("A link"));
        }
    }

    [Fact]
    public async Task A_lost_delete_of_a_note_in_a_new_folder_is_not_taken_as_done()
    {
        var w = await OneNoteAsync();
        await w.DeleteItemAsync("a");
        var id = w.File("A link")!.Id;
        w.Cloud.Instead = call =>
        {
            if (call.Method != HttpMethod.Delete)
            {
                return null;
            }

            Move(w, id, NewFolder(w, "new!0"));
            return FakeMicrosoft.Error(System.Net.HttpStatusCode.InternalServerError, "x");
        };

        var connection = await w.RunAsync();

        Assert.Equal(VaultTrouble.OutOfReach, connection.Trouble);
        Assert.Equal(VaultNoteStates.Deleting, (await LinkRowAsync(w, "a")).State);
    }

    [Fact]
    public async Task A_note_whose_new_folder_cannot_be_read_is_not_taken_as_moved_out()
    {
        var w = await OneNoteAsync();
        await w.NoteAsync("a", "second");
        var id = w.File("A link")!.Id;
        MoveIntoNewFolderAtTheRead(w, id, 1);
        var move = w.Cloud.Instead!;
        w.Cloud.Instead = call => Asks(call, "new!0")
            ? FakeMicrosoft.Error(System.Net.HttpStatusCode.InternalServerError, "x")
            : move(call);

        var connection = await w.RunAsync();

        Assert.Equal((VaultTrouble.OutOfReach, 1), (connection.Trouble, connection.Waiting));
        var row = await LinkRowAsync(w, "a");
        Assert.Equal((id, false), (row.ItemId, row.NotThere));
        Assert.Single(w.Cloud.Entries, e => !e.IsFolder && e.Name == "A link.md");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_pending_note_waits_while_its_file_cannot_be_read(int others)
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        for (var i = 0; i < others; i++)
        {
            w.Cloud.Add($"Own {i}.md", "mine\n");
        }

        await StopAtAsync(w, call => Is(call, HttpMethod.Put, "A link.md"));
        var id = w.File("A link")!.Id;
        w.Cloud.Instead = call => call.Address.Host == FakeMicrosoft.DownloadHost
            ? FakeMicrosoft.Error(System.Net.HttpStatusCode.InternalServerError, "x")
            : null;
        var before = w.Cloud.Calls.Count;

        var connection = await w.RunAsync();

        Assert.Equal((VaultTrouble.OutOfReach, 1), (connection.Trouble, connection.Waiting));
        Assert.Equal(Math.Min(others + 1, VaultSyncJob.MaxFailuresInARow),
            w.Cloud.Calls.Skip(before).Count(c => c.Address.Host == FakeMicrosoft.DownloadHost));
        Assert.Equal(id, w.File("A link")!.Id);
        Assert.Null(w.File("A link (2)"));
        Assert.Null((await LinkRowAsync(w, "a")).ItemId);

        w.Cloud.Instead = null;
        connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        Assert.Equal(id, (await LinkRowAsync(w, "a")).ItemId);
        Assert.Null(w.File("A link (2)"));
    }

    [Fact]
    public async Task A_pending_note_whose_unknown_file_goes_before_the_read_is_written_again()
    {
        var w = await WorldAsync();
        await w.ItemAsync("a", "A link");
        await StopAtAsync(w, call => Is(call, HttpMethod.Put, "A link.md"));
        var id = w.File("A link")!.Id;
        w.Cloud.Instead = call =>
        {
            if (Uri.UnescapeDataString(call.Address.AbsolutePath).EndsWith($"/items/{id}/content", StringComparison.Ordinal))
            {
                w.Cloud.Remove(id);
            }

            return null;
        };

        var connection = await w.RunAsync();

        Assert.Equal((null, 0), (connection.Trouble, connection.Waiting));
        var row = await LinkRowAsync(w, "a");
        Assert.NotNull(row.ItemId);
        Assert.NotEqual(id, row.ItemId);
        Assert.Equal(row.Name, FileWith(w, "a"));
    }

    [Fact]
    public async Task A_delete_that_waits_waits_no_more_when_the_user_wrote_in_the_note()
    {
        var w = await OneNoteAsync();
        await w.DeleteItemAsync("a");
        await StopAtAsync(w, call => call.Method == HttpMethod.Delete, arrives: false);
        w.Write("A link");
        await StopAtAsync(w, call => call.Method == HttpMethod.Put && call.IfMatch is not null, arrives: false);
        Assert.Equal(VaultNoteStates.Synced, (await LinkRowAsync(w, "a")).State);
        w.Cloud.Remove(w.File("A link")!.Id);
        await w.RunAsync();

        await w.ItemAsync("a", "A link");
        await w.RunAsync();

        Assert.Null(w.File("A link"));
    }

    [Fact]
    public async Task A_note_that_goes_after_a_refused_delete_that_waited_stays_deleted()
    {
        var w = await OneNoteAsync();
        await w.DeleteItemAsync("a");
        await StopAtAsync(w, call => call.Method == HttpMethod.Delete, arrives: false);
        var id = w.File("A link")!.Id;
        w.Cloud.Instead = call =>
        {
            if (call.Method != HttpMethod.Delete)
            {
                return null;
            }

            w.Cloud.Remove(id);
            return FakeMicrosoft.Error(System.Net.HttpStatusCode.PreconditionFailed, "resourceModified");
        };

        await w.RunAsync();

        var row = await LinkRowAsync(w, "a");
        Assert.Equal((true, VaultNoteStates.Synced), (row.NotThere, row.State));
    }

    private static async Task OldFormatAsync(World w, string id)
    {
        var row = await LinkRowAsync(w, id);
        var old = row with { Format = 0, Written = row.Written! with { Content = "old" } };
        Assert.True(await w.Vault.ChangeNotesAsync(Me, "tenant:1", (await w.Vault.GetConnectionAsync(Me, Ct))!.SavedAt, [], [old], Ct));
    }

    [Theory]
    [InlineData(UserDoes.RemovesLine, false)]
    [InlineData(UserDoes.RemovesLine, true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(UserDoes.Deletes, false)]
    public async Task A_note_keeps_its_format_version_while_its_node_is_gone_and_stays_deleted(UserDoes? does, bool releaseAfter)
    {
        var w = await OneNoteAsync();
        if (does is { } act)
        {
            Do(w, act, "A link");
        }
        else
        {
            w.Write("A link");
        }

        await w.DeleteItemAsync("a");
        if (releaseAfter)
        {
            await w.RunAsync();
        }

        await OldFormatAsync(w, "a");
        await w.RunAsync();

        Assert.Equal(0, (await LinkRowAsync(w, "a")).Format);
        if (does != UserDoes.Deletes)
        {
            w.Cloud.Remove(w.File("A link")!.Id);
        }

        await w.ItemAsync("a", "A link");
        await w.RunAsync();
        await w.RunAsync();

        Assert.Equal(["Squirrel"], w.Names());
        var row = await LinkRowAsync(w, "a");
        Assert.Equal((true, VaultWriter.FormatVersion), (row.NotThere, row.Format));
        Dump($"A deleted note after a new format version: {does}, release after {releaseAfter}", w);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_note_of_a_gone_node_keeps_format_0_after_a_merge_and_stays_deleted(bool removesLine)
    {
        var w = new World();
        await w.ItemAsync("b", "Their link", Other);
        await w.SignInAsync(Other, 1, w.Cloud);
        await w.RunAsync(Other);
        if (removesLine)
        {
            RemoveLine(w, "Their link");
        }
        else
        {
            w.Write("Their link");
        }

        await w.Captures.DeleteAsync(new OwnerScope(Other, false), "b", Ct);
        await w.RunAsync(Other);

        await w.MergeAsync();
        await w.RunAsync();

        Assert.Equal(0, (await LinkRowAsync(w, "b")).Format);
        w.Cloud.Remove(w.File("Their link")!.Id);
        await w.ItemAsync("b", "Their link", note: "came back");
        await w.RunAsync();
        await w.RunAsync();

        Assert.Null(w.File("Their link"));
        Dump($"A deleted note after a merge: removes line {removesLine}", w);
    }

    public enum RenameAt { TheList, TheRead, TheRename }

    [Theory]
    [InlineData(RenameAt.TheList, VaultNoteStates.Synced)]
    [InlineData(RenameAt.TheRead, VaultNoteStates.Synced)]
    [InlineData(RenameAt.TheRename, VaultNoteStates.Synced)]
    [InlineData(RenameAt.TheRead, VaultNoteStates.Yours)]
    [InlineData(RenameAt.TheRename, VaultNoteStates.Yours)]
    [InlineData(RenameAt.TheRead, VaultNoteStates.Gone)]
    [InlineData(RenameAt.TheRename, VaultNoteStates.Gone)]
    public async Task A_name_that_the_user_gives_during_a_run_wins_over_a_pending_rename(RenameAt at, string state)
    {
        var w = await SameNameAsync();
        var id = w.File("Same")!.Id;
        await w.MergeAsync();
        if (state == VaultNoteStates.Yours)
        {
            RemoveLine(w, "Same");
            await w.NoteAsync("b", "changed");
        }
        else if (state == VaultNoteStates.Gone)
        {
            await w.DeleteItemAsync("b");
        }

        var listed = false;
        w.Cloud.Instead = call =>
        {
            var file = w.Cloud.Entries.Single(e => e.Id == id);
            var path = Uri.UnescapeDataString(call.Address.AbsolutePath);
            var now = at switch
            {
                RenameAt.TheList => path.EndsWith("/children", StringComparison.Ordinal),
                RenameAt.TheRead => listed && call.Method == HttpMethod.Get && path.EndsWith($"/{id}", StringComparison.Ordinal),
                _ => call.Method == HttpMethod.Patch && path.EndsWith($"/{id}", StringComparison.Ordinal),
            };
            listed |= path.EndsWith("/children", StringComparison.Ordinal);
            if (now && file.Name == "Same.md")
            {
                Rename(w, "Same", "Mine");
            }

            return null;
        };

        await w.RunAsync();
        w.Cloud.Instead = null;
        await w.RunAsync();

        Assert.Equal(id, w.File("Mine")!.Id);
        Assert.Null(w.File("Same (2)"));
        var row = await LinkRowAsync(w, "b");
        Assert.Equal((state, "Mine", (string?)null), (row.State, row.Name, row.FileName));
        Dump($"A rename of the user at {at}, {state}", w);
    }

    [Fact]
    public async Task A_name_of_the_user_that_another_note_has_is_not_stored_and_the_pending_rename_goes()
    {
        var w = await SameNameAsync();
        var id = w.File("Same")!.Id;
        await w.MergeAsync();
        Rename(w, "Same", "Squirrel");

        await w.RunAsync();
        await w.RunAsync();

        Assert.Equal("Squirrel.md", w.Cloud.Entries.Single(e => e.Id == id).Name);
        var row = await LinkRowAsync(w, "b");
        Assert.Equal(("Same (2)", (string?)null), (row.Name, row.FileName));
    }

    private void Dump(string title, World w)
    {
        output.WriteLine($"=== {title} ===");
        foreach (var e in w.Cloud.Entries.Where(e => !e.IsFolder).OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            var folder = w.Cloud.Entries.FirstOrDefault(f => f.Id == e.ParentId)?.Name;
            output.WriteLine($"--- Apps/Squirrel/{(folder is null ? "" : folder + "/")}{e.Name}");
            output.WriteLine(Encoding.UTF8.GetString(e.Content));
        }
    }
}
