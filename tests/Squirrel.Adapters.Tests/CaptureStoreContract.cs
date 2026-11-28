using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The shared CaptureStore suite (D28). Every store adapter has one subclass, and every subclass must pass every case.
/// A subclass may skip a case only when the backing service cannot run it, with the reason in the Skip text.
/// </summary>
public abstract class CaptureStoreContract
{
    /// <summary>A store with no items.</summary>
    protected abstract Task<ICaptureStore> EmptyStoreAsync();

    private static CaptureItem Item(string id, string capturedAt, string status = "captured", string sourceType = "web") =>
        new(id, 1, "https://example.com/" + id, null, null, null, sourceType, status, capturedAt, "2026-11-28T00:00:00.000Z", "pwa/1", null, []);

    private static string Day(int day) => $"2026-11-{day:D2}T00:00:00.000Z";

    private static async Task<List<string>> AllIds(ICaptureStore store, CaptureQuery query)
    {
        var ids = new List<string>();
        var token = query.ContinuationToken;
        for (var pages = 0; pages < 50; pages++)
        {
            var page = await store.ListAsync(query with { ContinuationToken = token }, CancellationToken.None);
            Assert.True(page.Items.Count <= query.PageSize, $"A page holds {page.Items.Count} items; the page size is {query.PageSize}.");
            ids.AddRange(page.Items.Select(i => i.Id));
            token = page.ContinuationToken;
            if (token is null)
            {
                return ids;
            }
        }

        throw new InvalidOperationException("The store returned a continuation token on 50 pages.");
    }

    [Fact]
    public async Task Create_stores_a_new_item_with_every_field_and_returns_its_status()
    {
        var store = await EmptyStoreAsync();
        var result = JsonDocument.Parse("""{"books":["Dune"],"count":1}""").RootElement;
        var item = new CaptureItem("a", 1, "https://example.com/a", "title", "text", "note", "web", "summarised", "2026-11-01T10:20:30.456Z",
            "2026-11-01T10:20:31.000Z", "pwa/1", "summary",
            [new CaptureStep("summarise", "ClaudeCodeHeadless", "1", "done", "2026-11-01T10:21:00.000Z", null, result, null)]);

        Assert.Equal(new CreateResult(true, "summarised"), await store.CreateIfAbsentAsync(item, CancellationToken.None));

        var page = await store.ListAsync(new CaptureQuery(null, null, null, 50), CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(item, SquirrelJson.Options), JsonSerializer.Serialize(Assert.Single(page.Items), SquirrelJson.Options));
        Assert.Null(page.ContinuationToken);
    }

    [Fact]
    public async Task Create_with_an_existing_id_keeps_the_first_item_and_returns_its_status()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), status: "summarised"), CancellationToken.None);

        var result = await store.CreateIfAbsentAsync(Item("a", Day(2)), CancellationToken.None);

        Assert.Equal(new CreateResult(false, "summarised"), result);
        var page = await store.ListAsync(new CaptureQuery(null, null, null, 50), CancellationToken.None);
        Assert.Equal(Day(1), Assert.Single(page.Items).CapturedAt);
    }

    [Fact]
    public async Task Parallel_creates_with_one_id_create_it_once_and_the_others_get_its_status()
    {
        var store = await EmptyStoreAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ =>
            Task.Run(() => store.CreateIfAbsentAsync(Item("same", Day(1)), CancellationToken.None))));

        Assert.Single(results, r => r.Created);
        Assert.All(results, r => Assert.Equal("captured", r.Status));
    }

    [Fact]
    public async Task List_is_newest_first_and_filters_by_status_and_source_type()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("old", Day(1), sourceType: "github"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("new", Day(3), sourceType: "github"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("mid", Day(2), status: "failed"), CancellationToken.None);

        Assert.Equal(["new", "mid", "old"], await AllIds(store, new CaptureQuery(null, null, null, 50)));
        Assert.Equal(["new", "old"], await AllIds(store, new CaptureQuery(null, "github", null, 50)));
        Assert.Equal(["mid"], await AllIds(store, new CaptureQuery("failed", null, null, 50)));
        Assert.Equal(["mid"], await AllIds(store, new CaptureQuery("failed", "web", null, 50)));
        Assert.Empty(await AllIds(store, new CaptureQuery("failed", "github", null, 50)));
    }

    [Fact]
    public virtual async Task Pages_cover_every_item_once_in_order_also_with_equal_captured_at_and_filters()
    {
        var store = await EmptyStoreAsync();
        foreach (var (id, day, status) in new[] { ("b", 1, "captured"), ("a", 1, "captured"), ("c", 3, "failed"), ("e", 5, "captured"), ("d", 4, "captured") })
        {
            await store.CreateIfAbsentAsync(Item(id, Day(day), status: status), CancellationToken.None);
        }

        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(store, new CaptureQuery(null, null, null, 1)));
        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(store, new CaptureQuery(null, null, null, 2)));
        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(store, new CaptureQuery(null, null, null, 5)));
        Assert.Equal(["e", "d", "b", "a"], await AllIds(store, new CaptureQuery("captured", null, null, 1)));
    }

    [Fact]
    public virtual async Task A_new_item_does_not_shift_the_next_page()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2)), CancellationToken.None);
        var first = await store.ListAsync(new CaptureQuery(null, null, null, 1), CancellationToken.None);

        await store.CreateIfAbsentAsync(Item("c", Day(3)), CancellationToken.None);
        var rest = await AllIds(store, new CaptureQuery(null, null, first.ContinuationToken, 1));

        Assert.Equal("b", Assert.Single(first.Items).Id);
        Assert.Equal(["a"], rest);
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("bm90LWEtdG9rZW4")] // base64url of "not-a-token"
    public async Task A_token_the_store_cannot_read_throws_invalid_continuation_token(string token)
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => store.ListAsync(new CaptureQuery(null, null, token, 50), CancellationToken.None));
    }
}
