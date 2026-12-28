using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared ExtractStore suite (docs/pipeline-contract.md "Extract store"). Every adapter passes it.</summary>
public abstract class ExtractStoreContract
{
    protected abstract Task<ExtractStores> EmptyStoresAsync();

    protected sealed record ExtractStores(ICaptureStore Items, IExtractStore Extracts);

    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly ItemOwner Me = new("github", "1");

    private ExtractStores stores = null!;

    private IExtractStore Store => stores.Extracts;

    private async Task StartAsync()
    {
        stores = await EmptyStoresAsync();
        foreach (var id in new[] { "a", "b" })
        {
            await stores.Items.CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, "Title", null, null, "web", CaptureStatus.Summarised,
                "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", "Summary", [], [], null, "2026-12-01T00:00:00.000Z") { Owner = Me }, Ct);
        }
    }

    private Task<bool> ReplaceAsync(string itemId, string kind, int version, params ExtractEntry[] entries) => Store.ReplaceAsync(itemId, kind, entries, version, Ct);

    private static ExtractEntry Entry(string text) => new(text, null, null);

    [Fact]
    public async Task The_entries_come_by_kind_and_position_with_all_their_fields()
    {
        await StartAsync();

        Assert.True(await ReplaceAsync("a", "zebra", 1, Entry("z")));
        Assert.True(await ReplaceAsync("a", "facts", 3, new ExtractEntry(new string('t', 300), new string('d', 500), new string('q', 200)), Entry("two")));

        Assert.Equal(
            [
                new StoredExtract("facts", 0, new string('t', 300), new string('d', 500), new string('q', 200), 3),
                new StoredExtract("facts", 1, "two", null, null, 3),
                new StoredExtract("zebra", 0, "z", null, null, 1),
            ],
            await Store.ListAsync("a", Ct));
        Assert.Empty(await Store.ListAsync("b", Ct));
    }

    [Fact]
    public async Task A_replace_changes_the_entries_of_that_item_and_kind_only()
    {
        await StartAsync();
        await ReplaceAsync("a", "facts", 1, Entry("old"), Entry("older"));
        await ReplaceAsync("a", "other", 1, Entry("stays"));
        await ReplaceAsync("b", "facts", 1, Entry("of b"));

        await ReplaceAsync("a", "facts", 2, Entry("new"));

        Assert.Equal([("facts", "new", 2), ("other", "stays", 1)], (await Store.ListAsync("a", Ct)).Select(e => (e.Kind, e.Text, e.Version)));
        Assert.Equal("of b", Assert.Single(await Store.ListAsync("b", Ct)).Text);

        await ReplaceAsync("a", "facts", 3);

        Assert.Equal("stays", Assert.Single(await Store.ListAsync("a", Ct)).Text);
    }

    [Fact]
    public async Task The_entries_of_many_items_come_in_one_read_by_item()
    {
        await StartAsync();
        await ReplaceAsync("a", "zebra", 1, Entry("z"));
        await ReplaceAsync("a", "facts", 1, Entry("one"), Entry("two"));
        await ReplaceAsync("b", "facts", 1, Entry("of b"));

        var found = await Store.ListManyAsync(["a", "missing"], Ct);

        Assert.Equal("a", Assert.Single(found).Key);
        Assert.Equal(await Store.ListAsync("a", Ct), found["a"]);
    }

    [Fact]
    public async Task A_deleted_item_takes_its_entries_and_gets_no_new_ones()
    {
        await StartAsync();
        await ReplaceAsync("a", "facts", 1, Entry("gone"));
        await ReplaceAsync("b", "facts", 1, Entry("stays"));

        Assert.True(await stores.Items.DeleteAsync(new OwnerScope(Me, false), "a", Ct));

        Assert.Empty(await Store.ListAsync("a", Ct));
        Assert.False(await ReplaceAsync("a", "facts", 1, Entry("late")));
        Assert.Empty(await Store.ListAsync("a", Ct));
        Assert.Single(await Store.ListAsync("b", Ct));
    }
}
