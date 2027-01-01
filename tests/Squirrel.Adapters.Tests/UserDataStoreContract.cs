using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared UserDataStore suite (D116, docs/pipeline-contract.md "Delete a user"). Every adapter passes it.</summary>
public abstract class UserDataStoreContract
{
    /// <summary>The stores of one empty deployment.</summary>
    protected abstract Task<UserDataStores> EmptyStoresAsync();

    protected sealed record UserDataStores(IUserDataStore UserData, ICaptureStore Items, IContentStore Content, IStepStore Steps, IKnowledgeStore Knowledge,
        IReadingQueueStore ReadingQueue, IAskStore Asks, IResearchStore Research, IAccessTokenStore Tokens, IVaultStore Vault, IProcessingQueue Queue)
    {
        public ILearningStore? Learnings { get; init; }

        public IExtractStore? Extracts { get; init; }

        public required IUserStore Users { get; init; }

        public required IUserLogins Logins { get; init; }
    }

    /// <summary>Gives the stores of <see cref="EmptyStoresAsync"/> another settings key.</summary>
    protected abstract void ChangeSettingsKey(byte[] key);

    protected static readonly ItemOwner Gone = new("github", "1");

    // The same user id under another provider is another user.
    protected static readonly ItemOwner Stays = new("aad", "1");

    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The ids of what <see cref="FillAsync"/> stored for one user.</summary>
    protected sealed record Filled(string ItemId, string TopicId, string EntityId, string AskId, string RunId, string ResearchId, string MessageId, string QuestionId)
    {
        /// <summary>The queued job ids, in the order of their enqueue.</summary>
        public IReadOnlyList<string> JobIds => [ItemId, AskId, RunId, ResearchId, MessageId, ResearchId, QuestionId, VaultJobId];

        public required string VaultJobId { get; init; }
    }

