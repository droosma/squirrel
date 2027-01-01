using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The shared KnowledgeStore suite (D80, D81). A knowledge store works next to a capture store: claims and links name items.
/// Everything is scoped to the owner (provider, userId), entities are merged and never deleted, and neighbours reach two links far.
/// </summary>
public abstract class KnowledgeStoreContract
{
    /// <summary>A capture store and a knowledge store on it, both empty.</summary>
    protected abstract Task<(ICaptureStore Items, IKnowledgeStore Knowledge)> EmptyStoresAsync();

    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly KnowledgeOwner Other = new("github", "2");
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>The items in these cases have no owner; a scope that includes the unowned items reaches them (the read-time rule, D98).</summary>
    private static readonly OwnerScope UnownedScope = new(new ItemOwner("test", "test"), IncludeUnowned: true);

    private ICaptureStore items = null!;

    private static OwnerScope Scope(KnowledgeOwner o) => new(new ItemOwner(o.Provider, o.UserId), IncludeUnowned: true);

    [Fact]
    public async Task The_graph_holds_the_entities_that_were_not_merged_and_the_links_of_one_owner()
    {
        var (items, k) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), Ct);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var kept = await k.UpsertEntityAsync(Me, "project", "Kept", ["Zed"], Ct);
        var merged = await k.UpsertEntityAsync(Me, "project", "Merged", ["Also"], Ct);
        var theirs = await k.UpsertEntityAsync(Other, "project", "Theirs", [], Ct);
        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", merged.Id, "model", "a"), Ct));
        Assert.True(await k.AddLinkAsync(Other, new KnowledgeLink("item-entity", "a", theirs.Id, "model", "a"), Ct));
        Assert.True(await k.MergeEntityAsync(Me, merged.Id, kept.Id, Ct));

        var graph = await k.ReadGraphAsync(Me, Ct);

        var entity = Assert.Single(graph.Entities);
        Assert.Equal((kept.Id, "project", "Kept"), (entity.Entity.Id, entity.Entity.Type, entity.Entity.Name));
        Assert.Equal(["Also", "Merged", "Zed"], entity.Entity.Aliases);
        Assert.InRange(entity.CreatedAt, before, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal(new KnowledgeLink("item-entity", "a", kept.Id, "model", "a"), Assert.Single(graph.Links));
    }

    [Fact]
    public async Task A_digest_run_names_its_owner_and_items_of_another_user_are_not_counted()
    {
        var (items, k) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("mine") with { Summary = "s", Owner = new ItemOwner(Me.Provider, Me.UserId) }, Ct);
        await items.CreateIfAbsentAsync(Item("theirs") with { Summary = "s", Owner = new ItemOwner(Other.Provider, Other.UserId) }, Ct);
        await items.CreateIfAbsentAsync(Item("unowned") with { Summary = "s" }, Ct);
        var (run, _) = await k.RequestDigestRunAsync(Other, Ct);

        Assert.Equal(Other, await k.GetDigestRunOwnerAsync(run.Id, Ct));
        Assert.Null(await k.GetDigestRunOwnerAsync("unknown", Ct));
        Assert.Equal(2, await k.CountItemsWithoutTopicAsync(Scope(Me), Ct));
        Assert.Equal(1, await k.CountItemsWithoutTopicAsync(Scope(Other) with { IncludeUnowned = false }, Ct));
    }

    [Fact]
    public async Task Move_to_item_owners_ends_on_the_last_entity_of_a_merge_chain()
    {
        var (items, k) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("theirs") with { Owner = new ItemOwner(Other.Provider, Other.UserId) }, Ct);
        var a = await k.UpsertEntityAsync(Other, "person", "A", [], Ct);
        var b = await k.UpsertEntityAsync(Other, "person", "B", [], Ct);
        var c = await k.UpsertEntityAsync(Other, "person", "C", [], Ct);
        Assert.True(await k.MergeEntityAsync(Other, a.Id, b.Id, Ct));
        Assert.True(await k.MergeEntityAsync(Other, b.Id, c.Id, Ct));
        var mine = await k.UpsertEntityAsync(Me, "person", "A", [], Ct);
        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "theirs", mine.Id, "model", "theirs"), Ct));
        await k.AddClaimAsync(Me, "theirs", "their claim", null, mine.Id, Ct);

        await k.MoveToItemOwnersAsync(Ct);

        Assert.Equal(c.Id, Assert.Single(await k.NeighboursAsync(Other, KnowledgeModel.Item, "theirs", 1, Ct)).Id);
        Assert.Equal(c.Id, Assert.Single(await k.ListClaimsAsync(Other, "theirs", Ct)).SubjectEntityId);
    }

    [Fact]
    public async Task Move_to_item_owners_gives_each_user_their_own_rows()
    {
        var (items, k) = await EmptyStoresAsync();
        var third = new KnowledgeOwner("github", "3");
        foreach (var (id, owner) in new (string, KnowledgeOwner?)[] { ("mine", Me), ("theirs", Other), ("third", third), ("unowned", null) })
        {
            await items.CreateIfAbsentAsync(Item(id) with { Owner = owner is { } o ? new ItemOwner(o.Provider, o.UserId) : null }, Ct);
        }

        // Every row starts in the graph of one user.
        var rust = await TopicAsync(k, "rust");
        var theirRust = await TopicAsync(k, "Rust", Other);
        var tokio = await k.UpsertEntityAsync(Me, "concept", "Tokio", [], Ct);
        var shared = await k.UpsertEntityAsync(Me, "person", "Shared", ["Secret Alias"], Ct);
        var single = await k.UpsertEntityAsync(Me, "person", "Single", ["S. One"], Ct);
        var old = await k.UpsertEntityAsync(Me, "person", "Old Name", [], Ct);
        Assert.True(await k.MergeEntityAsync(Me, old.Id, single.Id, Ct));
        foreach (var item in new[] { "theirs", "mine", "unowned" })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", item, rust.Id, "model", item), Ct);
            await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", item, tokio.Id, "model", item), Ct);
        }

        // The other user's item made the shared relation first.
        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("entity-topic", tokio.Id, rust.Id, "owner", "theirs"), Ct));
        foreach (var (item, entity) in new[] { ("theirs", shared), ("third", shared), ("theirs", single) })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", item, entity.Id, "model", item), Ct);
        }

        await k.AddClaimAsync(Me, "theirs", "their claim", null, single.Id, Ct);
        await k.AddClaimAsync(Me, "mine", "my claim", null, tokio.Id, Ct);
        await k.SetDigestAsync(Me, rust.Id, "all", "unowned", 3, Ct);
        await k.SetDigestAsync(Other, theirRust.Id, "theirs", "later", 1, Ct);

        await k.MoveToItemOwnersAsync(Ct);
        await k.MoveToItemOwnersAsync(Ct);

        Assert.Equal(["mine", "unowned"], (await k.ListItemsAfterAsync(Me, rust.Id, null, Ct)).Select(i => i.Id));
        Assert.Equal(["theirs"], (await k.ListItemsAfterAsync(Other, theirRust.Id, null, Ct)).Select(i => i.Id));
        foreach (var (owner, id) in new[] { (Me, rust.Id), (Other, theirRust.Id) })
        {
            var topic = (await k.GetTopicAsync(owner, id, Ct))!;
            Assert.Equal((null, null, null), (topic.Digest, topic.DigestLastItemId, topic.BuiltFromItemCount));
        }

        // Both users keep the relation between the topic and the entity.
        Assert.Contains(await k.NeighboursAsync(Me, KnowledgeModel.Entity, tokio.Id, 1, Ct), n => n.Id == rust.Id);
        var theirTokio = Assert.Single(await k.FindEntityCandidatesAsync(Other, "Tokio", 5, Ct));
        Assert.Contains(await k.NeighboursAsync(Other, KnowledgeModel.Entity, theirTokio.Id, 1, Ct), n => n.Id == theirRust.Id);

        // A merged pair that nothing here uses goes; its aliases follow to the one user.
        Assert.Null(await k.GetEntityAsync(Me, single.Id, Ct));
        Assert.Null(await k.GetEntityAsync(Me, old.Id, Ct));
        var theirSingle = Assert.Single(await k.FindEntityCandidatesAsync(Other, "Single", 5, Ct));
        Assert.Equal(["Old Name", "S. One"], theirSingle.Aliases);

        // An entity that goes to two users takes no alias along.
        Assert.Null(await k.GetEntityAsync(Me, shared.Id, Ct));
        foreach (var owner in new[] { Other, third })
        {
            Assert.Empty(Assert.Single(await k.FindEntityCandidatesAsync(owner, "Shared", 5, Ct)).Aliases);
        }

        Assert.Empty(await k.ListClaimsAsync(Me, "theirs", Ct));
        Assert.Equal(theirSingle.Id, Assert.Single(await k.ListClaimsAsync(Other, "theirs", Ct)).SubjectEntityId);
        Assert.Equal("my claim", Assert.Single(await k.ListClaimsAsync(Me, "mine", Ct)).Text);
    }

    private static CaptureItem Item(string id) => new(id, 2, "https://example.com/" + id, null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z",
        "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z");

    private async Task<IKnowledgeStore> StoreWithItemsAsync(params string[] ids)
    {
        var (store, knowledge) = await EmptyStoresAsync();
        items = store;
        foreach (var id in ids)
        {
            await items.CreateIfAbsentAsync(Item(id), Ct);
        }

        return knowledge;
    }

    private static async Task<KnowledgeTopic> TopicAsync(IKnowledgeStore k, string name, KnowledgeOwner? owner = null, string state = "active") =>
        (await k.CreateTopicAsync(owner ?? Me, name, "topic", state, null, null, Ct))!;

    [Fact]
    public async Task A_digest_build_records_the_last_item_the_count_and_a_version()
    {
        var k = await StoreWithItemsAsync();
        var topic = await TopicAsync(k, "Rust");
        Assert.Equal((null, null, null), (topic.BuiltFromItemCount, topic.DigestVersion, topic.DigestLastItemId));

        Assert.True(await k.SetDigestAsync(Me, topic.Id, "one", "a", 1, Ct));
        Assert.True(await k.SetDigestAsync(Me, topic.Id, "two", "b", 2, Ct));

        var read = (await k.GetTopicAsync(Me, topic.Id, Ct))!;
        Assert.Equal(("two", 2, 2, "b"), (read.Digest, read.BuiltFromItemCount, read.DigestVersion, read.DigestLastItemId));
    }

    [Fact]
    public async Task A_digest_run_request_returns_the_open_run_and_a_new_one_after_it_finished()
    {
        var k = await StoreWithItemsAsync();
        var (first, created) = await k.RequestDigestRunAsync(Me, Ct);
        Assert.True(created);
        Assert.Equal((DigestRunStatus.Requested, null, null), (first.Status, first.StartedAt, first.FinishedAt));
        Assert.False((await k.RequestDigestRunAsync(Me, Ct)).Created);
        Assert.True((await k.RequestDigestRunAsync(Other, Ct)).Created); // runs are per owner

        Assert.True(await k.StartDigestRunAsync(Me, first.Id, Ct));
        var running = (await k.RequestDigestRunAsync(Me, Ct)).Run;
        Assert.Equal((first.Id, DigestRunStatus.Running), (running.Id, running.Status));
        Assert.NotNull(running.StartedAt);

        Assert.False(await k.FinishDigestRunAsync(Other, first.Id, DigestRunStatus.Done, 1, 1, 1, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.FinishDigestRunAsync(Me, first.Id, "running", 0, 0, 0, Ct));
        Assert.True(await k.FinishDigestRunAsync(Me, first.Id, DigestRunStatus.Done, 3, 5, 2, Ct));
        var done = (await k.GetDigestRunAsync(Me, first.Id, Ct))!;
        Assert.Equal((DigestRunStatus.Done, 3, 5, 2), (done.Status, done.TopicsUpdated, done.ItemsFolded, done.Skipped));
        Assert.NotNull(done.FinishedAt);
        Assert.Null(await k.GetDigestRunAsync(Other, first.Id, Ct));
        Assert.False(await k.StartDigestRunAsync(Me, first.Id, Ct));

        var (next, createdAgain) = await k.RequestDigestRunAsync(Me, Ct);
        Assert.True(createdAgain);
        Assert.NotEqual(first.Id, next.Id);
    }

    /// <summary>A merge of users ends a run from outside: what its job still writes changes nothing.</summary>
    [Fact]
    public async Task A_digest_of_a_run_is_written_only_while_the_run_is_running()
    {
        var k = await StoreWithItemsAsync();
        var owner = new KnowledgeOwner("github", "digest-run");
        var topic = (await k.CreateTopicAsync(owner, "rust", "topic", "active", null, null, Ct))!;
        var (run, _) = await k.RequestDigestRunAsync(owner, Ct);

        Assert.False(await k.SetDigestAsync(owner, topic.Id, "early", null, 1, run.Id, Ct));
        Assert.True(await k.StartDigestRunAsync(owner, run.Id, Ct));
        Assert.True(await k.SetDigestAsync(owner, topic.Id, "running", null, 1, run.Id, Ct));
        Assert.True(await k.FinishDigestRunAsync(owner, run.Id, DigestRunStatus.Failed, 0, 0, 0, Ct));
        Assert.False(await k.SetDigestAsync(owner, topic.Id, "late", null, 1, run.Id, Ct));
        Assert.False(await k.FinishDigestRunAsync(owner, run.Id, DigestRunStatus.Done, 1, 1, 0, Ct));

        Assert.Equal("running", (await k.GetTopicAsync(owner, topic.Id, Ct))!.Digest);
        Assert.Equal(DigestRunStatus.Failed, (await k.GetDigestRunAsync(owner, run.Id, Ct))!.Status);
    }

    [Fact]
    public async Task The_latest_digest_run_is_the_newest_run_of_the_owner()
    {
        var k = await StoreWithItemsAsync();
        Assert.Null(await k.GetLatestDigestRunAsync(Me, Ct));
        var (first, _) = await k.RequestDigestRunAsync(Me, Ct);
        Assert.Equal(first.Id, (await k.GetLatestDigestRunAsync(Me, Ct))!.Id);
        Assert.Null(await k.GetLatestDigestRunAsync(Other, Ct));

        await k.FinishDigestRunAsync(Me, first.Id, DigestRunStatus.Done, 0, 0, 0, Ct);
        await Task.Delay(5, Ct);
        var (next, _) = await k.RequestDigestRunAsync(Me, Ct);
        Assert.Equal(next.Id, (await k.GetLatestDigestRunAsync(Me, Ct))!.Id);
        await k.FinishDigestRunAsync(Me, next.Id, DigestRunStatus.Done, 0, 0, 0, Ct); // the database is shared: leave no open run
    }

    [Fact]
    public async Task Items_after_lists_the_items_that_joined_a_topic_after_an_item_in_join_order()
    {
        var k = await StoreWithItemsAsync("a", "b", "c", "d");
        var topic = await TopicAsync(k, "Rust");
        var other = await TopicAsync(k, "Go");
        foreach (var id in new[] { "c", "a", "d" })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", id, topic.Id, "model", id), Ct);
        }

        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "b", other.Id, "model", "b"), Ct);

        Assert.Equal(["c", "a", "d"], (await k.ListItemsAfterAsync(Me, topic.Id, null, Ct)).Select(i => i.Id));
        Assert.Equal(["d"], (await k.ListItemsAfterAsync(Me, topic.Id, "a", Ct)).Select(i => i.Id));
        Assert.Empty(await k.ListItemsAfterAsync(Me, topic.Id, "d", Ct));
        Assert.Equal(["c", "a", "d"], (await k.ListItemsAfterAsync(Me, topic.Id, "unknown", Ct)).Select(i => i.Id));
        Assert.Empty(await k.ListItemsAfterAsync(Other, topic.Id, null, Ct));
    }

    [Fact]
    public async Task Items_with_a_summary_and_no_topic_are_counted()
    {
        var k = await StoreWithItemsAsync("a", "b", "c");
        foreach (var id in new[] { "a", "b" })
        {
            await items.UpdatePipelineAsync(id, i => i with { Summary = "s" }, Ct);
        }

        var topic = await TopicAsync(k, "Rust");
        Assert.Equal(2, await k.CountItemsWithoutTopicAsync(Scope(Me), Ct));

        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", topic.Id, "model", "a"), Ct);

        Assert.Equal(1, await k.CountItemsWithoutTopicAsync(Scope(Me), Ct));
        Assert.Equal(2, await k.CountItemsWithoutTopicAsync(Scope(Other), Ct)); // the link is the owner's
    }

    [Fact]
    public async Task An_entity_check_sets_url_status_and_time_on_the_merge_target_and_is_owner_scoped()
    {
        var k = await StoreWithItemsAsync();
        var book = await k.UpsertEntityAsync(Me, "book", "Clean Code", [], Ct);
        Assert.Equal((null, null, null), (book.Url, book.Status, book.CheckedAt));

        Assert.True(await k.SetEntityCheckAsync(Me, book.Id, "https://openlibrary.org/works/OL1W", "confirmed", Ct));
        var read = (await k.GetEntityAsync(Me, book.Id, Ct))!;
        Assert.Equal(("https://openlibrary.org/works/OL1W", "confirmed"), (read.Url, read.Status));
        Assert.NotNull(read.CheckedAt);

        Assert.True(await k.SetEntityCheckAsync(Me, book.Id, null, "unverified", Ct));
        Assert.Equal((null, "unverified"), ((await k.GetEntityAsync(Me, book.Id, Ct))!.Url, (await k.GetEntityAsync(Me, book.Id, Ct))!.Status));

        var into = await k.UpsertEntityAsync(Me, "book", "Clean Code (2008)", [], Ct);
        await k.MergeEntityAsync(Me, book.Id, into.Id, Ct);
        Assert.True(await k.SetEntityCheckAsync(Me, book.Id, "https://x.test/b", "confirmed", Ct));
        Assert.Equal("https://x.test/b", (await k.GetEntityAsync(Me, into.Id, Ct))!.Url);

        Assert.False(await k.SetEntityCheckAsync(Other, book.Id, null, "confirmed", Ct));
        Assert.False(await k.SetEntityCheckAsync(Me, "nope", null, "confirmed", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.SetEntityCheckAsync(Me, book.Id, null, "maybe", Ct));
    }

    [Fact]
    public async Task A_topic_has_a_state_a_digest_and_a_unique_name_per_owner()
    {
        var k = await StoreWithItemsAsync();
        var topic = (await k.CreateTopicAsync(Me, "Event sourcing", "topic", "proposed", "About events", "es", Ct))!;
        Assert.Equal(("Event sourcing", "topic", "proposed", "About events", null, "es"), (topic.Name, topic.Kind, topic.State, topic.Description, topic.Digest, topic.Tag));

        Assert.Null(await k.CreateTopicAsync(Me, " event SOURCING ", "topic", "active", null, null, Ct));
        Assert.NotNull(await k.CreateTopicAsync(Other, "Event sourcing", "topic", "active", null, null, Ct));

        Assert.True(await k.SetTopicStateAsync(Me, topic.Id, "active", Ct));
        Assert.True(await k.SetDigestAsync(Me, topic.Id, "Short text", null, null, Ct));
        var read = (await k.GetTopicAsync(Me, topic.Id, Ct))!;
        Assert.Equal(("active", "Short text", "About events"), (read.State, read.Digest, read.Description));
        Assert.False(await k.SetTopicStateAsync(Me, "nope", "archived", Ct));
        Assert.False(await k.SetDigestAsync(Me, "nope", "x", null, null, Ct));
    }

    [Fact]
    public async Task A_same_as_link_joins_two_entities_and_survives_as_a_neighbour()
    {
        var k = await StoreWithItemsAsync("a");
        var one = await k.UpsertEntityAsync(Me, "person", "John Smith", [], Ct);
        var two = await k.UpsertEntityAsync(Me, "person", "J. Smith", [], Ct);

        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("same-as", two.Id, one.Id, "model", "a", 0.6), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("same-as", two.Id, one.Id, "model", "a", 0.6), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("same-as", two.Id, "nope", "model", "a", 0.6), Ct));

        Assert.Equal([("entity", one.Id, 1)], (await k.NeighboursAsync(Me, "entity", two.Id, 1, Ct)).Select(n => (n.Type, n.Id, n.Depth)));
    }

    [Fact]
    public async Task Topics_are_listed_by_name_with_item_counts_and_an_optional_state()
    {
        var k = await StoreWithItemsAsync("a", "b");
        var beta = await TopicAsync(k, "beta");
        var alpha = await TopicAsync(k, "Alpha");
        await TopicAsync(k, "old", state: "archived");
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", beta.Id, "owner"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "b", beta.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", alpha.Id, "tag"), Ct);

        var all = await k.ListTopicsAsync(Me, null, Ct);
        Assert.Equal([("Alpha", 1), ("beta", 2), ("old", 0)], all.Select(t => (t.Topic.Name, t.ItemCount)));
        Assert.Equal(["Alpha", "beta"], (await k.ListTopicsAsync(Me, "active", Ct)).Select(t => t.Topic.Name));
        Assert.Empty(await k.ListTopicsAsync(Other, null, Ct));
    }

    [Fact]
    public async Task The_topics_of_one_item_are_the_owners_in_all_states_in_the_order_of_the_topic_list()
    {
        var k = await StoreWithItemsAsync("none", "one", "three");
        var beta = await TopicAsync(k, "beta");
        var alpha = await TopicAsync(k, "Alpha", state: "proposed");
        var old = await TopicAsync(k, "old", state: "archived");
        var theirs = await TopicAsync(k, "theirs", Other);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "one", beta.Id, "owner"), Ct);
        foreach (var topic in new[] { old, beta, alpha })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "three", topic.Id, "model"), Ct);
        }

        await k.AddLinkAsync(Other, new KnowledgeLink("item-topic", "three", theirs.Id, "model"), Ct);

        Assert.Empty(await k.ListTopicsOfItemAsync(Me, "none", Ct));
        Assert.Empty(await k.ListTopicsOfItemAsync(Me, "unknown", Ct));
        Assert.Equal([new ItemTopic(beta.Id, "beta")], await k.ListTopicsOfItemAsync(Me, "one", Ct));
        Assert.Equal([new ItemTopic(alpha.Id, "Alpha"), new ItemTopic(beta.Id, "beta"), new ItemTopic(old.Id, "old")], await k.ListTopicsOfItemAsync(Me, "three", Ct));
        Assert.Equal([new ItemTopic(theirs.Id, "theirs")], await k.ListTopicsOfItemAsync(Other, "three", Ct));
    }

    [Fact]
    public async Task Topic_items_come_in_parts_newest_first_and_each_one_once_when_one_joins_between_two_parts()
    {
        var k = await StoreWithItemsAsync("a", "b", "c", "d", "e", "late");
        var topic = await TopicAsync(k, "parts");
        foreach (var id in new[] { "c", "a", "e", "b", "d" })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", id, topic.Id, "owner"), Ct);
        }

        var first = await k.ListTopicItemsAsync(Me, topic.Id, null, 2, Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "late", topic.Id, "owner"), Ct);
        var second = await k.ListTopicItemsAsync(Me, topic.Id, first.ContinuationToken, 2, Ct);
        var third = await k.ListTopicItemsAsync(Me, topic.Id, second.ContinuationToken, 2, Ct);

        Assert.Equal(["d", "b"], first.Items.Select(i => i.Id));
        Assert.Equal(["e", "a"], second.Items.Select(i => i.Id));
        Assert.Equal(["c"], third.Items.Select(i => i.Id));
        Assert.Null(third.ContinuationToken);
        Assert.Equal((5, 6), (first.Total, second.Total));
        Assert.Null((await k.ListTopicItemsAsync(Me, topic.Id, null, 6, Ct)).ContinuationToken);
        Assert.Equal(["c", "a", "e", "b", "d", "late"], await k.ListTopicItemIdsAsync(Me, topic.Id, Ct));
        Assert.Empty(await k.ListTopicItemIdsAsync(Other, topic.Id, Ct));
        Assert.Equal(0, (await k.ListTopicItemsAsync(Other, topic.Id, null, 2, Ct)).Total);
        foreach (var bad in new[] { "x", "-1", "" })
        {
            await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => k.ListTopicItemsAsync(Me, topic.Id, bad, 2, Ct));
        }
    }

    [Fact]
    public async Task The_items_of_a_topic_that_name_an_entity_come_in_parts_newest_first()
    {
        var k = await StoreWithItemsAsync("a", "b", "c", "d", "e", "outside");
        var topic = await TopicAsync(k, "named");
        var book = await k.UpsertEntityAsync(Me, "book", "a book", [], Ct);
        var other = await k.UpsertEntityAsync(Me, "book", "another", [], Ct);
        foreach (var id in new[] { "c", "a", "e", "b", "d" })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", id, topic.Id, "owner"), Ct);
        }

        foreach (var id in new[] { "a", "b", "d", "outside" })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", id, book.Id, "model"), Ct);
        }

        await k.AddLinkAsync(Me, new KnowledgeLink(KnowledgeModel.CreatedBy, "d", book.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink(KnowledgeModel.CreatedBy, "e", book.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "c", other.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("same-as", other.Id, book.Id, "model"), Ct);

        var first = await k.ListEntityTopicItemsAsync(Me, topic.Id, book.Id, null, 3, Ct);
        var second = await k.ListEntityTopicItemsAsync(Me, topic.Id, book.Id, first.ContinuationToken, 3, Ct);

        Assert.Equal(["d", "b", "e"], first.Items.Select(i => i.Id));
        Assert.Equal(["a"], second.Items.Select(i => i.Id));
        Assert.Null(second.ContinuationToken);
        Assert.Equal((4, 4), (first.Total, second.Total));
        Assert.Null((await k.ListEntityTopicItemsAsync(Me, topic.Id, book.Id, null, 4, Ct)).ContinuationToken);
        Assert.Equal(0, (await k.ListEntityTopicItemsAsync(Other, topic.Id, book.Id, null, 3, Ct)).Total);
        Assert.Empty((await k.ListEntityTopicItemsAsync(Me, topic.Id, "unknown", null, 3, Ct)).Items);
        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => k.ListEntityTopicItemsAsync(Me, topic.Id, book.Id, "x", 3, Ct));

        Assert.True(await k.MergeEntityAsync(Me, other.Id, book.Id, Ct));
        Assert.Equal(["d", "b", "e", "a", "c"], (await k.ListEntityTopicItemsAsync(Me, topic.Id, book.Id, null, 10, Ct)).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Another_owner_cannot_read_or_change_a_topic()
    {
        var k = await StoreWithItemsAsync();
        var topic = await TopicAsync(k, "mine");

        Assert.Null(await k.GetTopicAsync(Other, topic.Id, Ct));
        Assert.Null(await k.GetTopicAsync(new KnowledgeOwner("google", "1"), topic.Id, Ct));
        Assert.False(await k.SetDigestAsync(Other, topic.Id, "x", null, null, Ct));
        Assert.False(await k.SetTopicStateAsync(Other, topic.Id, "archived", Ct));
        Assert.Equal(("active", null), ((await k.GetTopicAsync(Me, topic.Id, Ct))!.State, (await k.GetTopicAsync(Me, topic.Id, Ct))!.Digest));
    }

    [Fact]
    public async Task Invalid_states_types_and_kinds_are_refused()
    {
        var k = await StoreWithItemsAsync("a");
        var topic = await TopicAsync(k, "t");
        await Assert.ThrowsAsync<ArgumentException>(() => k.CreateTopicAsync(Me, "x", "topic", "deleted", null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.CreateTopicAsync(Me, "x", "area", "active", null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.CreateTopicAsync(Me, " ", "topic", "active", null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.SetTopicStateAsync(Me, topic.Id, "deleted", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.UpsertEntityAsync(Me, "animal", "x", [], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.AddLinkAsync(Me, new KnowledgeLink("friend", "a", topic.Id, "owner"), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", topic.Id, "robot"), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => k.NeighboursAsync(Me, "topic", topic.Id, 3, Ct));
    }

    [Fact]
    public async Task Upserting_an_entity_matches_name_and_aliases_without_case_and_collects_aliases()
    {
        var k = await StoreWithItemsAsync();
        var first = await k.UpsertEntityAsync(Me, "person", "Martin Fowler", ["Fowler"], Ct);
        var again = await k.UpsertEntityAsync(Me, "person", "martin FOWLER", ["M. Fowler", "fowler"], Ct);
        var byAlias = await k.UpsertEntityAsync(Me, "person", "FOWLER", [], Ct);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(first.Id, byAlias.Id);
        Assert.Equal(["Fowler", "M. Fowler"], byAlias.Aliases);
        Assert.Equal("Martin Fowler", byAlias.Name);
    }

    [Fact]
    public async Task The_same_name_is_a_different_entity_for_another_type_or_owner()
    {
        var k = await StoreWithItemsAsync();
        var person = await k.UpsertEntityAsync(Me, "person", "Mercury", [], Ct);
        var concept = await k.UpsertEntityAsync(Me, "concept", "Mercury", [], Ct);
        var theirs = await k.UpsertEntityAsync(Other, "person", "Mercury", [], Ct);

        Assert.Equal(3, new[] { person.Id, concept.Id, theirs.Id }.Distinct().Count());
        Assert.Null(await k.GetEntityAsync(Other, person.Id, Ct));
    }

    [Fact]
    public async Task A_merged_entity_resolves_to_its_target_and_is_never_deleted()
    {
        var k = await StoreWithItemsAsync("a", "b");
        var topic = await TopicAsync(k, "t");
        var from = await k.UpsertEntityAsync(Me, "organisation", "Acme Corp", ["Acme"], Ct);
        var into = await k.UpsertEntityAsync(Me, "organisation", "ACME Corporation", [], Ct);
        var claim = (await k.AddClaimAsync(Me, "a", "Acme ships", null, from.Id, Ct))!;
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", from.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", into.Id, "owner"), Ct); // equal after the merge
        await k.AddLinkAsync(Me, new KnowledgeLink("entity-topic", from.Id, topic.Id, "model"), Ct);

        Assert.False(await k.MergeEntityAsync(Other, from.Id, into.Id, Ct));
        Assert.False(await k.MergeEntityAsync(Me, from.Id, from.Id, Ct));
        Assert.True(await k.MergeEntityAsync(Me, from.Id, into.Id, Ct));

        var resolved = (await k.GetEntityAsync(Me, from.Id, Ct))!;
        Assert.Equal(into.Id, resolved.Id);
        Assert.Equal(["Acme", "Acme Corp"], resolved.Aliases);
        Assert.Equal(into.Id, (await k.UpsertEntityAsync(Me, "organisation", "acme", [], Ct)).Id);
        Assert.Equal(into.Id, (await k.UpsertEntityAsync(Me, "organisation", "Acme Corp", [], Ct)).Id);
        Assert.Equal([into.Id], (await k.FindEntityCandidatesAsync(Me, "ac", 10, Ct)).Select(e => e.Id));
        Assert.Equal(claim.Id, (await k.ListClaimsAsync(Me, "a", Ct)).Single().Id);
        Assert.Equal(into.Id, (await k.ListClaimsAsync(Me, "a", Ct)).Single().SubjectEntityId);
        // Links moved to the target; the two item links merged into one.
        Assert.Equal([("entity", into.Id, 1)], (await k.NeighboursAsync(Me, "item", "a", 1, Ct)).Select(n => (n.Type, n.Id, n.Depth)));
        Assert.Equal([("entity", into.Id, 1)], (await k.NeighboursAsync(Me, "topic", topic.Id, 1, Ct)).Select(n => (n.Type, n.Id, n.Depth)));
        // A link to the old id resolves to the target and is a duplicate.
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", from.Id, "owner"), Ct));
    }

    [Fact]
    public async Task Merging_needs_two_known_entities_of_one_type()
    {
        var k = await StoreWithItemsAsync();
        var person = await k.UpsertEntityAsync(Me, "person", "A", [], Ct);
        var concept = await k.UpsertEntityAsync(Me, "concept", "B", [], Ct);

        Assert.False(await k.MergeEntityAsync(Me, person.Id, concept.Id, Ct));
        Assert.False(await k.MergeEntityAsync(Me, person.Id, "nope", Ct));
        Assert.Equal(person.Id, (await k.GetEntityAsync(Me, person.Id, Ct))!.Id);
    }

    [Fact]
    public async Task Candidates_match_a_name_or_alias_prefix_without_case_by_name_and_stay_with_the_owner()
    {
        var k = await StoreWithItemsAsync();
        await k.UpsertEntityAsync(Me, "person", "Grace Hopper", ["Amazing Grace"], Ct);
        await k.UpsertEntityAsync(Me, "concept", "graph theory", [], Ct);
        await k.UpsertEntityAsync(Me, "concept", "Monad", [], Ct);
        await k.UpsertEntityAsync(Other, "concept", "Grape", [], Ct);

        Assert.Equal(["Grace Hopper", "graph theory"], (await k.FindEntityCandidatesAsync(Me, "GRA", 10, Ct)).Select(e => e.Name));
        Assert.Equal(["Grace Hopper"], (await k.FindEntityCandidatesAsync(Me, "amaz", 10, Ct)).Select(e => e.Name));
        Assert.Equal(["Grace Hopper"], (await k.FindEntityCandidatesAsync(Me, "gra", 1, Ct)).Select(e => e.Name));
        Assert.Empty(await k.FindEntityCandidatesAsync(Me, "race", 10, Ct)); // a prefix, not a substring
        Assert.Empty(await k.FindEntityCandidatesAsync(Me, "100%", 10, Ct));
    }

    [Fact]
    public async Task A_claim_always_has_its_item_and_belongs_to_the_owner()
    {
        var k = await StoreWithItemsAsync("a");
        var entity = await k.UpsertEntityAsync(Me, "project", "FreeRange", [], Ct);
        var theirs = await k.UpsertEntityAsync(Other, "project", "FreeRange", [], Ct);

        var claim = (await k.AddClaimAsync(Me, "a", "FreeRange uses event sourcing", "uses event sourcing", entity.Id, Ct))!;
        Assert.Null(await k.AddClaimAsync(Me, "missing", "x", null, null, Ct));
        Assert.Null(await k.AddClaimAsync(Me, "a", "x", null, theirs.Id, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.AddClaimAsync(Me, "a", " ", null, null, Ct));
        await k.AddClaimAsync(Me, "a", "second", null, null, Ct);

        Assert.Equal(claim, (await k.ListClaimsAsync(Me, "a", Ct)).First());
        Assert.Equal(["FreeRange uses event sourcing", "second"], (await k.ListClaimsAsync(Me, "a", Ct)).Select(c => c.Text));
        Assert.Empty(await k.ListClaimsAsync(Other, "a", Ct));
    }

    [Fact]
    public async Task Deleting_the_item_deletes_its_claims_and_the_links_it_is_evidence_for()
    {
        var k = await StoreWithItemsAsync("a", "b");
        var topic = await TopicAsync(k, "t");
        await k.AddClaimAsync(Me, "a", "x", null, null, Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "b", topic.Id, "model", SourceItemId: "a"), Ct);
        Assert.Single(await k.NeighboursAsync(Me, "topic", topic.Id, 1, Ct));
        Assert.True(await items.DeleteAsync(UnownedScope, "a", Ct));

        Assert.Empty(await k.ListClaimsAsync(Me, "a", Ct));
        Assert.Empty(await k.NeighboursAsync(Me, "topic", topic.Id, 1, Ct));
    }

    [Fact]
    public async Task A_link_is_added_once_and_needs_known_nodes_of_the_owner()
    {
        var k = await StoreWithItemsAsync("a");
        var topic = await TopicAsync(k, "t");
        var theirs = await TopicAsync(k, "t", Other);

        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", topic.Id, "owner", Confidence: 0.9), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", topic.Id, "model"), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "missing", topic.Id, "owner"), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", "nope", "owner"), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", theirs.Id, "owner"), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", topic.Id + "x", "owner", SourceItemId: "missing"), Ct));
        Assert.True(await k.AddLinkAsync(Other, new KnowledgeLink("item-topic", "a", theirs.Id, "owner"), Ct));
    }

    [Fact]
    public async Task Neighbours_reach_two_links_in_both_directions_nearest_first()
    {
        // item a -- topic t1 -- topic t2 -- entity e ; item b -- t2 ; item c -- entity e ; item d is alone.
        var k = await StoreWithItemsAsync("a", "b", "c", "d");
        var t1 = await TopicAsync(k, "t1");
        var t2 = await TopicAsync(k, "t2");
        var e = await k.UpsertEntityAsync(Me, "concept", "E", [], Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", t1.Id, "owner"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("related", t1.Id, t2.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "b", t2.Id, "tag"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("entity-topic", e.Id, t2.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "c", e.Id, "model"), Ct);

        Assert.Equal([("topic", t1.Id, 1), ("topic", t2.Id, 2)], (await k.NeighboursAsync(Me, "item", "a", 2, Ct)).Select(n => (n.Type, n.Id, n.Depth)));
        Assert.Equal([("topic", t1.Id, 1)], (await k.NeighboursAsync(Me, "item", "a", 1, Ct)).Select(n => (n.Type, n.Id, n.Depth)));
        var fromT2 = await k.NeighboursAsync(Me, "topic", t2.Id, 2, Ct);
        Assert.Equal(
            new[] { ("entity", e.Id, 1), ("item", "b", 1), ("topic", t1.Id, 1), ("item", "a", 2), ("item", "c", 2) }.OrderBy(n => n.Item3).ThenBy(n => n.Item1, StringComparer.Ordinal).ThenBy(n => n.Item2, StringComparer.Ordinal),
            fromT2.Select(n => (n.Type, n.Id, n.Depth)));
        Assert.Empty(await k.NeighboursAsync(Me, "item", "d", 2, Ct));
        Assert.Empty(await k.NeighboursAsync(Other, "item", "a", 2, Ct));
    }

    [Fact]
    public async Task Neighbours_of_many_nodes_are_the_neighbours_of_each_node_alone()
    {
        var k = await StoreWithItemsAsync("a", "b", "c", "d");
        var t1 = await TopicAsync(k, "t1");
        var t2 = await TopicAsync(k, "t2");
        var theirs = await TopicAsync(k, "t1", Other);
        var first = await k.UpsertEntityAsync(Me, "concept", "First", [], Ct);
        var second = await k.UpsertEntityAsync(Me, "concept", "Second", [], Ct);
        var last = await k.UpsertEntityAsync(Me, "concept", "Last", [], Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", t1.Id, "owner"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "b", t1.Id, "owner"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "b", t2.Id, "owner"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("related", t1.Id, t1.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("related", t1.Id, t2.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("related", t2.Id, t1.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", first.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "c", second.Id, "model"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("entity-topic", last.Id, t1.Id, "model"), Ct);
        await k.AddLinkAsync(Other, new KnowledgeLink("item-topic", "a", theirs.Id, "owner"), Ct);
        Assert.True(await k.MergeEntityAsync(Me, first.Id, second.Id, Ct));
        Assert.True(await k.MergeEntityAsync(Me, second.Id, last.Id, Ct));

        foreach (var owner in new[] { Me, Other })
        {
            foreach (var (type, ids) in new (string, string[])[]
            {
                (KnowledgeModel.Item, ["a", "b", "c", "d", "a", "missing"]),
                (KnowledgeModel.Topic, [t1.Id, t2.Id, theirs.Id, "missing"]),
                (KnowledgeModel.Entity, [first.Id, second.Id, last.Id, "missing"]),
            })
            {
                var all = await k.NeighboursOfAsync(owner, type, ids, Ct);

                Assert.Equal(ids.Distinct().Order(), all.Keys.Order());
                foreach (var id in ids)
                {
                    Assert.Equal(await k.NeighboursAsync(owner, type, id, 1, Ct), all[id]);
                }
            }
        }

        Assert.NotEmpty((await k.NeighboursOfAsync(Me, KnowledgeModel.Entity, [first.Id], Ct))[first.Id]);
        Assert.Empty(await k.NeighboursOfAsync(Me, KnowledgeModel.Item, [], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => k.NeighboursOfAsync(Me, "claim", ["a"], Ct));
    }

    [Fact]
    public async Task Neighbours_and_entities_of_more_than_1000_ids_are_all_there()
    {
        var k = await StoreWithItemsAsync("a");
        var topic = await TopicAsync(k, "t");
        var entity = await k.UpsertEntityAsync(Me, "concept", "E", [], Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "a", topic.Id, "owner"), Ct);
        await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", entity.Id, "model"), Ct);
        var unknown = Enumerable.Range(0, 999).Select(i => "none" + i).ToList();

        // "a" and the entity are the first and the last of 1,001 ids.
        var items = await k.NeighboursOfAsync(Me, KnowledgeModel.Item, [.. unknown, "none999", "a"], Ct);
        var entities = await k.GetEntitiesAsync(Me, [.. unknown, "none999", entity.Id], Ct);

        Assert.Equal(1001, items.Count);
        Assert.Equal([entity.Id, topic.Id], items["a"].Select(n => n.Id));
        Assert.Equal([entity.Id], entities.Keys);
    }

    [Fact]
    public async Task Many_entities_are_each_as_one_entity_alone()
    {
        var k = await StoreWithItemsAsync();
        var first = await k.UpsertEntityAsync(Me, "project", "First", ["zeta", "Alpha"], Ct);
        var second = await k.UpsertEntityAsync(Me, "project", "Second", [], Ct);
        var last = await k.UpsertEntityAsync(Me, "project", "Last", ["End"], Ct);
        var theirs = await k.UpsertEntityAsync(Other, "project", "First", [], Ct);
        await k.SetEntityCheckAsync(Me, last.Id, "https://github.com/acme/last", EntityStatus.Confirmed, Ct);
        Assert.True(await k.MergeEntityAsync(Me, first.Id, second.Id, Ct));
        Assert.True(await k.MergeEntityAsync(Me, second.Id, last.Id, Ct));
        string[] ids = [first.Id, second.Id, last.Id, theirs.Id, "missing", first.Id];

        foreach (var owner in new[] { Me, Other })
        {
            var all = await k.GetEntitiesAsync(owner, ids, Ct);

            foreach (var id in ids)
            {
                var alone = await k.GetEntityAsync(owner, id, Ct);
                Assert.Equal(alone is not null, all.TryGetValue(id, out var found));
                Assert.Equal((alone?.Id, alone?.Name, alone?.Url, alone?.Status, alone?.CheckedAt), (found?.Id, found?.Name, found?.Url, found?.Status, found?.CheckedAt));
                Assert.Equal(alone?.Aliases, found?.Aliases);
            }
        }

        Assert.Equal(last.Id, (await k.GetEntitiesAsync(Me, [first.Id], Ct))[first.Id].Id);
        Assert.Empty(await k.GetEntitiesAsync(Me, [], Ct));
    }

    [Fact]
    public async Task The_last_captured_date_is_of_the_newest_item_of_each_topic_of_one_owner()
    {
        var k = await StoreWithItemsAsync();
        foreach (var (id, day) in new[] { ("a", "03"), ("b", "05"), ("c", "04") })
        {
            await items.CreateIfAbsentAsync(Item(id) with { CapturedAt = $"2026-11-{day}T00:00:00.000Z" }, Ct);
        }

        var topic = await TopicAsync(k, "t1");
        var other = await TopicAsync(k, "t2");
        await TopicAsync(k, "empty");
        foreach (var id in new[] { "b", "a" })
        {
            await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", id, topic.Id, "owner"), Ct);
        }

        await k.AddLinkAsync(Me, new KnowledgeLink("item-topic", "c", other.Id, "owner"), Ct);

        var last = await k.ListLastCapturedAtAsync(Me, Ct);

        Assert.Equal(
            new[] { (topic.Id, "2026-11-05T00:00:00.000Z"), (other.Id, "2026-11-04T00:00:00.000Z") }.OrderBy(x => x.Item1, StringComparer.Ordinal),
            last.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => (x.Key, x.Value)));
        Assert.Empty(await k.ListLastCapturedAtAsync(Other, Ct));
    }

    private static async Task<IEnumerable<(string, string)>> EdgesAsync(IKnowledgeStore k, KnowledgeOwner owner, params string[] ids) =>
        (await k.ListItemEdgesAsync(owner, ids, Ct)).Select(e => (e.FromId, e.ToId));

    private static KnowledgeLink Mention(string from, string to) => new(KnowledgeModel.Mentions, from, to, "model");

    [Fact]
    public async Task An_edge_between_items_is_added_once_and_listed_from_either_end_oldest_first()
    {
        var k = await StoreWithItemsAsync("a", "b", "c", "d");

        Assert.True(await k.AddLinkAsync(Me, Mention("b", "c"), Ct));
        Assert.False(await k.AddLinkAsync(Me, Mention("b", "c"), Ct));
        Assert.True(await k.AddLinkAsync(Me, Mention("a", "b"), Ct));
        Assert.False(await k.AddLinkAsync(Me, Mention("a", "missing"), Ct));
        Assert.False(await k.AddLinkAsync(Me, Mention("missing", "a"), Ct));

        Assert.Equal([("b", "c")], await EdgesAsync(k, Me, "c"));
        Assert.Equal([("b", "c"), ("a", "b")], await EdgesAsync(k, Me, "b"));
        Assert.Equal([("b", "c"), ("a", "b")], await EdgesAsync(k, Me, "a", "b", "c"));
        Assert.Empty(await EdgesAsync(k, Me, "d"));
        Assert.Empty(await EdgesAsync(k, Me));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task An_edge_is_not_returned_after_either_item_is_deleted(string deleted)
    {
        var k = await StoreWithItemsAsync("a", "b");
        Assert.True(await k.AddLinkAsync(Me, Mention("a", "b"), Ct));

        await items.DeleteAsync(UnownedScope, deleted, Ct);

        Assert.Empty(await EdgesAsync(k, Me, "a", "b"));
    }

    [Fact]
    public async Task An_edge_to_itself_or_to_an_item_of_another_owner_is_refused_and_edges_stay_with_the_owner()
    {
        var (items, k) = await EmptyStoresAsync();
        foreach (var id in new[] { "a", "b" })
        {
            await items.CreateIfAbsentAsync(Item(id) with { Owner = new ItemOwner(Me.Provider, Me.UserId) }, Ct);
        }

        await items.CreateIfAbsentAsync(Item("theirs") with { Owner = new ItemOwner(Other.Provider, Other.UserId) }, Ct);

        Assert.False(await k.AddLinkAsync(Me, Mention("a", "a"), Ct));
        Assert.False(await k.AddLinkAsync(Me, Mention("a", "theirs"), Ct));
        Assert.False(await k.AddLinkAsync(Me, Mention("theirs", "a"), Ct));
        Assert.False(await k.AddLinkAsync(Other, Mention("a", "b"), Ct));
        Assert.True(await k.AddLinkAsync(Me, Mention("a", "b"), Ct));
        Assert.Empty(await EdgesAsync(k, Other, "a", "b"));
    }

    [Fact]
    public async Task Creator_names_are_by_item_of_the_owner_and_follow_a_merge()
    {
        var (items, k) = await EmptyStoresAsync();
        foreach (var id in new[] { "a", "b", "c" })
        {
            await items.CreateIfAbsentAsync(Item(id), Ct);
        }

        var maker = await k.UpsertEntityAsync(Me, "person", "Maker", [], Ct);
        var target = await k.UpsertEntityAsync(Me, "person", "Target", [], Ct);
        var named = await k.UpsertEntityAsync(Me, "person", "Only named", [], Ct);
        var theirs = await k.UpsertEntityAsync(Other, "person", "Theirs", [], Ct);
        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("created-by", "a", maker.Id, "model", "a"), Ct));
        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "b", named.Id, "model", "b"), Ct));
        Assert.True(await k.AddLinkAsync(Other, new KnowledgeLink("created-by", "c", theirs.Id, "model", "c"), Ct));

        Assert.Equal([("a", "Maker")], (await k.ListCreatorNamesAsync(Me, ["a", "b", "c"], Ct)).Select(p => (p.Key, p.Value)));
        Assert.Empty(await k.ListCreatorNamesAsync(Me, ["b"], Ct));

        Assert.True(await k.MergeEntityAsync(Me, maker.Id, target.Id, Ct));
        Assert.Equal("Target", (await k.ListCreatorNamesAsync(Me, ["a"], Ct))["a"]);
    }

    [Fact]
    public async Task The_creator_of_an_item_has_the_newest_ten_other_items_in_scope()
    {
        var (items, k) = await EmptyStoresAsync();
        var scope = new OwnerScope(new ItemOwner(Me.Provider, Me.UserId), IncludeUnowned: false);
        var maker = await k.UpsertEntityAsync(Me, "person", "Maker", [], Ct);
        var ids = Enumerable.Range(1, 13).Select(i => $"i{i:00}").ToList();
        foreach (var (id, day) in ids.Select((id, i) => (id, i + 1)))
        {
            await items.CreateIfAbsentAsync(Item(id) with
            {
                Owner = scope.Owner, CapturedAt = $"2026-11-{day:00}T00:00:00.000Z", Title = "title " + id, DisplayTitle = id == "i12" ? "shown" : null,
            }, Ct);
            Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("created-by", id, maker.Id, "model", id), Ct));
        }

        await items.CreateIfAbsentAsync(Item("none") with { Owner = scope.Owner }, Ct);
        await items.CreateIfAbsentAsync(Item("theirs") with { Owner = new ItemOwner(Other.Provider, Other.UserId) }, Ct);
        var theirs = await k.UpsertEntityAsync(Other, "person", "Maker", [], Ct);
        Assert.True(await k.AddLinkAsync(Other, new KnowledgeLink("created-by", "theirs", theirs.Id, "model", "theirs"), Ct));
        await items.DeleteAsync(scope, "i11", Ct);

        var creator = Assert.IsType<ItemCreator>(await k.GetCreatorAsync(scope, "i13", Ct));

        Assert.Equal("Maker", creator.Name);
        Assert.Equal(["i12", "i10", "i09", "i08", "i07", "i06", "i05", "i04", "i03", "i02"], creator.Items.Select(i => i.Id));
        Assert.Equal(new CreatorItem("i12", "shown", "https://example.com/i12", "web", "Maker", "2026-11-12T00:00:00.000Z"), creator.Items[0]);
        Assert.Equal("title i10", creator.Items[1].Title);
        Assert.Null(await k.GetCreatorAsync(scope, "none", Ct));
        Assert.Null(await k.GetCreatorAsync(scope, "theirs", Ct));

        var target = await k.UpsertEntityAsync(Me, "person", "Target", [], Ct);
        Assert.True(await k.MergeEntityAsync(Me, maker.Id, target.Id, Ct));
        Assert.Equal("Target", (await k.GetCreatorAsync(scope, "i01", Ct))!.Name);
    }

    [Fact]
    public async Task Removing_links_keeps_the_kept_target_and_the_other_kinds_and_owners()
    {
        var (items, k) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), Ct);
        var old = await k.UpsertEntityAsync(Me, "person", "Old", [], Ct);
        var kept = await k.UpsertEntityAsync(Me, "person", "Kept", [], Ct);
        var theirs = await k.UpsertEntityAsync(Other, "person", "Old", [], Ct);
        foreach (var id in new[] { old.Id, kept.Id })
        {
            Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("created-by", "a", id, "model", "a"), Ct));
        }

        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", old.Id, "model", "a"), Ct));
        Assert.True(await k.AddLinkAsync(Other, new KnowledgeLink("created-by", "a", theirs.Id, "model", "a"), Ct));

        await k.RemoveLinksAsync(Me, "created-by", "a", kept.Id, Ct);

        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("created-by", "a", kept.Id, "model", "a"), Ct));
        Assert.False(await k.AddLinkAsync(Me, new KnowledgeLink("item-entity", "a", old.Id, "model", "a"), Ct));
        Assert.False(await k.AddLinkAsync(Other, new KnowledgeLink("created-by", "a", theirs.Id, "model", "a"), Ct));
        Assert.True(await k.AddLinkAsync(Me, new KnowledgeLink("created-by", "a", old.Id, "model", "a"), Ct));
    }

    [Fact]
    public async Task Move_to_item_owners_keeps_an_edge_whose_ends_have_the_same_owner()
    {
        var (items, k) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), Ct);
        await items.CreateIfAbsentAsync(Item("b"), Ct);
        Assert.True(await k.AddLinkAsync(Me, Mention("a", "b"), Ct));
        var before = Assert.Single(await k.ListItemEdgesAsync(Me, ["a"], Ct));
        await items.AssignMissingOwnerAsync(new ItemOwner(Other.Provider, Other.UserId), 10, Ct);

        await k.MoveToItemOwnersAsync(Ct);

        Assert.Equal(before, Assert.Single(await k.ListItemEdgesAsync(Other, ["b"], Ct)));
        Assert.Empty(await EdgesAsync(k, Me, "a", "b"));
    }
}
