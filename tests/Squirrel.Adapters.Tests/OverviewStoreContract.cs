using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

public abstract class OverviewStoreContract
{
    protected abstract Task<OverviewStores> EmptyStoresAsync();

    protected sealed record OverviewStores(ICaptureStore Items, IKnowledgeStore Knowledge, IOverviewStore Overview);

    private static readonly ItemOwner OwnerA = new("test", "a");
    private static readonly ItemOwner OwnerB = new("test", "b");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private OverviewStores stores = null!;
    private int minute;

    private async Task StartAsync() => stores = await EmptyStoresAsync();

    private async Task ItemAsync(string id, string client = "pwa/1", string? url = null, ItemOwner? owner = null, string sourceType = "web",
        string status = "summarised", string[]? tags = null, bool archived = false, string? note = null, int? atMinute = null)
    {
        var at = CaptureValidator.FormatTimestamp(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(atMinute ?? ++minute));
        var item = new CaptureItem(id, 2, url ?? "https://example.com/" + id, "Title " + id, null, note, sourceType, status, at, at, client, null, [],
            tags ?? [], archived ? at : null, at) with { Owner = owner ?? OwnerA };
        Assert.True((await stores.Items.CreateIfAbsentAsync(item, Ct)).Created);
    }

    private Task FoundAsync(string id, string? url = null, ItemOwner? owner = null) => ItemAsync(id, CaptureClients.Found, url, owner);

    private async Task MentionAsync(string post, string find, ItemOwner? owner = null)
    {
        var knowledgeOwner = new KnowledgeOwner((owner ?? OwnerA).Provider, (owner ?? OwnerA).UserId);
        Assert.True(await stores.Knowledge.AddLinkAsync(knowledgeOwner, new KnowledgeLink(KnowledgeModel.Mentions, post, find, "model", post), Ct));
    }

    private async Task PostWithFindsAsync(string post, params string[] finds)
    {
        await ItemAsync(post, sourceType: "instagram");
        foreach (var find in finds)
        {
            await FoundAsync(find);
            await MentionAsync(post, find);
        }
    }

    private static CaptureQuery Query(int pageSize = 50, string? token = null) => new([], [], token, pageSize);

    private async Task<List<OverviewRow>> RowsAsync(CaptureQuery? query = null, string? via = null, ItemOwner? owner = null)
    {
        var rows = new List<OverviewRow>();
        var next = query ?? Query();
        do
        {
            var page = await stores.Overview.ListAsync(new OwnerScope(owner ?? OwnerA, IncludeUnowned: false), next, via, Ct);
            Assert.True(page.Rows.Count <= next.PageSize);
            Assert.True(page.ContinuationToken is null || page.Rows.Count > 0, "An empty page with a token.");
            rows.AddRange(page.Rows);
            next = next with { ContinuationToken = page.ContinuationToken };
        }
        while (next.ContinuationToken is not null);

        return rows;
    }

    private static string Show(IEnumerable<OverviewRow> rows) => string.Join(" ", rows.Select(r =>
        r.Item.Id + (r.Via is null ? "" : "<" + r.Via.Id) + (r.Made.Count == 0 ? "" : "[" + string.Join(",", r.Made.Select(m => m.Id)) + "]")));

    private async Task<string> ListAsync(CaptureQuery? query = null, string? via = null, ItemOwner? owner = null) => Show(await RowsAsync(query, via, owner));

    [Fact]
    public async Task The_finds_of_a_post_stand_with_the_post_and_the_post_gives_them()
    {
        await StartAsync();
        await ItemAsync("alone");
        await PostWithFindsAsync("post", "f1", "f2", "f3", "f4", "f5");

        Assert.Equal("post[f1,f2,f3,f4,f5] alone", await ListAsync());
        Assert.Equal("f1<post f2<post f3<post f4<post f5<post", await ListAsync(via: "post"));
        Assert.Equal("f1<post f2<post f3<post f4<post f5<post", await ListAsync(Query(pageSize: 2), via: "post"));
        Assert.Equal("f3<post", await ListAsync(Query() with { Terms = ["f3"] }, via: "post"));
        Assert.Equal("", await ListAsync(via: "alone"));
        Assert.Equal("", await ListAsync(via: "unknown"));

        var row = (await RowsAsync())[0];
        Assert.Equal("Title post", (await RowsAsync(via: "post"))[0].Via!.Title);
        Assert.Equal(new OverviewNode("f1", CaptureClients.Found, "https://example.com/f1", "web", "Title f1", false, "2026-12-01T00:03:00.000Z"), row.Made[0]);
    }

