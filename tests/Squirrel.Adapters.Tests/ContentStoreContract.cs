using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The shared ContentStore suite (D28, D45). A content store works next to a capture store: text belongs to an item,
/// a save for an unknown item stores nothing, and deleting the item deletes its text.
/// </summary>
public abstract class ContentStoreContract
{
    /// <summary>A capture store and its content store, both empty.</summary>
    protected abstract Task<(ICaptureStore Items, IContentStore Contents)> EmptyStoresAsync();

    private static CaptureItem Item(string id) =>
        new(id, 2, "https://example.com/" + id, null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [],
            [], null, "2026-11-01T00:00:00.000Z");

    /// <summary>The items in these cases have no owner; a scope that includes the unowned items reaches them (the read-time rule, D98).</summary>
    private static readonly OwnerScope UnownedScope = new(new ItemOwner("test", "test"), IncludeUnowned: true);

    [Fact]
    public async Task Save_stores_the_text_per_item_and_name_and_a_second_save_replaces_it()
    {
        var (items, contents) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        await items.CreateIfAbsentAsync(Item("b"), CancellationToken.None);

        Assert.True(await contents.SaveAsync("a", "extract/Readability/1", "first", CancellationToken.None));
        Assert.True(await contents.SaveAsync("a", "extract/Readability/2", "other", CancellationToken.None));
        Assert.True(await contents.SaveAsync("b", "extract/Readability/1", "b text", CancellationToken.None));
        Assert.True(await contents.SaveAsync("a", "extract/Readability/1", "second", CancellationToken.None));

        Assert.Equal("second", await contents.ReadAsync("a", "extract/Readability/1", CancellationToken.None));
        Assert.Equal("other", await contents.ReadAsync("a", "extract/Readability/2", CancellationToken.None));
        Assert.Equal("b text", await contents.ReadAsync("b", "extract/Readability/1", CancellationToken.None));
    }

    [Fact]
    public async Task Read_of_an_unknown_text_returns_null()
    {
        var (items, contents) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);

        Assert.Null(await contents.ReadAsync("a", "missing", CancellationToken.None));
        Assert.Null(await contents.ReadAsync("missing", "missing", CancellationToken.None));
    }

    [Fact]
    public async Task Item_ids_with_a_name_are_the_asked_items_whose_text_of_that_name_is_not_empty()
    {
        var (items, contents) = await EmptyStoresAsync();
        foreach (var id in new[] { "text", "empty", "other-name", "not-asked", "none" })
        {
            await items.CreateIfAbsentAsync(Item(id), CancellationToken.None);
        }

        await contents.SaveAsync("text", "n", "words", CancellationToken.None);
        await contents.SaveAsync("empty", "n", "", CancellationToken.None);
        await contents.SaveAsync("other-name", "m", "words", CancellationToken.None);
        await contents.SaveAsync("not-asked", "n", "words", CancellationToken.None);

        Assert.Equal(["text"], await contents.ItemIdsWithAsync(["text", "empty", "other-name", "none", "unknown"], "n", CancellationToken.None));
        Assert.Empty(await contents.ItemIdsWithAsync([], "n", CancellationToken.None));
    }

    [Fact]
    public async Task Save_for_an_unknown_item_stores_nothing_and_returns_false()
    {
        var (_, contents) = await EmptyStoresAsync();

        Assert.False(await contents.SaveAsync("missing", "n", "text", CancellationToken.None));
        Assert.Null(await contents.ReadAsync("missing", "n", CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_the_item_deletes_its_text_and_a_new_item_with_the_same_id_has_none()
    {
        var (items, contents) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        await contents.SaveAsync("a", "n", "text", CancellationToken.None);

        await items.DeleteAsync(UnownedScope, "a", CancellationToken.None);

        Assert.False(await contents.SaveAsync("a", "n", "late write", CancellationToken.None));
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        Assert.Null(await contents.ReadAsync("a", "n", CancellationToken.None));
    }

    [Fact]
    public async Task Large_unicode_text_round_trips()
    {
        var (items, contents) = await EmptyStoresAsync();
        await items.CreateIfAbsentAsync(Item("a"), CancellationToken.None);
        var text = string.Concat(Enumerable.Repeat("Café 日本語 🔥 line\n", 50_000));

        Assert.True(await contents.SaveAsync("a", "n", text, CancellationToken.None));

        Assert.Equal(text, await contents.ReadAsync("a", "n", CancellationToken.None));
    }
}
