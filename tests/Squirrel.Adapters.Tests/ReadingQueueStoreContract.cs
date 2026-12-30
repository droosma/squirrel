using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared ReadingQueueStore suite (D104, docs/pipeline-contract.md "Reading queue"). Every adapter passes it.</summary>
public abstract class ReadingQueueStoreContract
{
    /// <summary>The stores of one empty deployment. The queue store under test takes queuedAt from <paramref name="time"/>.</summary>
    protected abstract Task<QueueStores> EmptyStoresAsync(TimeProvider time);

    protected sealed record QueueStores(ICaptureStore Items, IKnowledgeStore Knowledge, IReadingQueueStore Queue);

    private static readonly ItemOwner OwnerA = new("test", "a");

    private static readonly ItemOwner OwnerB = new("test", "b");

    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly FakeClock clock = new();

    private Task<QueueStores> StoresAsync() => EmptyStoresAsync(clock);

    private static CaptureItem Item(string id, string status = "summarised", IReadOnlyList<string>? tags = null) =>
        new(id, 2, "https://example.com/" + id, "Title " + id, null, null, "web", status, "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z",
            "pwa/1", "Summary " + id, [], tags ?? [], null, "2026-12-01T00:00:00.000Z", DisplayTitle: "Display " + id)
        {
            Owner = OwnerA,
        };

    /// <summary>Stores the item and queues it for owner A, one minute after the entry before it.</summary>
    private async Task QueueAsync(QueueStores stores, CaptureItem item)
    {
        await stores.Items.CreateIfAbsentAsync(item, Ct);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(await stores.Queue.AddAsync(OwnerA, item.Id, Ct));
    }

    private static QueueQuery Query(string sort = QueueQuery.Newest, string? topicId = null, string? tag = null, string? token = null, int pageSize = 50) =>
        new(sort, topicId, tag, token, pageSize);

    private static async Task<IEnumerable<string>> IdsAsync(QueueStores stores, QueueQuery? query = null, ItemOwner? owner = null) =>
        (await stores.Queue.ListAsync(owner ?? OwnerA, query ?? Query(), Ct)).Items.Select(entry => entry.Id);