    [Fact]
    public async Task A_find_of_two_posts_stands_with_the_first_one_only_and_each_post_gives_it()
    {
        await StartAsync();
        await PostWithFindsAsync("first", "shared");
        await ItemAsync("second");
        await MentionAsync("second", "shared");

        Assert.Equal("second first[shared]", await ListAsync());
        Assert.Equal("shared<first", await ListAsync(via: "first"));
        Assert.Equal("shared<first", await ListAsync(via: "second"));
    }

    [Fact]
    public async Task A_find_that_was_saved_by_hand_before_is_its_own_entry_and_not_counted_by_the_post()
    {
        await StartAsync();
        await ItemAsync("mine");
        await PostWithFindsAsync("post", "f1");
        await MentionAsync("post", "mine");

        Assert.Equal("post[f1] mine<post", await ListAsync());
        Assert.Equal("f1<post mine<post", await ListAsync(via: "post"));
    }

    [Theory]
    [InlineData("https://example.com/tool", "https://example.com/tool")]
    [InlineData("https://example.com/tool", "http://www.example.com/tool/?utm_source=x")]
    [InlineData("https://github.com/octo/tool", "github.com/Octo/Tool")]
    public async Task A_find_that_was_saved_by_hand_after_is_one_entry_the_saved_item(string found, string byHand)
    {
        await StartAsync();
        await PostWithFindsAsync("post");
        await FoundAsync("found", found);
        await MentionAsync("post", "found");
        await ItemAsync("mine", url: byHand);

        Assert.Equal("mine<post post", await ListAsync());
        Assert.Equal("found<post", await ListAsync(via: "post"));
        Assert.Equal("mine<post found<post post", await ListAsync(Query() with { Archived = ArchivedFilter.All }));
    }

