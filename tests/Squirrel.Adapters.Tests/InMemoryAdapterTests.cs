using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

public class InMemoryCaptureStoreTests
{
    private readonly InMemoryCaptureStore store = new();

    private static CaptureItem Item(string id, string capturedAt, string status = "captured", string sourceType = "web") =>
        new(id, 1, "https://example.com/" + id, null, null, null, sourceType, status, capturedAt, "2026-11-28T00:00:00.000Z", "pwa/1", null, []);

    private async Task<List<string>> AllIds(CaptureQuery query)
    {
        var ids = new List<string>();
        string? token = null;
        do
        {
            var page = await store.ListAsync(query with { ContinuationToken = token }, CancellationToken.None);
            Assert.True(page.Items.Count <= query.PageSize);
            ids.AddRange(page.Items.Select(i => i.Id));
            token = page.ContinuationToken;
        }
        while (token is not null);
        return ids;
    }

    [Fact]
    public async Task Create_stores_a_new_item_and_returns_its_status()
    {
        Assert.Equal(new CreateResult(true, "captured"), await store.CreateIfAbsentAsync(Item("a", "2026-11-01T00:00:00.000Z"), CancellationToken.None));
        var page = await store.ListAsync(new CaptureQuery(null, null, null, 50), CancellationToken.None);
        Assert.Equal("https://example.com/a", Assert.Single(page.Items).Url);
        Assert.Null(page.ContinuationToken);
    }

    [Fact]
    public async Task Create_with_an_existing_id_keeps_the_first_item_and_returns_its_status()
    {
        await store.CreateIfAbsentAsync(Item("a", "2026-11-01T00:00:00.000Z", status: "summarised"), CancellationToken.None);

        var result = await store.CreateIfAbsentAsync(Item("a", "2026-11-02T00:00:00.000Z"), CancellationToken.None);

        Assert.Equal(new CreateResult(false, "summarised"), result);
        var page = await store.ListAsync(new CaptureQuery(null, null, null, 50), CancellationToken.None);
        Assert.Equal("2026-11-01T00:00:00.000Z", Assert.Single(page.Items).CapturedAt);
    }

    [Fact]
    public async Task List_is_newest_first_and_filters_by_status_and_source_type()
    {
        await store.CreateIfAbsentAsync(Item("old", "2026-11-01T00:00:00.000Z", sourceType: "github"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("new", "2026-11-03T00:00:00.000Z", sourceType: "github"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("mid", "2026-11-02T00:00:00.000Z", status: "failed"), CancellationToken.None);

        Assert.Equal(["new", "mid", "old"], await AllIds(new CaptureQuery(null, null, null, 50)));
        Assert.Equal(["new", "old"], await AllIds(new CaptureQuery(null, "github", null, 50)));
        Assert.Equal(["mid"], await AllIds(new CaptureQuery("failed", null, null, 50)));
        Assert.Equal(["mid"], await AllIds(new CaptureQuery("failed", "web", null, 50)));
        Assert.Empty(await AllIds(new CaptureQuery("failed", "github", null, 50)));
    }

    [Fact]
    public async Task Pages_cover_every_item_once_also_with_equal_captured_at()
    {
        foreach (var (id, day) in new[] { ("b", 1), ("a", 1), ("c", 3), ("e", 5), ("d", 4) })
        {
            await store.CreateIfAbsentAsync(Item(id, $"2026-11-0{day}T00:00:00.000Z"), CancellationToken.None);
        }

        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(new CaptureQuery(null, null, null, 2)));
        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(new CaptureQuery(null, null, null, 1)));
        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(new CaptureQuery(null, null, null, 5)));
    }

    [Fact]
    public async Task Last_full_page_has_no_token()
    {
        await store.CreateIfAbsentAsync(Item("a", "2026-11-01T00:00:00.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", "2026-11-02T00:00:00.000Z"), CancellationToken.None);

        var page = await store.ListAsync(new CaptureQuery(null, null, null, 2), CancellationToken.None);

        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.ContinuationToken);
    }

    [Fact]
    public async Task A_new_item_does_not_shift_the_next_page()
    {
        await store.CreateIfAbsentAsync(Item("a", "2026-11-01T00:00:00.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", "2026-11-02T00:00:00.000Z"), CancellationToken.None);
        var first = await store.ListAsync(new CaptureQuery(null, null, null, 1), CancellationToken.None);

        await store.CreateIfAbsentAsync(Item("c", "2026-11-03T00:00:00.000Z"), CancellationToken.None);
        var second = await store.ListAsync(new CaptureQuery(null, null, null, 1) with { ContinuationToken = first.ContinuationToken }, CancellationToken.None);

        Assert.Equal("b", Assert.Single(first.Items).Id);
        Assert.Equal("a", Assert.Single(second.Items).Id);
        Assert.Null(second.ContinuationToken);
    }

    [Fact]
    public async Task Parallel_creates_with_one_id_create_it_once()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ =>
            Task.Run(() => store.CreateIfAbsentAsync(Item("same", "2026-11-01T00:00:00.000Z"), CancellationToken.None))));

        Assert.Single(results, r => r.Created);
    }

    [Fact]
    public async Task Parallel_creates_with_different_ids_keep_every_item()
    {
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
            Task.Run(() => store.CreateIfAbsentAsync(Item(i.ToString("D3"), "2026-11-01T00:00:00.000Z"), CancellationToken.None))));

        Assert.Equal(200, (await AllIds(new CaptureQuery(null, null, null, 100))).Distinct().Count());
    }
}

public class InMemoryProcessingQueueTests
{
    [Fact]
    public async Task Keeps_messages_in_order()
    {
        var queue = new InMemoryProcessingQueue();
        await queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Captured), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("b", ProcessingReason.Sweep), CancellationToken.None);

        Assert.Equal([new ProcessingMessage("a", "captured"), new ProcessingMessage("b", "sweep")], queue.Messages);
    }

    [Fact]
    public async Task Parallel_enqueues_keep_every_message()
    {
        var queue = new InMemoryProcessingQueue();
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i =>
            Task.Run(() => queue.EnqueueAsync(new ProcessingMessage(i.ToString(), ProcessingReason.Captured), CancellationToken.None))));

        Assert.Equal(200, queue.Messages.Select(m => m.ItemId).Distinct().Count());
    }
}