    [Fact]
    public async Task A_settled_item_that_was_added_is_listed_with_its_fields()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("one", tags: ["books"]));

        var page = await stores.Queue.ListAsync(OwnerA, Query(), Ct);

        var entry = Assert.Single(page.Items);
        Assert.Equal(("one", "Title one", "Display one", "web", "Summary one"), (entry.Id, entry.Title, entry.DisplayTitle, entry.SourceType, entry.Summary));
        Assert.Equal(["books"], entry.Tags);
        Assert.Equal("2026-12-02T12:01:00.000Z", entry.QueuedAt);
        Assert.Null(entry.Estimate);
        Assert.Null(page.ContinuationToken);
    }

    [Fact]
    public async Task Adding_if_missing_inserts_once_and_leaves_an_existing_entry_as_it_is()
    {
        var stores = await StoresAsync();
        await stores.Items.CreateIfAbsentAsync(Item("one"), Ct);

        Assert.True(await stores.Queue.AddIfMissingAsync(OwnerA, "one", Ct));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.False(await stores.Queue.AddIfMissingAsync(OwnerA, "one", Ct));
        Assert.Equal("2026-12-02T12:00:00.000Z", Assert.Single((await stores.Queue.ListAsync(OwnerA, Query(), Ct)).Items).QueuedAt);

        await stores.Queue.MarkDoneAsync(OwnerA, "one", Ct);
        Assert.False(await stores.Queue.AddIfMissingAsync(OwnerA, "one", Ct));
        Assert.Empty(await IdsAsync(stores));
    }

    [Fact]
    public async Task Adding_if_missing_an_item_that_does_not_exist_returns_false()
    {
        var stores = await StoresAsync();

        Assert.False(await stores.Queue.AddIfMissingAsync(OwnerA, "missing", Ct));
    }

    [Fact]
    public async Task Adding_an_item_that_does_not_exist_returns_false()
    {
        var stores = await StoresAsync();

        Assert.False(await stores.Queue.AddAsync(OwnerA, "missing", Ct));
        Assert.Equal(0, await stores.Queue.SetEstimateAsync("missing", new ReadingEstimate(60, "read"), Ct));
    }

    [Theory]
    [InlineData("captured", false)]
    [InlineData("processing", false)]
    [InlineData("summarised", true)]
    [InlineData("processed", true)]
    [InlineData("needs-extractor", true)]
    [InlineData("failed", true)]
    [InlineData("blocked-auth", true)]
    [InlineData("blocked-quota", true)]
    public async Task Only_a_settled_item_is_listed(string status, bool listed)
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("one", status));

        Assert.Equal(listed ? ["one"] : [], await IdsAsync(stores));
    }

    [Fact]
    public async Task A_done_entry_is_gone_and_adding_it_again_brings_it_back_with_its_time_and_estimate()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("one"));
        var estimate = new ReadingEstimate(120, "read");
        await stores.Queue.SetEstimateAsync("one", estimate, Ct);
        var queuedAt = Assert.Single((await stores.Queue.ListAsync(OwnerA, Query(), Ct)).Items).QueuedAt;

        Assert.True(await stores.Queue.MarkDoneAsync(OwnerA, "one", Ct));
        Assert.Empty(await IdsAsync(stores));
        Assert.False(await stores.Queue.MarkDoneAsync(OwnerA, "one", Ct));

        clock.Now += TimeSpan.FromHours(1);
        Assert.True(await stores.Queue.AddAsync(OwnerA, "one", Ct));

        var entry = Assert.Single((await stores.Queue.ListAsync(OwnerA, Query(), Ct)).Items);
        Assert.Equal((queuedAt, estimate), (entry.QueuedAt, entry.Estimate));
    }

    [Fact]
    public async Task The_states_of_items_are_the_owners_unread_and_done_entries_with_their_estimate()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("unread"));
        await QueueAsync(stores, Item("done", "captured"));
        await stores.Items.CreateIfAbsentAsync(Item("never"), Ct);
        await stores.Queue.SetEstimateAsync("done", new ReadingEstimate(120, "read"), Ct);
        await stores.Queue.MarkDoneAsync(OwnerA, "done", Ct);

        var states = await stores.Queue.StatesAsync(OwnerA, ["unread", "done", "never", "missing"], Ct);

        Assert.Equal(["done", "unread"], states.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new QueueState(true, null), states["unread"]);
        Assert.Equal(new QueueState(false, new ReadingEstimate(120, "read")), states["done"]);
        Assert.Empty(await stores.Queue.StatesAsync(new ItemOwner("test", "other"), ["unread", "done"], Ct));
        Assert.Empty(await stores.Queue.StatesAsync(OwnerA, [], Ct));
    }

    [Fact]
    public async Task Another_owner_does_not_see_or_change_the_entry()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("one"));

        Assert.Empty(await IdsAsync(stores, owner: OwnerB));
        Assert.False(await stores.Queue.MarkDoneAsync(OwnerB, "one", Ct));
        Assert.Equal(["one"], await IdsAsync(stores));
    }

    [Fact]
    public async Task Deleting_the_item_deletes_its_entries_also_when_the_item_is_stored_again()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("one"));
        Assert.True(await stores.Queue.AddAsync(OwnerB, "one", Ct));

        Assert.True(await stores.Items.DeleteAsync(new OwnerScope(OwnerA, IncludeUnowned: false), "one", Ct));
        await stores.Items.CreateIfAbsentAsync(Item("one"), Ct);

        Assert.Empty(await IdsAsync(stores));
        Assert.Empty(await IdsAsync(stores, owner: OwnerB));
        Assert.Equal(0, await stores.Queue.SetEstimateAsync("one", new ReadingEstimate(60, "read"), Ct));
    }

    [Theory]
    [InlineData(QueueQuery.Newest, new[] { "c", "a", "b" })]
    [InlineData(QueueQuery.Oldest, new[] { "a", "b", "c" })]
    public async Task Entries_sort_by_queuedAt_with_ties_by_id_across_pages(string sort, string[] expected)
    {
        var stores = await StoresAsync();
        // Newest: c is latest; a and b share one queuedAt. Oldest: a and b first, id ascending.
        await stores.Items.CreateIfAbsentAsync(Item("a"), Ct);
        await stores.Items.CreateIfAbsentAsync(Item("b"), Ct);
        Assert.True(await stores.Queue.AddAsync(OwnerA, "b", Ct));
        Assert.True(await stores.Queue.AddAsync(OwnerA, "a", Ct));
        await QueueAsync(stores, Item("c"));

        var seen = new List<string>();
        string? token = null;
        do
        {
            var page = await stores.Queue.ListAsync(OwnerA, Query(sort, token: token, pageSize: 1), Ct);
            seen.AddRange(page.Items.Select(entry => entry.Id));
            token = page.ContinuationToken;
        }
        while (token is not null && seen.Count <= expected.Length);

        Assert.Equal(expected, seen);
    }

    [Fact]
    public async Task The_tag_and_topic_filters_combine_with_and()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("both", tags: ["books"]));
        await QueueAsync(stores, Item("tagged", tags: ["books"]));
        await QueueAsync(stores, Item("in-topic"));
        var knowledgeOwner = new KnowledgeOwner(OwnerA.Provider, OwnerA.UserId);
        var topic = (await stores.Knowledge.CreateTopicAsync(knowledgeOwner, "Databases", "topic", "active", null, null, Ct))!;
        Assert.True(await stores.Knowledge.AddLinkAsync(knowledgeOwner, new KnowledgeLink("item-topic", "both", topic.Id, "owner"), Ct));
        Assert.True(await stores.Knowledge.AddLinkAsync(knowledgeOwner, new KnowledgeLink("item-topic", "in-topic", topic.Id, "owner"), Ct));

        Assert.Equal(["tagged", "both"], await IdsAsync(stores, Query(tag: "books")));
        Assert.Equal(["in-topic", "both"], await IdsAsync(stores, Query(topicId: topic.Id)));
        Assert.Equal(["both"], await IdsAsync(stores, Query(topicId: topic.Id, tag: "books")));
        Assert.Empty(await IdsAsync(stores, Query(topicId: "unknown")));
    }

    [Fact]
    public async Task A_malformed_token_or_a_token_of_another_query_is_invalid()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("one", tags: ["books"]));
        await QueueAsync(stores, Item("two", tags: ["books"]));
        var token = (await stores.Queue.ListAsync(OwnerA, Query(pageSize: 1), Ct)).ContinuationToken;
        Assert.NotNull(token);

        foreach (var query in new[]
        {
            Query(token: "not a token"),
            Query(QueueQuery.Oldest, token: token),
            Query(topicId: "topic", token: token),
            Query(tag: "books", token: token),
        })
        {
            await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => stores.Queue.ListAsync(OwnerA, query, Ct));
        }
    }

    [Fact]
    public async Task An_estimate_is_written_to_every_entry_of_the_item_and_shows_in_the_list()
    {
        var stores = await StoresAsync();
        await QueueAsync(stores, Item("one"));
        Assert.True(await stores.Queue.AddAsync(OwnerB, "one", Ct));
        Assert.True(await stores.Queue.MarkDoneAsync(OwnerB, "one", Ct));
        var estimate = new ReadingEstimate(2520, "watch");

        Assert.Equal(2, await stores.Queue.SetEstimateAsync("one", estimate, Ct));

        Assert.Equal(estimate, Assert.Single((await stores.Queue.ListAsync(OwnerA, Query(), Ct)).Items).Estimate);
        Assert.True(await stores.Queue.AddAsync(OwnerB, "one", Ct));
        Assert.Equal(estimate, Assert.Single((await stores.Queue.ListAsync(OwnerB, Query(), Ct)).Items).Estimate);
    }

    [Fact]
    public async Task The_unread_count_covers_the_unread_settled_entries_of_the_owner_whatever_the_filters_and_the_page()
    {
        var stores = await StoresAsync();
        Assert.Equal(0, (await stores.Queue.ListAsync(OwnerA, Query(), Ct)).UnreadCount);
        await QueueAsync(stores, Item("one", tags: ["books"]));
        await QueueAsync(stores, Item("two"));
        await QueueAsync(stores, Item("three"));
        await QueueAsync(stores, Item("running", "processing"));
        await QueueAsync(stores, Item("new", "captured"));
        await QueueAsync(stores, Item("done"));
        Assert.True(await stores.Queue.MarkDoneAsync(OwnerA, "done", Ct));
        Assert.True(await stores.Queue.AddAsync(OwnerB, "one", Ct));

        var first = await stores.Queue.ListAsync(OwnerA, Query(pageSize: 2), Ct);

        Assert.Equal(3, first.UnreadCount);
        Assert.Equal(3, (await stores.Queue.ListAsync(OwnerA, Query(token: first.ContinuationToken, pageSize: 2), Ct)).UnreadCount);
        Assert.Equal(3, (await stores.Queue.ListAsync(OwnerA, Query(tag: "books"), Ct)).UnreadCount);
        Assert.Equal(3, (await stores.Queue.ListAsync(OwnerA, Query(topicId: "unknown"), Ct)).UnreadCount);
        Assert.Equal(1, (await stores.Queue.ListAsync(OwnerB, Query(), Ct)).UnreadCount);
    }
}