    [Fact]
    public async Task An_archived_copy_saved_by_hand_leaves_the_find_with_its_post()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "found");
        await ItemAsync("mine", url: "https://example.com/found", archived: true);

        Assert.Equal("post[found]", await ListAsync());
    }

    [Fact]
    public async Task A_find_of_two_posts_belongs_to_the_post_that_was_captured_first_also_when_it_was_read_last()
    {
        await StartAsync();
        await ItemAsync("first");
        await ItemAsync("second");
        await FoundAsync("shared");
        await MentionAsync("second", "shared");
        await MentionAsync("first", "shared");

        Assert.Equal("second first[shared]", await ListAsync());
        Assert.Equal("shared<first", await ListAsync(via: "second"));
    }

    [Fact]
    public async Task A_post_gives_its_finds_in_its_own_order_when_an_archived_post_named_one_of_them_first()
    {
        await StartAsync();
        await PostWithFindsAsync("first", "shared");
        await PostWithFindsAsync("second", "b1", "b2", "b3", "b4", "b5");
        await MentionAsync("second", "shared");
        await stores.Items.UpdateAsync(new OwnerScope(OwnerA, false), "first", i => i with { ArchivedAt = i.UpdatedAt }, Ct);

        Assert.Equal("second[b1,b2,b3,b4,b5,shared]", await ListAsync());
    }

    [Fact]
    public async Task A_post_that_was_read_last_gives_its_finds_in_its_own_order()
    {
        await StartAsync();
        await ItemAsync("first");
        await ItemAsync("second");
        await FoundAsync("own");
        await FoundAsync("shared");
        await MentionAsync("second", "shared");
        await MentionAsync("first", "own");
        await MentionAsync("first", "shared");

        Assert.Equal("second first[own,shared]", await ListAsync());
    }

    [Fact]
    public async Task A_saved_copy_is_the_one_entry_when_the_post_is_archived()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "found");
        await ItemAsync("mine", url: "https://example.com/found");
        await stores.Items.UpdateAsync(new OwnerScope(OwnerA, false), "post", i => i with { ArchivedAt = i.UpdatedAt }, Ct);

        Assert.Equal("mine<post", await ListAsync());
        Assert.Equal("found<post", await ListAsync(via: "post"));
    }

    [Fact]
    public async Task A_saved_copy_is_the_one_entry_when_the_post_is_deleted()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "found");
        await ItemAsync("mine", url: "https://example.com/found");
        Assert.True(await stores.Items.DeleteAsync(new OwnerScope(OwnerA, false), "post", Ct));

        Assert.Equal("mine", await ListAsync());
        Assert.Equal("mine found", await ListAsync(Query() with { Terms = ["found"], Archived = ArchivedFilter.All, SourceTypes = ["web"] }));
    }

    [Fact]
    public async Task A_saved_copy_of_a_find_of_a_find_is_the_one_entry()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "video");
        await FoundAsync("tool");
        await MentionAsync("video", "tool");
        await ItemAsync("mine", url: "https://example.com/tool");

        Assert.Equal("mine<video post[video]", await ListAsync());
        Assert.Equal("tool<video", await ListAsync(via: "video"));

        Assert.True(await stores.Items.DeleteAsync(new OwnerScope(OwnerA, false), "post", Ct));

        Assert.Equal("mine<video video", await ListAsync());
    }

    [Fact]
    public async Task The_finds_of_a_find_with_a_saved_copy_are_not_lost()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "video");
        await FoundAsync("tool");
        await MentionAsync("video", "tool");
        await ItemAsync("mine", url: "https://example.com/video");
        await stores.Items.UpdateAsync(new OwnerScope(OwnerA, false), "post", i => i with { ArchivedAt = i.UpdatedAt }, Ct);

        Assert.Equal("mine<post tool<video", await ListAsync());
    }

    [Fact]
    public async Task The_finds_of_an_archived_post_are_their_own_entries_until_another_post_holds_them()
    {
        await StartAsync();
        await ItemAsync("post");
        await FoundAsync("only");
        await FoundAsync("shared");
        await MentionAsync("post", "only");
        await MentionAsync("post", "shared");
        await ItemAsync("other");
        await MentionAsync("other", "shared");
        await stores.Items.UpdateAsync(new OwnerScope(OwnerA, false), "post", i => i with { ArchivedAt = i.UpdatedAt }, Ct);

        Assert.Equal("other[shared] only<post", await ListAsync());
        Assert.Equal("only<post shared<other", await ListAsync(via: "post"));
    }

    [Fact]
    public async Task An_archived_find_is_not_counted_and_the_archive_gives_it()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "f1", "f2");
        await stores.Items.UpdateAsync(new OwnerScope(OwnerA, false), "f1", i => i with { ArchivedAt = i.UpdatedAt }, Ct);

        Assert.Equal("post[f2]", await ListAsync());
        Assert.Equal("f2<post", await ListAsync(via: "post"));
        Assert.Equal("f1<post", await ListAsync(Query() with { Archived = ArchivedFilter.Archived }));
        Assert.Equal("f1<post f2<post", await ListAsync(Query() with { Archived = ArchivedFilter.All }, via: "post"));
    }

    [Fact]
    public async Task The_finds_of_a_deleted_post_come_back()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "only", "shared");
        await ItemAsync("other");
        await MentionAsync("other", "shared");

        Assert.True(await stores.Items.DeleteAsync(new OwnerScope(OwnerA, false), "post", Ct));

        Assert.Equal("other[shared] only", await ListAsync());
        Assert.Equal("", await ListAsync(via: "post"));
    }

    [Fact]
    public async Task A_find_of_a_find_is_not_lost()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "video");
        await FoundAsync("tool");
        await MentionAsync("video", "tool");

        Assert.Equal("tool<video post[video]", await ListAsync());
        Assert.Equal("tool<video", await ListAsync(via: "video"));
    }

    [Fact]
    public async Task A_find_whose_post_is_archived_holds_its_own_finds()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "video");
        await FoundAsync("tool");
        await MentionAsync("video", "tool");
        await stores.Items.UpdateAsync(new OwnerScope(OwnerA, false), "post", i => i with { ArchivedAt = i.UpdatedAt }, Ct);

        Assert.Equal("video<post[tool]", await ListAsync());
    }

    [Fact]
    public async Task A_find_whose_post_is_deleted_holds_its_own_finds()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "video");
        await FoundAsync("tool");
        await MentionAsync("video", "tool");
        Assert.True(await stores.Items.DeleteAsync(new OwnerScope(OwnerA, false), "post", Ct));

        Assert.Equal("video[tool]", await ListAsync());
    }

    [Fact]
    public async Task Two_finds_that_name_each_other_are_both_entries()
    {
        await StartAsync();
        await FoundAsync("x");
        await FoundAsync("y");
        await MentionAsync("x", "y");
        await MentionAsync("y", "x");

        Assert.Equal("y<x x<y", await ListAsync());
    }

    [Theory]
    [InlineData("search")]
    [InlineData("status")]
    [InlineData("sourceType")]
    [InlineData("tag")]
    [InlineData("untagged")]
    [InlineData("archived")]
    public async Task With_a_search_or_a_filter_each_match_is_its_own_entry(string filter)
    {
        await StartAsync();
        var archived = filter == "archived";
        await ItemAsync("post", tags: filter == "untagged" ? null : ["t"], archived: archived, note: "needle");
        await ItemAsync("found", CaptureClients.Found, tags: filter == "untagged" ? null : ["t"], archived: archived, note: "needle");
        await MentionAsync("post", "found");
        var query = filter switch
        {
            "search" => Query(1) with { Terms = ["needle"] },
            "status" => Query(1) with { Statuses = ["summarised"] },
            "sourceType" => Query(1) with { SourceTypes = ["web"] },
            "tag" => Query(1) with { Tags = ["t"] },
            "untagged" => Query(1) with { Untagged = true },
            _ => Query(1) with { Archived = ArchivedFilter.Archived },
        };

        Assert.Equal("found<post post", await ListAsync(query));
    }

    [Fact]
    public async Task Paging_over_200_entries_with_finds_on_the_borders_gives_each_entry_once_and_no_empty_page()
    {
        await StartAsync();
        var expected = new List<string>();
        for (var i = 0; i < 200; i++)
        {
            var post = $"p{i:D3}";
            await ItemAsync(post);
            var finds = i % 7 == 0 ? Enumerable.Range(0, 12).Select(f => $"{post}f{f}").ToArray() : [];
            foreach (var find in finds)
            {
                await FoundAsync(find);
                await MentionAsync(post, find);
            }

            expected.Insert(0, post);
        }

        foreach (var pageSize in new[] { 1, 7, 10, 100 })
        {
            var rows = await RowsAsync(Query(pageSize));
            Assert.Equal(expected, rows.Select(r => r.Item.Id));
            Assert.Equal(29 * 12, rows.Sum(r => r.Made.Count));
        }
    }

    [Fact]
    public async Task Each_user_gets_only_the_own_finds_and_posts()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "find");
        await ItemAsync("theirs", owner: OwnerB);
        await FoundAsync("theirFind", "https://example.com/find", OwnerB);
        await MentionAsync("theirs", "theirFind", OwnerB);
        await ItemAsync("theirCopy", url: "https://example.com/find", owner: OwnerB);

        Assert.Equal("post[find]", await ListAsync());
        Assert.Equal("theirCopy<theirs theirs", await ListAsync(owner: OwnerB));
        Assert.Equal("", await ListAsync(via: "theirs"));
        Assert.Equal("", await ListAsync(via: "post", owner: OwnerB));
    }

    [Fact]
    public async Task A_continuation_token_belongs_to_its_list()
    {
        await StartAsync();
        await PostWithFindsAsync("post", "f1", "f2");
        await ItemAsync("other");
        var scope = new OwnerScope(OwnerA, false);
        var overview = (await stores.Overview.ListAsync(scope, Query(1), null, Ct)).ContinuationToken;
        var ofPost = (await stores.Overview.ListAsync(scope, Query(1), "post", Ct)).ContinuationToken;
        var list = (await stores.Items.ListAsync(scope, Query(1), Ct)).ContinuationToken;

        foreach (var (token, via) in new[] { (list, (string?)null), (ofPost, null), (overview, "post"), (ofPost, "other") })
        {
            await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => stores.Overview.ListAsync(scope, Query(1, token), via, Ct));
        }

        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => stores.Items.ListAsync(scope, Query(1, overview), Ct));
    }

    private static readonly string[] Ranked = ["h", "c", "j", "a", "f", "b", "i", "e", "g", "d"];

    private async Task RankedPostAsync()
    {
        await StartAsync();
        await ItemAsync("post", sourceType: "instagram");
        foreach (var find in Ranked)
        {
            await ItemAsync(find, CaptureClients.Found, atMinute: 1, tags: find is "c" or "i" ? ["t"] : null);
            await MentionAsync("post", find);
        }
    }

    private async Task<string> IdsAsync(CaptureQuery query, string via) => string.Join(" ", (await RowsAsync(query, via)).Select(r => r.Item.Id));

    [Theory]
    [InlineData(3)]
    [InlineData(50)]
    public async Task The_finds_of_one_moment_are_in_the_order_of_the_post_on_each_read(int pageSize)
    {
        await RankedPostAsync();

        Assert.Equal("h c j a f b i e g d", await IdsAsync(Query(pageSize), "post"));
        Assert.Equal("h c j a f b i e g d", await IdsAsync(Query(pageSize), "post"));
        Assert.Equal(Ranked, (await RowsAsync())[0].Made.Select(m => m.Id));
    }

    [Fact]
    public async Task A_find_of_two_posts_has_its_own_place_in_each()
    {
        await RankedPostAsync();
        await ItemAsync("other");
        await MentionAsync("other", "d");
        await MentionAsync("other", "h");

        Assert.Equal("h c j a f b i e g d", await IdsAsync(Query(3), "post"));
        Assert.Equal("d h", await IdsAsync(Query(1), "other"));
    }

    [Fact]
    public async Task An_archived_find_and_a_filter_keep_the_order_of_the_post()
    {
        await RankedPostAsync();
        await stores.Items.UpdateAsync(new OwnerScope(OwnerA, false), "f", i => i with { ArchivedAt = i.UpdatedAt }, Ct);

        Assert.Equal("h c j a b i e g d", await IdsAsync(Query(3), "post"));
        Assert.Equal("h c j a f b i e g d", await IdsAsync(Query(3) with { Archived = ArchivedFilter.All }, "post"));
        Assert.Equal("c i", await IdsAsync(Query(1) with { Tags = ["t"] }, "post"));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("j")]
    public async Task A_delete_between_two_pages_loses_no_find(string deleted)
    {
        await RankedPostAsync();
        var scope = new OwnerScope(OwnerA, false);
        var first = await stores.Overview.ListAsync(scope, Query(4), "post", Ct);
        Assert.True(await stores.Items.DeleteAsync(scope, deleted, Ct));

        Assert.Equal("f b i e g d", await IdsAsync(Query(4, first.ContinuationToken), "post"));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("x,a")]
    public async Task A_token_with_no_place_in_the_post_is_not_valid(string position)
    {
        await RankedPostAsync();
        var token = KeysetToken.Encode(OverviewGroups.ForList(Query(), "post"), "2026-12-01T00:01:00.000Z", position);

        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => stores.Overview.ListAsync(new OwnerScope(OwnerA, false), Query(3, token), "post", Ct));
    }

}
