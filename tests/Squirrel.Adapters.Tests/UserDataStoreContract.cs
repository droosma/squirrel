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
    }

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
        Assert.True(await stores.Vault.ChangeNotesAsync(owner, "account", [], [VaultStoreContract.Note(new VaultNode(VaultNodeTypes.Link, id), "A note")], Ct));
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
        await delete.WaitAsync(TimeSpan.FromSeconds(30));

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
}
