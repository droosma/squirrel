using System.Text.Json;
using Squirrel.Adapters;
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

    /// <summary>
    /// Writes an item the way the release before v2 stored it: schemaVersion 1, no tags, no archivedAt, no updatedAt,
    /// url https://example.com/{id}, receivedAt 2026-11-28T00:00:00.000Z.
    /// </summary>
    protected abstract Task StoreV1ItemAsync(ICaptureStore store, string id, string capturedAt);

    private static CaptureItem Item(
        string id,
        string capturedAt,
        string status = "captured",
        string sourceType = "web",
        string[]? tags = null,
        string? archivedAt = null,
        string? note = null,
        string? title = null,
        string? url = null,
        string updatedAt = "2026-11-28T00:00:00.000Z",
        ItemOwner? owner = null) =>
        new CaptureItem(id, 2, url ?? "https://example.com/" + id, title, null, note, sourceType, status, capturedAt, "2026-11-28T00:00:00.000Z", "pwa/1", null, [],
            tags ?? [], archivedAt, updatedAt) with { Owner = owner };

    private static string Day(int day) => $"2026-11-{day:D2}T00:00:00.000Z";

    /// <summary>
    /// The scope of the cases below: no item in them has an owner, and IncludeUnowned makes the unowned items visible, so every case reads all items.
    /// The scope cases narrow it with <see cref="Scope"/>.
    /// </summary>
    private static readonly OwnerScope AnyScope = new(new ItemOwner("test", "test"), IncludeUnowned: true);

    private static readonly ItemOwner OwnerA = new("github", "a");

    private static readonly ItemOwner OwnerB = new("github", "b");

    private static OwnerScope Scope(ItemOwner owner, bool includeUnowned = false) => new(owner, includeUnowned);

    /// <summary>Every id of the store under the suite scope.</summary>
    private static Task<List<string>> AllIds(ICaptureStore store, CaptureQuery query) => AllIds(store, AnyScope, query);

    private static async Task<List<string>> AllIds(ICaptureStore store, OwnerScope scope, CaptureQuery query)
    {
        var ids = new List<string>();
        var token = query.ContinuationToken;
        for (var pages = 0; pages < 50; pages++)
        {
            var page = await store.ListAsync(scope, query with { ContinuationToken = token }, CancellationToken.None);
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
        var item = new CaptureItem("a", 2, "https://example.com/a", "title", "text", "note", "web", "summarised", "2026-11-01T10:20:30.456Z",
            "2026-11-01T10:20:31.000Z", "pwa/1", "summary",
            [], ["rust", "c#", "日本語"], "2026-11-02T03:04:05.678Z", "2026-11-02T03:04:05.678Z");

        Assert.Equal(new CreateResult(true, "summarised"), await store.CreateIfAbsentAsync(item, CancellationToken.None));

        var page = await store.ListAsync(AnyScope, new CaptureQuery([], [], null, 50) { Archived = ArchivedFilter.All }, CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(CaptureListItem.From(item), SquirrelJson.Options), JsonSerializer.Serialize(Assert.Single(page.Items), SquirrelJson.Options));
        Assert.Null(page.ContinuationToken);
        Assert.Equal(JsonSerializer.Serialize(item, SquirrelJson.Options), JsonSerializer.Serialize(await store.GetAsync("a", CancellationToken.None), SquirrelJson.Options));
    }

    /// <summary>SEC-8: PostgreSQL text cannot hold NUL. The capture rules remove it, so such a body is stored, not a 500 that the PWA retries forever.</summary>
    [Fact]
    public async Task An_item_captured_from_a_body_with_nul_characters_is_stored_and_read_back()
    {
        var store = await EmptyStoreAsync();
        var id = Guid.NewGuid().ToString();
        var request = new CaptureRequest(2, id, "https://example.com/n\u0000ul", "ti\u0000tle", "te\u0000xt", "no\u0000te", "2026-11-29T10:00:00Z", "pwa\u0000/1");
        Assert.True(CaptureValidator.TryBuildItem(request, DateTimeOffset.UnixEpoch, out var item, out _));

        await store.CreateIfAbsentAsync(item, CancellationToken.None);

        var stored = await store.GetAsync(id, CancellationToken.None);
        Assert.Equal(("https://example.com/nul", "title", "text", "note", "pwa/1"), (stored!.Url, stored.Title, stored.Text, stored.Note, stored.Client));
    }

    [Fact]
    public async Task Create_with_an_existing_id_keeps_the_first_item_and_returns_its_status()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), status: "summarised"), CancellationToken.None);

        var result = await store.CreateIfAbsentAsync(Item("a", Day(2)), CancellationToken.None);

        Assert.Equal(new CreateResult(false, "summarised"), result);
        var page = await store.ListAsync(AnyScope, new CaptureQuery([], [], null, 50), CancellationToken.None);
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

        Assert.Equal(["new", "mid", "old"], await AllIds(store, new CaptureQuery([], [], null, 50)));
        Assert.Equal(["new", "old"], await AllIds(store, new CaptureQuery([], ["github"], null, 50)));
        Assert.Equal(["mid"], await AllIds(store, new CaptureQuery(["failed"], [], null, 50)));
        Assert.Equal(["mid"], await AllIds(store, new CaptureQuery(["failed"], ["web"], null, 50)));
        Assert.Empty(await AllIds(store, new CaptureQuery(["failed"], ["github"], null, 50)));
    }

    [Fact]
    public async Task Several_statuses_and_source_types_match_any_value_and_combine_with_and()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("c1", Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("f1", Day(2), status: "failed"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b1", Day(3), status: "blocked-auth", sourceType: "github"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b2", Day(4), status: "blocked-auth"), CancellationToken.None);

        Assert.Equal(["b2", "b1", "f1"], await AllIds(store, new CaptureQuery(["failed", "blocked-auth"], [], null, 50)));
        Assert.Equal(["b2", "f1"], await AllIds(store, new CaptureQuery(["failed", "blocked-auth"], ["web"], null, 50)));
    }

    [Fact]
    public virtual async Task Pages_cover_every_item_once_in_order_also_with_equal_captured_at_and_filters()
    {
        var store = await EmptyStoreAsync();
        foreach (var (id, day, status) in new[] { ("b", 1, "captured"), ("a", 1, "captured"), ("c", 3, "failed"), ("e", 5, "captured"), ("d", 4, "captured") })
        {
            await store.CreateIfAbsentAsync(Item(id, Day(day), status: status), CancellationToken.None);
        }

        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(store, new CaptureQuery([], [], null, 1)));
        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(store, new CaptureQuery([], [], null, 2)));
        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(store, new CaptureQuery([], [], null, 5)));
        Assert.Equal(["e", "d", "b", "a"], await AllIds(store, new CaptureQuery(["captured"], [], null, 1)));
        Assert.Equal(["e", "d", "c", "b", "a"], await AllIds(store, new CaptureQuery(["failed", "captured"], ["web"], null, 1)));
    }

    [Fact]
    public async Task A_page_of_every_item_has_more_items_than_the_largest_page_of_the_API_and_no_token()
    {
        var store = await EmptyStoreAsync();
        for (var i = 0; i <= CaptureQuery.MaxPageSize; i++)
        {
            await store.CreateIfAbsentAsync(Item($"i{i:000}", Day(1)), CancellationToken.None);
        }

        var page = await store.ListAsync(AnyScope, new CaptureQuery([], [], null, CaptureQuery.EveryItem), CancellationToken.None);

        Assert.Equal((CaptureQuery.MaxPageSize + 1, null), (page.Items.Count, page.ContinuationToken));
    }

    [Fact]
    public virtual async Task A_new_item_does_not_shift_the_next_page()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2)), CancellationToken.None);
        var first = await store.ListAsync(AnyScope, new CaptureQuery([], [], null, 1), CancellationToken.None);

        await store.CreateIfAbsentAsync(Item("c", Day(3)), CancellationToken.None);
        var rest = await AllIds(store, new CaptureQuery([], [], first.ContinuationToken, 1));

        Assert.Equal("b", Assert.Single(first.Items).Id);
        Assert.Equal(["a"], rest);
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("bm90LWEtdG9rZW4")] // base64url of "not-a-token"
    [InlineData("MjAyNi0xMS0yOFQwMDowMDowMC4wMDBafGE")] // base64url of "2026-11-28T00:00:00.000Z|a": a position without the filter binding
    public async Task A_token_the_store_cannot_read_throws_invalid_continuation_token(string token)
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => store.ListAsync(AnyScope, new CaptureQuery([], [], token, 50), CancellationToken.None));
    }

    /// <summary>
    /// The token belongs to the filter set it came from (docs/capture-contract.md, GET /api/captures): the same
    /// filters with any page size work, another filter set is 400 invalid-continuation-token, never a 500.
    /// </summary>
    [Fact]
    public virtual async Task A_token_from_a_different_filter_set_throws_invalid_continuation_token()
    {
        var store = await EmptyStoreAsync();
        foreach (var (id, day, status) in new[] { ("a", 1, "failed"), ("b", 2, "captured"), ("c", 3, "captured") })
        {
            await store.CreateIfAbsentAsync(Item(id, Day(day), status: status), CancellationToken.None);
        }

        var page = await store.ListAsync(AnyScope, new CaptureQuery(["captured"], [], null, 1), CancellationToken.None);
        Assert.Equal(["c"], page.Items.Select(i => i.Id));
        var token = page.ContinuationToken;
        Assert.NotNull(token);

        // The same filter set with another page size keeps working: pageSize is not a filter.
        Assert.Equal(["b"], (await store.ListAsync(AnyScope, new CaptureQuery(["captured"], [], token, 2), CancellationToken.None)).Items.Select(i => i.Id));

        // Another filter set, with one value changed or none at all, is not a value from an earlier response.
        await Assert.ThrowsAsync<InvalidContinuationTokenException>(
            () => store.ListAsync(AnyScope, new CaptureQuery(["failed"], [], token, 1), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidContinuationTokenException>(
            () => store.ListAsync(AnyScope, new CaptureQuery([], [], token, 1), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidContinuationTokenException>(
            () => store.ListAsync(AnyScope, new CaptureQuery(["captured"], ["github"], token, 1), CancellationToken.None));
    }

    /// <summary>
    /// A token whose timestamp carries a non-zero UTC offset is still the shape of a valid token (#450, finding 1): the
    /// position is converted to UTC, so the page starts after the instant the token names. Npgsql rejects a timestamptz
    /// parameter that carries an offset, so an unconverted offset would surface as a 500 that a crafted token (the
    /// fingerprint is an unkeyed hash) could trigger.
    /// </summary>
    [Fact]
    public virtual async Task A_token_with_a_non_zero_utc_offset_timestamp_pages_from_the_same_instant()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("older", "2026-11-27T21:00:00.000Z"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("newer", "2026-11-27T23:00:00.000Z"), CancellationToken.None);
        var query = new CaptureQuery([], [], null, 50);
        // 22:00 UTC, between the two items. A store that drops the offset reads 00:00 UTC and returns both.
        var token = KeysetToken.Encode(query, "2026-11-28T00:00:00+02:00", "00000000-0000-0000-0000-000000000001");

        var page = await store.ListAsync(AnyScope, query with { ContinuationToken = token }, CancellationToken.None);

        Assert.Equal(["older"], page.Items.Select(i => i.Id));
    }

    private static CaptureQuery All(int pageSize = 50) => new([], [], null, pageSize) { Archived = ArchivedFilter.All };

    private static async Task<CaptureListItem> Single(ICaptureStore store, string id) =>
        (await store.ListAsync(AnyScope, All(100), CancellationToken.None)).Items.Single(i => i.Id == id);

    private static CaptureQuery Search(string q) => CaptureQuery.Parse(name => name == "q" ? [q] : [], out _)!;

    [Fact]
    public async Task An_item_stored_before_v2_reads_with_no_tags_not_archived_and_updated_at_equal_to_received_at()
    {
        var store = await EmptyStoreAsync();
        await StoreV1ItemAsync(store, "old", Day(1));

        var item = Assert.Single((await store.ListAsync(AnyScope, new CaptureQuery([], [], null, 50) { Untagged = true }, CancellationToken.None)).Items);
        Assert.Equal(("old", 1), (item.Id, item.SchemaVersion));
        Assert.Empty(item.Tags);
        Assert.Null(item.ArchivedAt);
        Assert.Equal(item.ReceivedAt, item.UpdatedAt);
        Assert.Empty(await store.ListTagsAsync(AnyScope, CancellationToken.None));

        var updated = await store.UpdateAsync(AnyScope, "old", i => i with { Tags = ["a"], UpdatedAt = Day(9) }, CancellationToken.None);
        Assert.Equal(["a"], updated!.Tags);
        Assert.Equal(Day(9), (await Single(store, "old")).UpdatedAt);
    }

    [Fact]
    public async Task Update_stores_only_the_user_fields_and_returns_the_stored_item()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), tags: ["x"], note: "old"), CancellationToken.None);

        var updated = await store.UpdateAsync(AnyScope, 
            "a",
            i => i with { Note = "new", Tags = ["y", "z"], ArchivedAt = Day(5), UpdatedAt = Day(5), Status = "failed", Summary = "s", Url = "https://evil.example/" },
            CancellationToken.None);

        var expected = Item("a", Day(1), tags: ["y", "z"], note: "new", archivedAt: Day(5), updatedAt: Day(5));
        Assert.Equal(JsonSerializer.Serialize(expected, SquirrelJson.Options), JsonSerializer.Serialize(updated, SquirrelJson.Options));
        Assert.Equal(JsonSerializer.Serialize(expected, SquirrelJson.Options), JsonSerializer.Serialize(await store.GetAsync("a", CancellationToken.None), SquirrelJson.Options));
    }

    [Fact]
    public async Task Update_passes_the_stored_item_to_the_change()
    {
        var store = await EmptyStoreAsync();
        var item = Item("a", Day(1), tags: ["x"], note: "n", archivedAt: Day(2), updatedAt: Day(3));
        await store.CreateIfAbsentAsync(item, CancellationToken.None);
        CaptureItem? seen = null;

        await store.UpdateAsync(AnyScope, "a", i => seen = i, CancellationToken.None);

        Assert.Equal(JsonSerializer.Serialize(item, SquirrelJson.Options), JsonSerializer.Serialize(seen, SquirrelJson.Options));
    }

    [Fact]
    public async Task Update_of_an_unknown_id_returns_null_and_creates_nothing()
    {
        var store = await EmptyStoreAsync();

        Assert.Null(await store.UpdateAsync(AnyScope, "missing", i => i with { Note = "x" }, CancellationToken.None));
        Assert.Empty((await store.ListAsync(AnyScope, All(), CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Patch_moves_updated_at_only_on_a_change_and_a_repeat_is_idempotent()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), tags: ["rust"], note: "n"), CancellationToken.None);
        CapturePatch.TryParse("""{"note":"n2","tags":["Rust","go"],"archived":true}""", out var patch, out _);
        var first = new DateTimeOffset(2026, 11, 29, 10, 0, 0, 123, TimeSpan.Zero);

        var once = await store.UpdateAsync(AnyScope, "a", i => patch!.Apply(i, first), CancellationToken.None);
        var twice = await store.UpdateAsync(AnyScope, "a", i => patch!.Apply(i, first.AddHours(1)), CancellationToken.None);
        CapturePatch.TryParse("""{"note":"n2"}""", out var same, out _);
        var thrice = await store.UpdateAsync(AnyScope, "a", i => same!.Apply(i, first.AddHours(2)), CancellationToken.None);

        Assert.Equal("2026-11-29T10:00:00.123Z", once!.UpdatedAt);
        Assert.Equal("2026-11-29T10:00:00.123Z", once.ArchivedAt);
        Assert.Equal(["rust", "go"], once.Tags);
        Assert.Equal(JsonSerializer.Serialize(once, SquirrelJson.Options), JsonSerializer.Serialize(twice, SquirrelJson.Options));
        Assert.Equal(JsonSerializer.Serialize(once, SquirrelJson.Options), JsonSerializer.Serialize(thrice, SquirrelJson.Options));
        Assert.Equal(JsonSerializer.Serialize(once, SquirrelJson.Options), JsonSerializer.Serialize(await store.GetAsync("a", CancellationToken.None), SquirrelJson.Options));
    }

    [Fact]
    public async Task Parallel_updates_of_one_item_all_apply()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(n =>
            Task.Run(() => store.UpdateAsync(AnyScope, "a", i => i with { Tags = [.. i.Tags, "t" + n] }, CancellationToken.None))));

        Assert.Equal(["t0", "t1", "t2", "t3"], (await Single(store, "a")).Tags.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Count_gives_the_total_and_facet_counts_where_each_facet_ignores_its_own_filter()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2), status: "failed", tags: ["x"], note: "Needle"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("c", Day(3), status: "failed", sourceType: "github"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("d", Day(4), sourceType: "github", archivedAt: Day(5)), CancellationToken.None);
        var query = new CaptureQuery([], [], null, 50);

        AssertCounts(3, ("captured", 1), ("failed", 2), ("web", 2), ("github", 1), await store.CountAsync(AnyScope, query, CancellationToken.None));
        AssertCounts(2, ("captured", 1), ("failed", 2), ("web", 1), ("github", 1), await store.CountAsync(AnyScope, query with { Statuses = ["failed"] }, CancellationToken.None));
        AssertCounts(1, ("captured", 1), ("failed", 1), ("web", 1), ("github", 1), await store.CountAsync(AnyScope, query with { SourceTypes = ["web"], Statuses = ["failed"], PageSize = 1 }, CancellationToken.None));
        AssertCounts(4, ("captured", 2), ("failed", 2), ("web", 2), ("github", 2), await store.CountAsync(AnyScope, query with { Archived = ArchivedFilter.All }, CancellationToken.None));
        AssertCounts(1, null, ("failed", 1), ("web", 1), null, await store.CountAsync(AnyScope, query with { Terms = ["needle"] }, CancellationToken.None));
        AssertCounts(1, null, ("failed", 1), ("web", 1), null, await store.CountAsync(AnyScope, query with { Tags = ["x"] }, CancellationToken.None));
        AssertCounts(2, ("captured", 1), ("failed", 1), ("web", 1), ("github", 1), await store.CountAsync(AnyScope, query with { Untagged = true }, CancellationToken.None));
        AssertCounts(0, null, null, null, null, await store.CountAsync(AnyScope, query with { Tags = ["nope"] }, CancellationToken.None));
    }

    private static void AssertCounts(int total, (string, int)? s1, (string, int)? s2, (string, int)? t1, (string, int)? t2, CaptureCounts actual)
    {
        Assert.Equal(total, actual.Total);
        Assert.Equal(new[] { s1, s2 }.OfType<(string, int)>().OrderBy(x => x.Item1), actual.Status.Select(x => (x.Key, x.Value)).OrderBy(x => x.Key));
        Assert.Equal(new[] { t1, t2 }.OfType<(string, int)>().OrderBy(x => x.Item1), actual.SourceType.Select(x => (x.Key, x.Value)).OrderBy(x => x.Key));
    }

    [Fact]
    public async Task Archived_items_are_hidden_by_default_and_listed_with_archived_true_or_all()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("active", Day(2)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("done", Day(1), archivedAt: Day(3)), CancellationToken.None);

        Assert.Equal(["active"], await AllIds(store, new CaptureQuery([], [], null, 50)));
        Assert.Equal(["done"], await AllIds(store, new CaptureQuery([], [], null, 50) { Archived = ArchivedFilter.Archived }));
        Assert.Equal(["active", "done"], await AllIds(store, All()));

        await store.UpdateAsync(AnyScope, "done", i => i with { ArchivedAt = null }, CancellationToken.None);
        await store.UpdateAsync(AnyScope, "active", i => i with { ArchivedAt = Day(4) }, CancellationToken.None);

        Assert.Equal(["done"], await AllIds(store, new CaptureQuery([], [], null, 50)));
        Assert.Equal(["active"], await AllIds(store, new CaptureQuery([], [], null, 50) { Archived = ArchivedFilter.Archived }));
    }

    [Fact]
    public async Task Tag_filter_needs_every_tag_and_untagged_finds_items_without_tags()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("ab", Day(4), tags: ["a", "b"]), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("a", Day(3), tags: ["a"]), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2), tags: ["b", "c"]), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("none", Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("archived", Day(5), tags: ["a"], archivedAt: Day(5)), CancellationToken.None);

        Assert.Equal(["ab", "a"], await AllIds(store, new CaptureQuery([], [], null, 50) { Tags = ["a"] }));
        Assert.Equal(["ab"], await AllIds(store, new CaptureQuery([], [], null, 50) { Tags = ["a", "b"] }));
        Assert.Empty(await AllIds(store, new CaptureQuery([], [], null, 50) { Tags = ["a", "c"] }));
        Assert.Empty(await AllIds(store, new CaptureQuery([], [], null, 50) { Tags = ["A"] }));
        Assert.Equal(["archived", "ab", "a"], await AllIds(store, All() with { Tags = ["a"] }));
        Assert.Equal(["none"], await AllIds(store, new CaptureQuery([], [], null, 50) { Untagged = true }));
        Assert.Equal(["ab"], await AllIds(store, new CaptureQuery(["captured"], ["web"], null, 50) { Tags = ["b"], Terms = ["ab"] }));
    }

    [Fact]
    public async Task Search_matches_every_term_case_insensitive_in_note_title_or_url()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("n", Day(3), note: "Learning RUST ownership"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("t", Day(2), title: "The Rust Book"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("u", Day(1), url: "https://github.com/rust-lang/book"), CancellationToken.None);

        Assert.Equal(["n", "t", "u"], await AllIds(store, Search("rust")));
        Assert.Equal(["n", "t", "u"], await AllIds(store, Search("RuSt")));
        Assert.Equal(["t", "u"], await AllIds(store, Search("rust book")));
        Assert.Equal(["n"], await AllIds(store, Search("  ownership   learning ")));
        Assert.Equal(["u"], await AllIds(store, Search("GITHUB.COM/rust")));
        Assert.Empty(await AllIds(store, Search("rust python")));
    }

    [Fact]
    public async Task Search_matches_summary_and_tags_but_not_text()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("s", Day(3), note: "alpha") with { Summary = "About Quantum computing" }, CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("g", Day(2), tags: ["quantum-physics"]), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("x", Day(1)) with { Text = "hidden words" }, CancellationToken.None);

        Assert.Equal(["s", "g"], await AllIds(store, Search("QUANTUM")));
        Assert.Equal(["g"], await AllIds(store, Search("physics")));
        Assert.Equal(["s"], await AllIds(store, Search("alpha computing")));
        Assert.Empty(await AllIds(store, Search("computing physics")));
        Assert.Empty(await AllIds(store, Search("hidden")));
        AssertCounts(2, ("captured", 2), null, ("web", 2), null, await store.CountAsync(AnyScope, Search("quantum"), CancellationToken.None));
    }

    [Fact]
    public async Task Search_is_case_insensitive_for_non_ascii_letters()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("cafe", Day(2), note: "café"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("uml", Day(1), note: "Über straße"), CancellationToken.None);

        Assert.Equal(["cafe"], await AllIds(store, Search("CAFÉ")));
        Assert.Equal(["uml"], await AllIds(store, Search("über")));
    }

    [Fact]
    public async Task Search_treats_wildcards_and_backslash_as_literal_characters_and_does_not_ignore_accents()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("pct", Day(5), note: "50% off"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("und", Day(4), note: "snake_case"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("star", Day(3), note: "a*b"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("bs", Day(2), note: @"C:\temp"), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("acc", Day(1), note: "café"), CancellationToken.None);

        Assert.Equal(["pct"], await AllIds(store, Search("%")));
        Assert.Equal(["pct"], await AllIds(store, Search("50%")));
        Assert.Empty(await AllIds(store, Search("5%f")));
        Assert.Equal(["und"], await AllIds(store, Search("_")));
        Assert.Equal(["und"], await AllIds(store, Search("e_c")));
        Assert.Empty(await AllIds(store, Search("snake_x")));
        Assert.Equal(["star"], await AllIds(store, Search("*")));
        Assert.Equal(["bs"], await AllIds(store, Search(@"\")));
        Assert.Equal(["bs"], await AllIds(store, Search(@":\t")));
        Assert.Equal(["acc"], await AllIds(store, Search("CAFÉ")));
        Assert.Empty(await AllIds(store, Search("cafe")));
    }

    [Fact]
    public async Task Delete_removes_the_item_and_a_second_delete_finds_nothing()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), tags: ["x"]), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2)), CancellationToken.None);

        Assert.True(await store.DeleteAsync(AnyScope, "a", CancellationToken.None));
        Assert.False(await store.DeleteAsync(AnyScope, "a", CancellationToken.None));
        Assert.False(await store.DeleteAsync(AnyScope, "missing", CancellationToken.None));

        Assert.Equal(["b"], await AllIds(store, All()));
        Assert.Null(await store.UpdateAsync(AnyScope, "a", i => i with { Note = "x" }, CancellationToken.None));
        Assert.Empty(await store.ListTagsAsync(AnyScope, CancellationToken.None));
    }

    [Fact]
    public async Task A_deleted_id_can_be_created_again()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), status: "summarised"), CancellationToken.None);
        await store.DeleteAsync(AnyScope, "a", CancellationToken.None);

        Assert.Equal(new CreateResult(true, "captured"), await store.CreateIfAbsentAsync(Item("a", Day(2)), CancellationToken.None));
        Assert.Equal(Day(2), (await Single(store, "a")).CapturedAt);
    }

    [Fact]
    public async Task Tags_are_counted_per_tag_and_per_host_including_archived_items()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("1", Day(1), tags: ["rust", "cli"], url: "https://github.com/a", updatedAt: Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("2", Day(2), tags: ["rust"], url: "https://www.GitHub.com:443/b", updatedAt: Day(6)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("3", Day(3), tags: ["rust"], url: "https://youtube.com/c", updatedAt: Day(2), archivedAt: Day(4)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("4", Day(4), tags: ["cli"], url: "https://example.com/d", updatedAt: Day(5)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("5", Day(5), url: "https://example.com/e", updatedAt: Day(9)), CancellationToken.None);

        var tags = await store.ListTagsAsync(AnyScope, CancellationToken.None);

        Assert.Equal(
            """[{"tag":"rust","count":3,"lastUsedAt":"2026-11-06T00:00:00.000Z","hosts":[{"host":"github.com","count":2},{"host":"youtube.com","count":1}]},"""
            + """{"tag":"cli","count":2,"lastUsedAt":"2026-11-05T00:00:00.000Z","hosts":[{"host":"example.com","count":1},{"host":"github.com","count":1}]}]""",
            JsonSerializer.Serialize(tags, SquirrelJson.Options));
    }

    [Fact]
    public async Task No_tagged_items_give_an_empty_tag_list()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);

        Assert.Empty(await store.ListTagsAsync(AnyScope, CancellationToken.None));
    }

    [Fact]
    public async Task Get_returns_the_stored_item_or_null()
    {
        var store = await EmptyStoreAsync();
        var item = Item("a", Day(1), tags: ["x"], note: "n");
        await store.CreateIfAbsentAsync(item, CancellationToken.None);

        Assert.Equal(JsonSerializer.Serialize(item, SquirrelJson.Options), JsonSerializer.Serialize(await store.GetAsync("a", CancellationToken.None), SquirrelJson.Options));
        Assert.Null(await store.GetAsync("missing", CancellationToken.None));
        Assert.Null(await store.GetAsync("A", CancellationToken.None));
    }

    /// <summary>Contract v8 (D97): the owner round-trips through the store; an item stored before v8 has no owner.</summary>
    [Fact]
    public async Task Owner_round_trips()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("owned", Day(1)) with { Owner = new ItemOwner("github", "42") }, CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("unowned", Day(2)), CancellationToken.None);

        Assert.Equal(new ItemOwner("github", "42"), (await store.GetAsync("owned", CancellationToken.None))!.Owner);
        Assert.Null((await store.GetAsync("unowned", CancellationToken.None))!.Owner);
    }

    /// <summary>Contract v8 (D97, D98): a scope lists its own items, and the unowned items only when it includes them.</summary>
    [Fact]
    public async Task A_scope_lists_its_own_items_and_the_unowned_items_only_when_it_includes_them()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("mine", Day(1), owner: OwnerA), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("theirs", Day(2), owner: OwnerB), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("old", Day(3)), CancellationToken.None);

        // The owner's items are always listed; the unowned items only with IncludeUnowned.
        Assert.Equal(["old", "mine"], await AllIds(store, Scope(OwnerA, includeUnowned: true), new CaptureQuery([], [], null, 50)));
        Assert.Equal(["mine"], await AllIds(store, Scope(OwnerA), new CaptureQuery([], [], null, 50)));

        // Another owner sees only their own items, plus the unowned ones when the scope includes them.
        Assert.Equal(["old", "theirs"], await AllIds(store, Scope(OwnerB, includeUnowned: true), new CaptureQuery([], [], null, 50)));
        Assert.Equal(["theirs"], await AllIds(store, Scope(OwnerB), new CaptureQuery([], [], null, 50)));
    }

    /// <summary>Contract v8 (D97, D98): counts and tags follow the same scope as the list.</summary>
    [Fact]
    public async Task Count_and_tags_of_a_scope_exclude_the_items_of_another_owner()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), tags: ["rust"], owner: OwnerA), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2), tags: ["go"], status: "failed", owner: OwnerB), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("c", Day(3), tags: ["go"]), CancellationToken.None);
        var query = new CaptureQuery([], [], null, 50);

        // A sees its item and the unowned one; B sees its item and the unowned one; each misses the other's.
        AssertCounts(2, ("captured", 2), null, ("web", 2), null, await store.CountAsync(Scope(OwnerA, includeUnowned: true), query, CancellationToken.None));
        AssertCounts(2, ("captured", 1), ("failed", 1), ("web", 2), null, await store.CountAsync(Scope(OwnerB, includeUnowned: true), query, CancellationToken.None));
        AssertCounts(1, ("captured", 1), null, ("web", 1), null, await store.CountAsync(Scope(OwnerA), query, CancellationToken.None));

        var tagsA = await store.ListTagsAsync(Scope(OwnerA, includeUnowned: true), CancellationToken.None);
        var tagsB = await store.ListTagsAsync(Scope(OwnerB, includeUnowned: true), CancellationToken.None);
        Assert.Equal(["go", "rust"], tagsA.Select(t => t.Tag).Order(StringComparer.Ordinal));
        Assert.Equal(["go"], tagsB.Select(t => t.Tag));
    }

    /// <summary>
    /// The worker reads (the sweep, the live progress, the summary prompt, the knowledge counts) are unscoped: they list every item
    /// whatever its owner. A scope names one owner, so it can never stand for "every item" (review of #460).
    /// </summary>
    [Fact]
    public async Task The_unscoped_worker_read_lists_every_item_of_every_owner()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("mine", Day(1), tags: ["rust"], owner: OwnerA), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("theirs", Day(2), tags: ["go"], owner: OwnerB), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("old", Day(3)), CancellationToken.None);

        // The sweep and the live progress page through the unscoped read, a page at a time.
        var ids = new List<string>();
        var token = (string?)null;
        var query = new CaptureQuery([], [], null, 1);
        for (var page = 0; page < 10; page++)
        {
            var result = await store.ListAsync(query with { ContinuationToken = token }, CancellationToken.None);
            ids.AddRange(result.Items.Select(i => i.Id));
            token = result.ContinuationToken;
            if (token is null)
            {
                break;
            }
        }

        Assert.Equal(["old", "theirs", "mine"], ids);
    }

    /// <summary>Contract v8 (D97): an id of another owner is null, null, false for get, update and delete, and the item stays unchanged.</summary>
    [Fact]
    public async Task An_item_of_another_owner_is_out_of_reach_and_unchanged_for_get_update_and_delete()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), note: "n", owner: OwnerA), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("old", Day(2)), CancellationToken.None);

        Assert.Null(await store.GetAsync(Scope(OwnerB), "a", CancellationToken.None));
        Assert.Null(await store.UpdateAsync(Scope(OwnerB), "a", i => i with { Note = "changed" }, CancellationToken.None));
        Assert.False(await store.DeleteAsync(Scope(OwnerB), "a", CancellationToken.None));

        // The item is unchanged and still the owner's; the unowned item is reachable only by a scope that includes them.
        var item = await store.GetAsync("a", CancellationToken.None);
        Assert.Equal((OwnerA, "n"), (item!.Owner, item.Note));
        Assert.Null(await store.GetAsync(Scope(OwnerB), "old", CancellationToken.None));
        Assert.NotNull(await store.GetAsync(Scope(OwnerB, includeUnowned: true), "old", CancellationToken.None));

        // The owner can still get, update and delete the item.
        Assert.NotNull(await store.GetAsync(Scope(OwnerA), "a", CancellationToken.None));
        Assert.NotNull(await store.UpdateAsync(Scope(OwnerA), "a", i => i with { Note = "n2" }, CancellationToken.None));
        Assert.True(await store.DeleteAsync(Scope(OwnerA), "a", CancellationToken.None));
        Assert.Equal(["old"], await AllIds(store, Scope(OwnerA, includeUnowned: true), All()));
    }

    [Fact]
    public async Task Existing_ids_are_the_asked_ids_that_have_an_item_in_the_scope()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), owner: OwnerA), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2), owner: OwnerB), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("old", Day(3)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("not-asked", Day(4), owner: OwnerA), CancellationToken.None);
        string[] ids = ["a", "b", "old", "gone"];

        Assert.Equal(["a"], (await store.ExistingIdsAsync(Scope(OwnerA), ids, CancellationToken.None)).Order());
        Assert.Equal(["a", "old"], (await store.ExistingIdsAsync(Scope(OwnerA, includeUnowned: true), ids, CancellationToken.None)).Order());
        Assert.Empty(await store.ExistingIdsAsync(Scope(OwnerA), [], CancellationToken.None));
    }

    /// <summary>Contract v8 (D100 groundwork): CreateIfAbsent of an existing id reports the existing owner, so the host can answer 409 id-taken.</summary>
    [Fact]
    public async Task Create_with_an_existing_id_of_another_owner_returns_the_existing_owner()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), status: "summarised", owner: OwnerA), CancellationToken.None);

        var result = await store.CreateIfAbsentAsync(Item("a", Day(2), owner: OwnerB), CancellationToken.None);

        Assert.Equal(new CreateResult(false, "summarised", OwnerA), result);
        Assert.Equal(["a"], await AllIds(store, Scope(OwnerA, includeUnowned: true), All()));
        Assert.Equal(OwnerA, (await store.GetAsync("a", CancellationToken.None))!.Owner);
    }

    /// <summary>
    /// The owner-backfill (D98, docs/pipeline-contract.md "Owner backfill"): at most <c>max</c> items per call, only rows without an owner, and a
    /// row that already has an owner never changes.
    /// </summary>
    [Fact]
    public async Task AssignMissingOwner_fills_at_most_max_items_and_never_changes_an_item_with_an_owner()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("u1", Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("u2", Day(2)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("u3", Day(3)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("owned", Day(4), owner: OwnerB), CancellationToken.None);

        Assert.Equal(2, await store.AssignMissingOwnerAsync(OwnerA, 2, CancellationToken.None));
        Assert.Equal(1, await store.AssignMissingOwnerAsync(OwnerA, 5, CancellationToken.None));
        Assert.Equal(0, await store.AssignMissingOwnerAsync(OwnerA, 5, CancellationToken.None));

        // The three filled rows now belong to the owner and are visible to it without IncludeUnowned; the owned row is untouched.
        Assert.Equal(OwnerA, (await store.GetAsync(Scope(OwnerA), "u1", CancellationToken.None))!.Owner);
        Assert.Equal(OwnerA, (await store.GetAsync(Scope(OwnerA), "u2", CancellationToken.None))!.Owner);
        Assert.Equal(OwnerA, (await store.GetAsync(Scope(OwnerA), "u3", CancellationToken.None))!.Owner);
        Assert.Equal(OwnerB, (await store.GetAsync("owned", CancellationToken.None))!.Owner);
        Assert.Equal(3, (await store.CountAsync(Scope(OwnerA), new CaptureQuery([], [], null, 50), CancellationToken.None)).Total);
    }

    [Fact]
    public async Task Get_of_an_item_stored_before_v2_has_the_v2_defaults()
    {
        var store = await EmptyStoreAsync();
        await StoreV1ItemAsync(store, "old", Day(1));

        var item = await store.GetAsync("old", CancellationToken.None);

        Assert.Empty(item!.Tags);
        Assert.Equal(item.ReceivedAt, item.UpdatedAt);
    }

    [Fact]
    public async Task Pipeline_update_stores_only_status_summary_and_progress_and_returns_the_stored_item()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1), tags: ["x"], note: "n"), CancellationToken.None);
        var updated = await store.UpdatePipelineAsync(
            "a",
            i => i with { Status = "summarised", Summary = "short", Note = "changed", Tags = ["y"], UpdatedAt = Day(9), Url = "https://evil.example/" },
            CancellationToken.None);

        var expected = Item("a", Day(1), status: "summarised", tags: ["x"], note: "n") with { Summary = "short" };
        Assert.Equal(JsonSerializer.Serialize(expected, SquirrelJson.Options), JsonSerializer.Serialize(updated, SquirrelJson.Options));
        Assert.Equal(JsonSerializer.Serialize(expected, SquirrelJson.Options), JsonSerializer.Serialize(await store.GetAsync("a", CancellationToken.None), SquirrelJson.Options));
    }

    [Fact]
    public async Task Pipeline_update_stores_links_and_the_list_shows_them_and_a_user_update_keeps_them()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);
        ItemLink[] links = [new("https://github.com/a/b", LinkStatus.Confirmed, "a/b"), new("https://github.com/c/d", "guess", "c/d")];

        await store.UpdatePipelineAsync("a", i => i with { Links = links }, CancellationToken.None);
        await store.UpdateAsync(AnyScope, "a", i => i with { Note = "n2", Links = null }, CancellationToken.None);

        Assert.Equal(links, (await store.GetAsync("a", CancellationToken.None))!.Links);
        Assert.Equal(links, (await store.ListAsync(AnyScope, All(), CancellationToken.None)).Items.Single().Links);
    }

    [Fact]
    public async Task Pipeline_update_stores_the_display_title_and_search_matches_it()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);
        await store.CreateIfAbsentAsync(Item("b", Day(2)), CancellationToken.None);

        await store.UpdatePipelineAsync("a", i => i with { DisplayTitle = "shadcn-ui/Ui" }, CancellationToken.None);
        await store.UpdateAsync(AnyScope, "a", i => i with { Note = "n2", DisplayTitle = null }, CancellationToken.None);

        Assert.Equal("shadcn-ui/Ui", (await store.GetAsync("a", CancellationToken.None))!.DisplayTitle);
        Assert.Equal("shadcn-ui/Ui", (await store.ListAsync(AnyScope, All(), CancellationToken.None)).Items.Single(i => i.Id == "a").DisplayTitle);
        Assert.Equal(["a"], await AllIds(store, Search("SHADCN ui")));
        Assert.Null((await store.GetAsync("b", CancellationToken.None))!.DisplayTitle);
    }

    [Fact]
    public async Task Pipeline_update_stores_progress_and_a_user_update_does_not_change_it()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);
        var progress = new RunProgress("summarise", 3, 4);

        await store.UpdatePipelineAsync("a", i => i with { Progress = progress }, CancellationToken.None);
        await store.UpdateAsync(AnyScope, "a", i => i with { Note = "n2", Progress = null }, CancellationToken.None);

        Assert.Equal(progress, (await store.GetAsync("a", CancellationToken.None))!.Progress);
        Assert.Equal(progress, (await store.ListAsync(AnyScope, All(), CancellationToken.None)).Items.Single().Progress);

        await store.UpdatePipelineAsync("a", i => i with { Progress = null }, CancellationToken.None);
        Assert.Null((await store.GetAsync("a", CancellationToken.None))!.Progress);
    }

    [Fact]
    public async Task A_new_item_has_null_links()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);

        Assert.Null((await store.GetAsync("a", CancellationToken.None))!.Links);
    }

    [Fact]
    public async Task Pipeline_update_of_an_unknown_id_returns_null_and_creates_nothing()
    {
        var store = await EmptyStoreAsync();

        Assert.Null(await store.UpdatePipelineAsync("missing", i => i with { Status = "processing" }, CancellationToken.None));
        Assert.Null(await store.GetAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task Pipeline_update_after_a_delete_does_not_create_the_item_again()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);
        await store.DeleteAsync(AnyScope, "a", CancellationToken.None);

        Assert.Null(await store.UpdatePipelineAsync("a", i => i with { Status = "summarised", Summary = "s" }, CancellationToken.None));
        Assert.Empty((await store.ListAsync(AnyScope, All(), CancellationToken.None)).Items);
    }

    [Fact]
    public async Task Parallel_pipeline_and_user_updates_of_one_item_all_apply()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(0, 3).SelectMany(n => new[]
        {
            Task.Run(() => store.UpdatePipelineAsync("a", i => i with { Summary = "s" + n }, CancellationToken.None)),
            Task.Run(() => store.UpdateAsync(AnyScope, "a", i => i with { Tags = [.. i.Tags, "t" + n] }, CancellationToken.None)),
        }));

        var item = (await store.GetAsync("a", CancellationToken.None))!;
        Assert.StartsWith("s", item.Summary);
        Assert.Equal(["t0", "t1", "t2"], item.Tags.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Review of #460: the pipeline keeps writing to an item while it runs, so a write can land between the read and the
    /// delete of DeleteAsync. A DELETE of an item that is still processing must not answer as if the item were not there:
    /// every adapter deletes it even when writes land in between, and the writes that landed do not create it again.
    /// </summary>
    [Fact]
    public async Task A_delete_of_an_item_the_pipeline_is_writing_removes_it_and_the_writes_do_not_create_it_again()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(Item("a", Day(1)), CancellationToken.None);

        var writers = Enumerable.Range(0, 4).Select(_ =>
            Task.Run(() => store.UpdatePipelineAsync("a", i => i with { Status = "processing" }, CancellationToken.None)));
        var deleted = Task.Run(() => store.DeleteAsync(AnyScope, "a", CancellationToken.None));

        Assert.True(await deleted);
        await Task.WhenAll(writers);

        Assert.Null(await store.GetAsync("a", CancellationToken.None));
        Assert.Empty((await store.ListAsync(AnyScope, All(), CancellationToken.None)).Items);
    }
}