    /// <summary>Gives the user one row of every kind.</summary>
    protected static async Task<Filled> FillAsync(UserDataStores stores, ItemOwner owner)
    {
        var graph = new KnowledgeOwner(owner.Provider, owner.UserId);
        var id = "item-" + owner.Provider;
        await stores.Items.CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, "Title", null, null, "web", CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", "Summary", [], [], null, "2026-12-01T00:00:00.000Z") { Owner = owner }, Ct);
        Assert.True(await stores.Content.SaveAsync(id, "text", "private text", Ct));
        Assert.True(await stores.Steps.AddAsync(id, new CaptureStep("fetch", "GenericHttpFetch", "1", StepStatus.Done, "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:01.000Z", null, null), Ct));
        Assert.True(await stores.ReadingQueue.AddAsync(owner, id, Ct));

        var topic = (await stores.Knowledge.CreateTopicAsync(graph, "rust", "topic", "active", null, null, Ct))!;
        var entity = await stores.Knowledge.UpsertEntityAsync(graph, "person", "Ada", ["Ada L"], Ct);
        Assert.True(await stores.Knowledge.AddLinkAsync(graph, new KnowledgeLink("item-topic", id, topic.Id, "model", id), Ct));
        Assert.NotNull(await stores.Knowledge.AddClaimAsync(graph, id, "A claim.", null, entity.Id, Ct));
        var (run, _) = await stores.Knowledge.RequestDigestRunAsync(graph, Ct);
        if (stores.Learnings is { } learnings)
        {
            await learnings.ReplaceForItemAsync(graph, id, [new LearningEntry("A learning.", "Why.", null, null, 0)], Ct);
        }

        if (stores.Extracts is { } extracts)
        {
            Assert.True(await extracts.ReplaceAsync(id, "facts", [new ExtractEntry("A fact.", null, null)], 1, Ct));
        }

        var ask = await stores.Asks.CreateAsync(owner, "What do I know?", Ct);
        await stores.Tokens.CreateAsync(new AccessToken("token-" + owner.Provider, owner.Provider, owner.UserId, "cli", "hash-" + owner.Provider,
            Now, Now.AddDays(30)), Ct);

        await stores.Queue.EnqueueAsync(new ProcessingMessage(id, ProcessingReason.Captured), Ct);
        await stores.Queue.EnqueueAsync(new ProcessingMessage(ask.Id, ProcessingReason.Ask, Kind: JobKinds.Ask), Ct);
        await stores.Queue.EnqueueAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest), Ct);
        var research = stores.Research;
        var started = (await research.StartAsync(graph, topic.Id, "What is new?", false, Ct))!;
        var message = (await research.AddMessageAsync(graph, started.Id, "Why?", Ct))!;
        var question = (await research.AddQuestionAsync(graph, started.Id, "Cost?", Ct))!;
        Assert.Equal(LookStart.Started, await research.BeginLookAsync(graph, started.Id, question.Id, 1, Ct));
        await stores.Queue.EnqueueAsync(new ProcessingMessage(started.Id, ProcessingReason.ResearchRun, Kind: JobKinds.ResearchRun), Ct);
        await stores.Queue.EnqueueAsync(new ProcessingMessage(message.Id, ProcessingReason.ResearchChat, Kind: JobKinds.ResearchChat), Ct);
        await stores.Queue.EnqueueAsync(ResearchJobs.Look(started.Id) with { Lane = null }, Ct);
        await stores.Queue.EnqueueAsync(ResearchJobs.LookQuestion(question.Id) with { Lane = null }, Ct);
        Assert.True(await stores.Vault.SignInAsync(owner, "account", "name@example.com", "refresh-token", Now, Ct));
        Assert.True(await stores.Vault.ChangeNotesAsync(owner, "account", Now, [], [VaultStoreContract.Note(new VaultNode(VaultNodes.Link, id), "A note")], Ct));
        var vaultJobId = JobKinds.VaultSyncItemId(owner);
        await stores.Queue.EnqueueAsync(new ProcessingMessage(vaultJobId, ProcessingReason.VaultSync, Kind: JobKinds.VaultSync), Ct);
        return new Filled(id, topic.Id, entity.Id, ask.Id, run.Id, started.Id, message.Id, question.Id) { VaultJobId = vaultJobId };
    }

    private static async Task<List<string>> ClaimAllAsync(IProcessingQueue queue)
    {
        var ids = new List<string>();
        while (await queue.ClaimAsync(TimeSpan.FromMinutes(5), null, Ct) is { } job)
        {
            ids.Add(job.Message.ItemId);
        }

        return ids;
    }

    private static async Task AssertKeptAsync(UserDataStores stores, ItemOwner owner, Filled filled)
    {
        var graph = new KnowledgeOwner(owner.Provider, owner.UserId);
        Assert.NotNull(await stores.Items.GetAsync(filled.ItemId, Ct));
        Assert.Equal("private text", await stores.Content.ReadAsync(filled.ItemId, "text", Ct));
        Assert.Single(await stores.Steps.ListAsync(filled.ItemId, Ct));
        Assert.Equal(1, (await stores.ReadingQueue.ListAsync(owner, new QueueQuery(QueueQuery.Newest, null, null, null, 10), Ct)).UnreadCount);
        Assert.NotNull(await stores.Knowledge.GetTopicAsync(graph, filled.TopicId, Ct));
        Assert.NotNull(await stores.Knowledge.GetEntityAsync(graph, filled.EntityId, Ct));
        Assert.Single(await stores.Knowledge.ListClaimsAsync(graph, filled.ItemId, Ct));
        if (stores.Learnings is { } learnings)
        {
            Assert.Single(await learnings.ListForItemAsync(graph, filled.ItemId, Ct));
        }

        if (stores.Extracts is { } extracts)
        {
            Assert.Single(await extracts.ListAsync(filled.ItemId, Ct));
        }

        Assert.NotEmpty(await stores.Knowledge.NeighboursAsync(graph, KnowledgeModel.Item, filled.ItemId, 1, Ct));
        Assert.NotNull(await stores.Knowledge.GetDigestRunAsync(graph, filled.RunId, Ct));
        Assert.NotNull(await stores.Asks.GetAsync(owner, filled.AskId, Ct));
        Assert.Single(await stores.Tokens.ListAsync(owner.Provider, owner.UserId, Ct));
        Assert.NotNull(await stores.Research.GetAsync(graph, filled.ResearchId, Ct));
        Assert.NotNull(await stores.Research.GetMessageForWorkerAsync(filled.MessageId, Ct));
        Assert.NotNull(await stores.Vault.GetConnectionAsync(owner, Ct));
        Assert.Single(await stores.Vault.ListNotesAsync(owner, "account", Ct));
    }

    [Fact]
    public async Task Everything_of_the_user_is_deleted_and_nothing_of_another_user()
    {
        var stores = await EmptyStoresAsync();
        var gone = await FillAsync(stores, Gone);
        var stays = await FillAsync(stores, Stays);

        await stores.UserData.DeleteAllAsync(Gone, Ct);

        var graph = new KnowledgeOwner(Gone.Provider, Gone.UserId);
        Assert.Null(await stores.Items.GetAsync(gone.ItemId, Ct));
        Assert.Null(await stores.Content.ReadAsync(gone.ItemId, "text", Ct));
        Assert.Empty(await stores.Steps.ListAsync(gone.ItemId, Ct));
        if (stores.Extracts is { } extracts)
        {
            Assert.Empty(await extracts.ListAsync(gone.ItemId, Ct));
        }

        Assert.Equal(0, (await stores.ReadingQueue.ListAsync(Gone, new QueueQuery(QueueQuery.Newest, null, null, null, 10), Ct)).UnreadCount);
        Assert.Empty(await stores.Knowledge.ListTopicsAsync(graph, null, Ct));
        Assert.Null(await stores.Knowledge.GetEntityAsync(graph, gone.EntityId, Ct));
        Assert.Empty(await stores.Knowledge.ListClaimsAsync(graph, gone.ItemId, Ct));
        Assert.Empty(await stores.Knowledge.NeighboursAsync(graph, KnowledgeModel.Item, gone.ItemId, 1, Ct));
        Assert.Null(await stores.Knowledge.GetLatestDigestRunAsync(graph, Ct));
        Assert.Null(await stores.Asks.GetForWorkerAsync(gone.AskId, Ct));
        Assert.Empty(await stores.Tokens.ListAsync(Gone.Provider, Gone.UserId, Ct));
        Assert.Null(await stores.Research.GetForWorkerAsync(gone.ResearchId, Ct));
        Assert.Null(await stores.Research.GetMessageForWorkerAsync(gone.MessageId, Ct));

        Assert.Null(await stores.Vault.GetConnectionAsync(Gone, Ct));
        Assert.Empty(await stores.Vault.ListNotesAsync(Gone, "account", Ct));

        await AssertKeptAsync(stores, Stays, stays);
        Assert.Equal(stays.JobIds, await ClaimAllAsync(stores.Queue));
        Assert.Equal(LookStart.Started, await LookAgainAsync(stores, Gone));
        Assert.Equal(LookStart.LimitReached, await LookAgainAsync(stores, Stays));
    }

    private static async Task<LookStart> LookAgainAsync(UserDataStores stores, ItemOwner owner)
    {
        var graph = new KnowledgeOwner(owner.Provider, owner.UserId);
        var topic = (await stores.Knowledge.CreateTopicAsync(graph, "again", "topic", "active", null, null, Ct))!;
        var research = (await stores.Research.StartAsync(graph, topic.Id, "Again?", false, Ct))!;
        var question = (await stores.Research.AddQuestionAsync(graph, research.Id, "Cost?", Ct))!;
        return await stores.Research.BeginLookAsync(graph, research.Id, question.Id, 1, Ct);
    }

    /// <summary>#650: what a job writes under a hold, also after the delete started, goes with the user.</summary>
    [Fact]
    public async Task A_delete_waits_for_a_hold_on_an_item_and_removes_what_was_written_under_it()
    {
        var stores = await EmptyStoresAsync();
        var gone = await FillAsync(stores, Gone);
        var graph = new KnowledgeOwner(Gone.Provider, Gone.UserId);
        var hold = await stores.Knowledge.HoldItemAsync(gone.ItemId, Ct);
        Assert.NotNull(hold);

        var delete = Task.Run(() => stores.UserData.DeleteAllAsync(Gone, Ct));
        Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(TimeSpan.FromMilliseconds(500))));
        var topic = (await stores.Knowledge.CreateTopicAsync(graph, "late", "topic", "proposed", null, null, Ct))!;
        var entity = await stores.Knowledge.UpsertEntityAsync(graph, "person", "Late", [], Ct);
        Assert.True(await stores.Knowledge.AddLinkAsync(graph, new KnowledgeLink("item-topic", gone.ItemId, topic.Id, "model", gone.ItemId), Ct));
        Assert.NotNull(await stores.Knowledge.AddClaimAsync(graph, gone.ItemId, "A late claim.", null, entity.Id, Ct));
        await hold.DisposeAsync();
        await delete.WaitAsync(TestWait.Hang);

        Assert.Empty(await stores.Knowledge.ListTopicsAsync(graph, null, Ct));
        Assert.Null(await stores.Knowledge.GetEntityAsync(graph, entity.Id, Ct));
        Assert.Empty(await stores.Knowledge.ListClaimsAsync(graph, gone.ItemId, Ct));
        Assert.Empty(await stores.Knowledge.NeighboursAsync(graph, KnowledgeModel.Item, gone.ItemId, 1, Ct));
        Assert.Null(await stores.Knowledge.HoldItemAsync(gone.ItemId, Ct));
    }

    [Fact]
    public async Task A_delete_removes_the_learnings_of_the_user_from_items_without_an_owner()
    {
        var stores = await EmptyStoresAsync();
        if (stores.Learnings is not { } learnings)
        {
            return;
        }

        var graph = new KnowledgeOwner(Gone.Provider, Gone.UserId);
        await stores.Items.CreateIfAbsentAsync(new CaptureItem("free", 2, "https://example.com/free", "Title", null, null, "web", CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", "Summary", [], [], null, "2026-12-01T00:00:00.000Z"), Ct);
        await learnings.ReplaceForItemAsync(graph, "free", [new LearningEntry("A learning.", "Why.", null, null, 0)], Ct);

        await stores.UserData.DeleteAllAsync(Gone, Ct);

        Assert.NotNull(await stores.Items.GetAsync("free", Ct));
        Assert.Empty(await learnings.ListForItemAsync(graph, "free", Ct));
    }

    [Fact]
    public async Task A_delete_of_a_user_without_data_changes_nothing()
    {
        var stores = await EmptyStoresAsync();
        var stays = await FillAsync(stores, Stays);

        await stores.UserData.DeleteAllAsync(Gone, Ct);
        await stores.UserData.DeleteAllAsync(Gone, Ct);

        await AssertKeptAsync(stores, Stays, stays);
        Assert.Equal(stays.JobIds, await ClaimAllAsync(stores.Queue));
    }

    private static readonly ItemOwner Third = new("google", "1");

    private static readonly IReadOnlySet<string> On = new HashSet<string> { "github", "aad", "google" };

    private static KnowledgeOwner Graph(ItemOwner owner) => new(owner.Provider, owner.UserId);

    private static async Task AddItemAsync(UserDataStores stores, string id, string url, ItemOwner? owner) =>
        await stores.Items.CreateIfAbsentAsync(new CaptureItem(id, 2, url, "Title", null, null, "web", CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", "Summary", [], [], null, "2026-12-01T00:00:00.000Z") { Owner = owner }, Ct);

    private static Task AddUserAsync(UserDataStores stores, ItemOwner owner, UserRole role = UserRole.User) =>
        stores.Users.AddAsync(new AppUser(owner.Provider, owner.UserId, "login-" + owner.Provider, null, role, UserStatus.Active, DateTimeOffset.UnixEpoch), Ct);

    private static async Task MergeUsersAsync(UserDataStores stores)
    {
        await AddUserAsync(stores, Gone);
        await AddUserAsync(stores, Stays);
        Assert.True(await stores.UserData.MergeAsync(Gone, Stays, Ct));
    }

    private static async Task<int> UnreadAsync(UserDataStores stores, ItemOwner owner) =>
        (await stores.ReadingQueue.ListAsync(owner, new QueueQuery(QueueQuery.Newest, null, null, null, 10), Ct)).UnreadCount;

    private static async Task NextTimestampAsync()
    {
        var start = CaptureValidator.FormatTimestamp(TimeProvider.System.GetUtcNow());
        while (CaptureValidator.FormatTimestamp(TimeProvider.System.GetUtcNow()) == start)
        {
            await Task.Delay(1);
        }
    }

    private static async Task ConnectAsync(UserDataStores stores, ItemOwner owner, string account, params WrittenVaultNote[] notes)
    {
        Assert.True(await stores.Vault.SignInAsync(owner, account, "name", "token-of-" + owner.Provider, Now, Ct));
        Assert.True(await stores.Vault.ChangeNotesAsync(owner, account, Now, [], notes, Ct));
    }

    private static WrittenVaultNote Written(string type, string id, string name) =>
        VaultStoreContract.Note(new VaultNode(type, id), name) with { ItemId = "file-of-" + name, LookedSinceGone = true };

    private static async Task<IEnumerable<(string, string, string, string?)>> ListAsync(UserDataStores stores, ItemOwner owner, string account) =>
        (await stores.Vault.ListNotesAsync(owner, account, Ct)).Select(n => (n.Node.Type, n.Node.Id, n.Name, n.FileName)).Order();

    [Fact]
    public async Task A_merge_keeps_a_token_that_cannot_be_read_and_moves_the_notes()
    {
        var stores = await EmptyStoresAsync();
        await ConnectAsync(stores, Gone, "account", Written(VaultNodes.Link, "a", "Alpha"));
        var stored = (await stores.Vault.GetConnectionAsync(Gone, Ct))!.StoredToken;
        ChangeSettingsKey([.. Enumerable.Repeat((byte)1, 32)]);

        await MergeUsersAsync(stores);

        var connection = (await stores.Vault.GetConnectionAsync(Stays, Ct))!;
        Assert.Equal((null, VaultTrouble.SignedOut), (connection.Token, connection.Trouble));
        Assert.Equal(stored, connection.StoredToken);
        Assert.Null(await stores.Vault.GetConnectionAsync(Gone, Ct));
        Assert.Equal([(VaultNodes.Link, "a", "Alpha", (string?)null)], await ListAsync(stores, Stays, "account"));
    }

    [Fact]
    public async Task A_merge_clears_the_format_of_each_moved_note()
    {
        var stores = await EmptyStoresAsync();
        await ConnectAsync(stores, Gone, "account", Written(VaultNodes.Link, "a", "Alpha") with { NotThere = true },
            Written(VaultNodes.Link, "b", "Beta"));

        await MergeUsersAsync(stores);

        Assert.Equal([0, 0], (await stores.Vault.ListNotesAsync(Stays, "account", Ct)).Select(n => n.Format));
    }

    [Fact]
    public async Task A_merge_gives_a_moved_note_the_next_free_id()
    {
        var stores = await EmptyStoresAsync();
        await ConnectAsync(stores, Stays, "account", Written(VaultNodes.Home, VaultNodes.Home, "Squirrel"),
            Written(VaultNodes.Home, "home@github:1", "Old"), Written(VaultNodes.Home, "home@github:1:2", "Older"));
        await ConnectAsync(stores, Gone, "account", Written(VaultNodes.Home, VaultNodes.Home, "Newest"));

        await MergeUsersAsync(stores);

        Assert.Equal(new (string, string, string, string?)[]
        {
            (VaultNodes.Home, VaultNodes.Home, "Squirrel", null),
            (VaultNodes.Home, "home@github:1", "Old", null),
            (VaultNodes.Home, "home@github:1:2", "Older", null),
            (VaultNodes.Home, "home@github:1:3", "Newest", null),
        }.Order(), await ListAsync(stores, Stays, "account"));
    }

    [Fact]
    public async Task A_merge_with_one_account_keeps_one_list_with_one_row_for_each_node()
    {
        var stores = await EmptyStoresAsync();
        var mine = (await stores.Knowledge.CreateTopicAsync(Graph(Stays), "rust", "topic", "active", null, null, Ct))!;
        var theirs = (await stores.Knowledge.CreateTopicAsync(Graph(Gone), "Rust", "topic", "active", null, null, Ct))!;
        var other = (await stores.Knowledge.CreateTopicAsync(Graph(Gone), "go", "topic", "active", null, null, Ct))!;
        var person = await stores.Knowledge.UpsertEntityAsync(Graph(Stays), "person", "Ada", [], Ct);
        var same = await stores.Knowledge.UpsertEntityAsync(Graph(Gone), "person", "Ada", [], Ct);
        await ConnectAsync(stores, Stays, "account", Written(VaultNodes.Home, VaultNodes.Home, "Squirrel"),
            Written(VaultNodes.Topic, mine.Id, "rust"), Written(VaultNodes.Link, "b", "Beta"));
        await ConnectAsync(stores, Gone, "account", Written(VaultNodes.Home, VaultNodes.Home, "Squirrel (2)"),
            Written(VaultNodes.Topic, theirs.Id, "Rust (2)"), Written(VaultNodes.Topic, other.Id, "go"),
            Written(VaultNodes.Entity, same.Id, "Ada"), Written(VaultNodes.Link, "a", "beta"), Written(VaultNodes.Link, "b", "Beta (2)"));

        await MergeUsersAsync(stores);

        Assert.Equal(new (string, string, string, string?)[]
        {
            (VaultNodes.Home, VaultNodes.Home, "Squirrel", null),
            (VaultNodes.Home, "home@github:1", "Squirrel (2)", null),
            (VaultNodes.Topic, mine.Id, "rust", null),
            (VaultNodes.Topic, theirs.Id, "Rust (2)", null),
            (VaultNodes.Topic, other.Id, "go", null),
            (VaultNodes.Entity, person.Id, "Ada", null),
            (VaultNodes.Link, "a", "beta (3)", "beta"),
            (VaultNodes.Link, "b", "Beta", null),
            (VaultNodes.Link, "b@github:1", "Beta (2)", null),
        }.Order(), await ListAsync(stores, Stays, "account"));
        Assert.All((await stores.Vault.ListNotesAsync(Stays, "account", Ct)).Where(n => n.ItemId is "file-of-Ada" or "file-of-go"),
            n => Assert.False(n.LookedSinceGone));
        Assert.Empty(await stores.Vault.ListNotesAsync(Gone, "account", Ct));
        var connection = (await stores.Vault.GetConnectionAsync(Stays, Ct))!;
        Assert.Equal("token-of-aad", connection.Token);
        Assert.True(connection.SavedAt > Now);
    }

    [Fact]
    public async Task A_merge_with_two_accounts_keeps_the_connection_and_the_other_list_waits()
    {
        var stores = await EmptyStoresAsync();
        await ConnectAsync(stores, Stays, "account", Written(VaultNodes.Link, "b", "Same"));
        await ConnectAsync(stores, Gone, "other", Written(VaultNodes.Link, "a", "Same"));

        await MergeUsersAsync(stores);

        var connection = (await stores.Vault.GetConnectionAsync(Stays, Ct))!;
        Assert.Equal(("account", "token-of-aad"), (connection.AccountId, connection.Token));
        Assert.Null(await stores.Vault.GetConnectionAsync(Gone, Ct));
        Assert.Equal([(VaultNodes.Link, "b", "Same", (string?)null)], await ListAsync(stores, Stays, "account"));
        Assert.Equal([(VaultNodes.Link, "a", "Same", (string?)null)], await ListAsync(stores, Stays, "other"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_with_one_connected_user_gives_that_connection_to_the_user_that_stays(bool otherConnected)
    {
        var stores = await EmptyStoresAsync();
        var owner = otherConnected ? Gone : Stays;
        await ConnectAsync(stores, owner, "account", Written(VaultNodes.Link, "a", "Alpha"));
        Assert.True(await stores.Vault.SaveRunAsync((await stores.Vault.GetConnectionAsync(owner, Ct))!,
            new VaultRunResult(VaultTrouble.Full, null, "Apps/Squirrel", "folder", Now, 3), Ct));

        await MergeUsersAsync(stores);

        var connection = (await stores.Vault.GetConnectionAsync(Stays, Ct))!;
        Assert.Equal(("account", "name", "token-of-" + owner.Provider, Now, VaultTrouble.Full, "Apps/Squirrel", "folder", 3),
            (connection.AccountId, connection.AccountName, connection.Token, connection.SavedAt, connection.Trouble, connection.Folder,
                connection.FolderItemId, connection.Waiting));
        Assert.Equal(Now, connection.LastSyncedAt);
        Assert.Null(await stores.Vault.GetConnectionAsync(Gone, Ct));
        Assert.Equal([(VaultNodes.Link, "a", "Alpha", (string?)null)], await ListAsync(stores, Stays, "account"));
    }

    [Fact]
    public async Task A_merge_brings_everything_to_one_user_and_loses_nothing()
    {
        var stores = await EmptyStoresAsync();
        var from = await FillAsync(stores, Gone);
        await NextTimestampAsync();
        var into = await FillAsync(stores, Stays);
        var third = await FillAsync(stores, Third);
        await AddItemAsync(stores, "same", "https://example.com/" + into.ItemId, Gone);

        Assert.Equal(new MergeCounts(2, stores.Learnings is null ? 0 : 1, 1), await stores.UserData.CountAsync(Gone, Stays, Ct));
        await MergeUsersAsync(stores);

        var graph = Graph(Stays);
        foreach (var id in new[] { from.ItemId, into.ItemId, "same" })
        {
            Assert.Equal(Stays, (await stores.Items.GetAsync(id, Ct))!.Owner);
        }

        Assert.Equal("private text", await stores.Content.ReadAsync(from.ItemId, "text", Ct));
        var topic = Assert.Single(await stores.Knowledge.ListTopicsAsync(graph, null, Ct));
        Assert.Equal((into.TopicId, 2), (topic.Topic.Id, topic.ItemCount));
        var entity = Assert.Single(await stores.Knowledge.FindEntityCandidatesAsync(graph, "Ada", 5, Ct));
        Assert.Equal(into.EntityId, entity.Id);
        Assert.Equal(["Ada L"], entity.Aliases);
        foreach (var id in new[] { from.ItemId, into.ItemId })
        {
            var claim = Assert.Single(await stores.Knowledge.ListClaimsAsync(graph, id, Ct));
            Assert.Equal(into.EntityId, claim.SubjectEntityId);
            Assert.Equal([topic.Topic.Id], (await stores.Knowledge.NeighboursAsync(graph, KnowledgeModel.Item, id, 1, Ct)).Select(n => n.Id));
            if (stores.Learnings is { } learnings)
            {
                Assert.Single(await learnings.ListForItemAsync(graph, id, Ct));
            }
        }

        Assert.Equal(2, await UnreadAsync(stores, Stays));
        Assert.Equal(0, await UnreadAsync(stores, Gone));
        Assert.NotNull(await stores.Asks.GetAsync(Stays, from.AskId, Ct));
        Assert.Equal(2, (await stores.Tokens.ListAsync(Stays.Provider, Stays.UserId, Ct)).Count);

        var research = await stores.Research.ListAsync(graph, Ct);
        Assert.Equal(2, research.Count);
        Assert.All(research, r => Assert.Equal(into.TopicId, r.TopicId));
        Assert.True(research.Single(r => r.Id == from.ResearchId).Stopped);
        Assert.False(research.Single(r => r.Id == into.ResearchId).Stopped);
        Assert.NotNull(await stores.Research.GetMessageForWorkerAsync(from.MessageId, Ct));

        foreach (var run in new[] { from.RunId, into.RunId })
        {
            Assert.Equal(DigestRunStatus.Failed, (await stores.Knowledge.GetDigestRunAsync(graph, run, Ct))!.Status);
        }

        Assert.Null(await stores.Vault.GetConnectionAsync(Gone, Ct));
        Assert.Empty(await stores.Vault.ListNotesAsync(Gone, "account", Ct));
        Assert.NotNull(await stores.Vault.GetConnectionAsync(Stays, Ct));
        Assert.Equal(["A note", "A note (2)"], (await stores.Vault.ListNotesAsync(Stays, "account", Ct)).Select(n => n.Name).Order(StringComparer.Ordinal));

        await AssertKeptAsync(stores, Third, third);
        string[] ended = [from.RunId, into.RunId, from.VaultJobId];
        Assert.Equal(from.JobIds.Concat(into.JobIds).Concat(third.JobIds).Where(id => !ended.Contains(id)), await ClaimAllAsync(stores.Queue));
    }

    [Fact]
    public async Task Topics_and_entities_with_the_same_name_are_one_with_the_links_of_both()
    {
        var stores = await EmptyStoresAsync();
        var (from, into) = (Graph(Gone), Graph(Stays));
        await AddItemAsync(stores, "a", "https://example.com/a", Gone);
        await AddItemAsync(stores, "b", "https://example.com/b", Stays);
        var knowledge = stores.Knowledge;

        var kept = (await knowledge.CreateTopicAsync(into, "Home-Lab", "topic", "proposed", null, null, Ct))!;
        var other = (await knowledge.CreateTopicAsync(from, "home labs", "project", "active", "Servers.", "lab", Ct))!;
        Assert.True(await knowledge.SetDigestAsync(into, kept.Id, "My digest.", "b", 1, Ct));
        var alone = (await knowledge.CreateTopicAsync(from, "C#", "topic", "active", null, null, Ct))!;
        var apart = (await knowledge.CreateTopicAsync(into, "C++", "topic", "active", null, null, Ct))!;

        // "Bob" of the first user was merged into "Robert"; only "Bob" has a name that the second user knows.
        var bob = await knowledge.UpsertEntityAsync(from, "person", "Bob", [], Ct);
        var robert = await knowledge.UpsertEntityAsync(from, "person", "Robert", ["Rob"], Ct);
        Assert.True(await knowledge.MergeEntityAsync(from, bob.Id, robert.Id, Ct));
        var theirs = await knowledge.UpsertEntityAsync(into, "person", "bob", [], Ct);
        var book = await knowledge.UpsertEntityAsync(from, "book", "Bob", [], Ct);
        Assert.True(await knowledge.SetEntityCheckAsync(from, robert.Id, "https://example.com/bob", EntityStatus.Confirmed, Ct));

        Assert.True(await knowledge.AddLinkAsync(from, new KnowledgeLink("item-entity", "a", robert.Id, "model", "a"), Ct));
        Assert.True(await knowledge.AddLinkAsync(into, new KnowledgeLink("item-entity", "b", theirs.Id, "model", "b"), Ct));
        Assert.True(await knowledge.AddLinkAsync(from, new KnowledgeLink("item-topic", "a", other.Id, "model", "a"), Ct));
        Assert.True(await knowledge.AddLinkAsync(from, new KnowledgeLink("entity-topic", robert.Id, other.Id, "owner"), Ct));
        Assert.True(await knowledge.AddLinkAsync(into, new KnowledgeLink("entity-topic", theirs.Id, kept.Id, "model"), Ct));
        Assert.True(await knowledge.AddLinkAsync(from, new KnowledgeLink("related", other.Id, alone.Id, "owner"), Ct));

        await MergeUsersAsync(stores);

        var topics = (await knowledge.ListTopicsAsync(into, null, Ct)).ToDictionary(t => t.Topic.Id);
        Assert.Equal(new[] { kept.Id, alone.Id, apart.Id }.Order(), topics.Keys.Order());
        // The item of a merged topic is in the topic that stays, once.
        Assert.Single(await knowledge.ListTopicsOfItemAsync(into, "a", Ct), t => t.Id == kept.Id);
        var joined = topics[kept.Id].Topic;
        Assert.Equal(("Home-Lab", "topic", "active", "Servers.", "My digest.", "lab"), (joined.Name, joined.Kind, joined.State, joined.Description, joined.Digest, joined.Tag));
        Assert.Null(joined.DigestLastItemId);
        Assert.Null(joined.BuiltFromItemCount);

        var person = (await knowledge.GetEntityAsync(into, theirs.Id, Ct))!;
        Assert.Equal(["Rob", "Robert"], person.Aliases.Order(StringComparer.Ordinal));
        Assert.Equal(("https://example.com/bob", EntityStatus.Confirmed), (person.Url, person.Status));
        Assert.Equal(theirs.Id, (await knowledge.GetEntityAsync(into, robert.Id, Ct))!.Id);
        Assert.Null(await knowledge.GetEntityAsync(into, bob.Id, Ct));
        Assert.NotNull(await knowledge.GetEntityAsync(into, book.Id, Ct));

        var near = (await knowledge.NeighboursAsync(into, KnowledgeModel.Entity, theirs.Id, 1, Ct)).Select(n => n.Id).Order();
        Assert.Equal(new[] { "a", "b", kept.Id }.Order(), near);
        Assert.Equal(new[] { "a", theirs.Id, alone.Id }.Order(), (await knowledge.NeighboursAsync(into, KnowledgeModel.Topic, kept.Id, 1, Ct)).Select(n => n.Id).Order());
        // The link that both had is there once: a second one would be refused.
        Assert.False(await knowledge.AddLinkAsync(into, new KnowledgeLink("entity-topic", theirs.Id, kept.Id, "model"), Ct));
    }

    [Fact]
    public async Task An_item_without_an_owner_that_both_have_in_their_queue_stays_there_once_and_unread()
    {
        var stores = await EmptyStoresAsync();
        await AddItemAsync(stores, "free", "https://example.com/free", null);
        Assert.True(await stores.ReadingQueue.AddAsync(Gone, "free", Ct));
        Assert.True(await stores.ReadingQueue.AddAsync(Stays, "free", Ct));
        Assert.True(await stores.ReadingQueue.MarkDoneAsync(Stays, "free", Ct));

        await MergeUsersAsync(stores);

        Assert.Equal(1, await UnreadAsync(stores, Stays));
        Assert.Equal(0, await UnreadAsync(stores, Gone));
    }

    [Theory]
    [InlineData(UserRole.Admin, UserRole.User, UserRole.Admin)]
    [InlineData(UserRole.User, UserRole.Admin, UserRole.Admin)]
    [InlineData(UserRole.User, UserRole.User, UserRole.User)]
    public async Task A_merge_leaves_one_user_with_the_highest_role_and_the_logins_of_both(UserRole fromRole, UserRole intoRole, UserRole expected)
    {
        var stores = await EmptyStoresAsync();
        await AddUserAsync(stores, Gone, fromRole);
        await AddUserAsync(stores, Stays, intoRole);
        await AddUserAsync(stores, Third, UserRole.Admin);
        // Both have a login of the provider "google": the one of the user that stays counts.
        Assert.Equal(LoginChange.Done, await stores.Logins.AddAsync(new UserLogin("google", "from", Gone, null, DateTimeOffset.UnixEpoch, false), Ct));
        Assert.Equal(LoginChange.Done, await stores.Logins.AddAsync(new UserLogin("google", "into", Stays, null, DateTimeOffset.UnixEpoch, false), Ct));

        await stores.UserData.MergeAsync(Gone, Stays, Ct);

        var users = await stores.Users.ListAsync(Ct);
        Assert.DoesNotContain(users, u => u.Provider == Gone.Provider && u.UserId == Gone.UserId);
        Assert.Equal((expected, "login-aad"), users.Where(u => u.Provider == Stays.Provider).Select(u => (u.Role, u.Login)).Single());
        var logins = await stores.Logins.ListAsync(Stays, On, Ct);
        Assert.Equal(["aad:1", "github:1", "google:into"], logins.Where(l => !l.Removed).Select(l => $"{l.Provider}:{l.LoginId}").Order(StringComparer.Ordinal));
        var removed = Assert.Single(logins, l => l.Removed);
        Assert.Equal(("google", "from"), (removed.Provider, removed.LoginId));
        Assert.NotNull(removed.SessionsEndedAt);
        Assert.Equal(Stays, (await stores.Logins.FindAsync(Gone.Provider, Gone.UserId, On, Ct))!.User);
        Assert.Empty(await stores.Logins.ListAsync(Gone, On, Ct));
    }

    [Fact]
    public async Task A_merge_makes_a_removed_login_of_the_key_a_login_again()
    {
        var stores = await EmptyStoresAsync();
        await AddUserAsync(stores, Gone);
        await AddUserAsync(stores, Stays);
        Assert.Equal(LoginChange.Done, await stores.Logins.AddAsync(new UserLogin("google", "from", Gone, null, DateTimeOffset.UnixEpoch, false), Ct));
        Assert.Equal(LoginChange.Done, await stores.Logins.RemoveAsync(Gone, Gone.Provider, On, Ct));

        await stores.UserData.MergeAsync(Gone, Stays, Ct);

        var login = (await stores.Logins.FindAsync(Gone.Provider, Gone.UserId, On, Ct))!;
        Assert.Equal((Stays, false), (login.User, login.Removed));
        Assert.NotNull(login.SessionsEndedAt);
    }

    [Fact]
    public async Task A_merge_takes_the_login_of_the_key_from_a_third_user()
    {
        var stores = await EmptyStoresAsync();
        await AddUserAsync(stores, Third);
        Assert.Equal(LoginChange.Done, await stores.Logins.AddAsync(new UserLogin(Gone.Provider, Gone.UserId, Third, null, DateTimeOffset.UnixEpoch, false), Ct));
        await AddUserAsync(stores, Gone);
        await AddUserAsync(stores, Stays);

        await stores.UserData.MergeAsync(Gone, Stays, Ct);

        Assert.Equal(Stays, (await stores.Logins.FindAsync(Gone.Provider, Gone.UserId, On, Ct))!.User);
        Assert.Equal(["google:1"], (await stores.Logins.ListAsync(Third, On, Ct)).Select(l => $"{l.Provider}:{l.LoginId}"));
    }

    [Fact]
    public async Task A_merge_waits_for_a_hold_and_a_new_hold_gives_the_new_owner()
    {
        var stores = await EmptyStoresAsync();
        var from = await FillAsync(stores, Gone);
        var hold = await stores.Knowledge.HoldItemAsync(from.ItemId, Ct);
        Assert.Equal(Gone, hold!.Owner);

        var merge = Task.Run(() => MergeUsersAsync(stores));
        Assert.NotSame(merge, await Task.WhenAny(merge, Task.Delay(TimeSpan.FromMilliseconds(500))));
        var topic = (await stores.Knowledge.CreateTopicAsync(Graph(Gone), "late", "topic", "proposed", null, null, Ct))!;
        Assert.True(await stores.Knowledge.AddLinkAsync(Graph(Gone), new KnowledgeLink("item-topic", from.ItemId, topic.Id, "model", from.ItemId), Ct));
        await hold.DisposeAsync();
        await merge.WaitAsync(TestWait.Hang);

        Assert.NotNull(await stores.Knowledge.GetTopicAsync(Graph(Stays), topic.Id, Ct));
        await using var next = await stores.Knowledge.HoldItemAsync(from.ItemId, Ct);
        Assert.Equal(Stays, next!.Owner);
    }

    [Theory]
    [InlineData(UserStatus.Blocked, UserStatus.Active)]
    [InlineData(null, UserStatus.Active)]
    [InlineData(UserStatus.Active, UserStatus.Blocked)]
    [InlineData(UserStatus.Active, UserStatus.Declined)]
    [InlineData(UserStatus.Active, null)]
    public async Task A_merge_of_a_user_without_access_changes_nothing(UserStatus? into, UserStatus? from)
    {
        var stores = await EmptyStoresAsync();
        foreach (var (owner, status, role) in new[] { (Stays, into, UserRole.User), (Gone, from, UserRole.Admin) })
        {
            if (status is { } stored)
            {
                await stores.Users.AddAsync(new AppUser(owner.Provider, owner.UserId, null, null, role, stored, DateTimeOffset.UnixEpoch), Ct);
            }
        }

        await AddItemAsync(stores, "a2b3c4d5-0000-4000-8000-000000000099", "https://example.com/x", Gone);
        var before = await stores.Users.ListAsync(Ct);

        Assert.False(await stores.UserData.MergeAsync(Gone, Stays, Ct));
        Assert.Equal(before, await stores.Users.ListAsync(Ct));
        Assert.Equal(1, (await stores.UserData.CountAsync(Gone, Stays, Ct)).Items);
    }

    [Fact]
    public async Task A_user_cannot_be_merged_into_itself()
    {
        var stores = await EmptyStoresAsync();
        var stays = await FillAsync(stores, Stays);

        await Assert.ThrowsAsync<ArgumentException>(() => stores.UserData.MergeAsync(Stays, Stays, Ct));

        await AssertKeptAsync(stores, Stays, stays);
    }
}
