using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared AskStore suite (D108): create, owner-filtered and worker reads, paged list, status and completion.</summary>
public abstract class AskStoreContract
{
    private static readonly ItemOwner Owner = new("github", "42");
    private static readonly ItemOwner OtherUser = new("github", "43");
    private static readonly ItemOwner OtherProvider = new("aad", "42");
    private const string Evidence = """{"items":[{"id":"item-a"}],"claims":[],"entities":[],"topics":[]}""";

    private readonly FakeClock clock = new();

    /// <summary>An empty ask store that reads the time from <paramref name="time"/>.</summary>
    protected abstract Task<IAskStore> EmptyStoreAsync(TimeProvider time);

    [Fact]
    public async Task A_created_ask_is_pending_and_reads_back_with_a_new_uuid()
    {
        var store = await EmptyStoreAsync(clock);

        var ask = await store.CreateAsync(Owner, "What do I know?", CancellationToken.None);
        var second = await store.CreateAsync(Owner, "What do I know?", CancellationToken.None);

        Assert.True(Guid.TryParseExact(ask.Id, "D", out _));
        Assert.NotEqual(ask.Id, second.Id);
        foreach (var read in new[] { ask, await store.GetAsync(Owner, ask.Id, CancellationToken.None), await store.GetForWorkerAsync(ask.Id, CancellationToken.None) })
        {
            Assert.NotNull(read);
            Assert.Equal(
                (ask.Id, Owner, "What do I know?", "pending", (string?)null, (string?)null, "2026-12-02T12:00:00.000Z", (string?)null, (string?)null),
                (read.Id, read.Owner, read.Question, read.Status, read.Answer, read.EvidenceJson, read.CreatedAt, read.AnsweredAt, read.Error));
            Assert.Empty(read.Citations);
        }
    }

    [Fact]
    public async Task Get_by_another_owner_or_of_an_unknown_id_answers_null()
    {
        var store = await EmptyStoreAsync(clock);
        var ask = await store.CreateAsync(Owner, "q", CancellationToken.None);

        Assert.Null(await store.GetAsync(OtherUser, ask.Id, CancellationToken.None));
        Assert.Null(await store.GetAsync(OtherProvider, ask.Id, CancellationToken.None));
        Assert.Null(await store.GetAsync(Owner, "missing", CancellationToken.None));
        Assert.Null(await store.GetForWorkerAsync("missing", CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(10)]
    public async Task List_pages_the_owners_asks_newest_first_with_ties_by_id(int pageSize)
    {
        var store = await EmptyStoreAsync(clock);
        var oldest = await store.CreateAsync(Owner, "oldest", CancellationToken.None);
        clock.Now += TimeSpan.FromMinutes(1);
        var tied = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            tied.Add((await store.CreateAsync(Owner, "tied", CancellationToken.None)).Id);
        }

        await store.CreateAsync(OtherUser, "not mine", CancellationToken.None);
        await store.CreateAsync(OtherProvider, "not mine either", CancellationToken.None);
        clock.Now += TimeSpan.FromMinutes(1);
        var newest = await store.CreateAsync(Owner, "newest", CancellationToken.None);

        var ids = new List<string>();
        string? token = null;
        do
        {
            var page = await store.ListAsync(Owner, token, pageSize, CancellationToken.None);
            Assert.InRange(page.Items.Count, 1, pageSize);
            ids.AddRange(page.Items.Select(a => a.Id));
            token = page.ContinuationToken;
        }
        while (token is not null);

        Assert.Equal([newest.Id, .. tied.Order(StringComparer.Ordinal), oldest.Id], ids);
    }

    [Fact]
    public async Task A_new_ask_does_not_shift_the_next_page()
    {
        var store = await EmptyStoreAsync(clock);
        var older = await store.CreateAsync(Owner, "older", CancellationToken.None);
        clock.Now += TimeSpan.FromMinutes(1);
        await store.CreateAsync(Owner, "newer", CancellationToken.None);
        var first = await store.ListAsync(Owner, null, 1, CancellationToken.None);

        clock.Now += TimeSpan.FromMinutes(1);
        await store.CreateAsync(Owner, "newest", CancellationToken.None);
        var next = await store.ListAsync(Owner, first.ContinuationToken, 1, CancellationToken.None);

        Assert.Equal(older.Id, Assert.Single(next.Items).Id);
        Assert.Null(next.ContinuationToken);
    }

    [Fact]
    public async Task List_of_an_owner_with_no_asks_is_empty()
    {
        var store = await EmptyStoreAsync(clock);
        await store.CreateAsync(OtherUser, "not mine", CancellationToken.None);

        var page = await store.ListAsync(Owner, null, 20, CancellationToken.None);

        Assert.Empty(page.Items);
        Assert.Null(page.ContinuationToken);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a token!")]
    [InlineData("bm90LWEtdG9rZW4")] // base64url of "not-a-token"
    public async Task A_bad_token_throws(string token)
    {
        var store = await EmptyStoreAsync(clock);

        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => store.ListAsync(Owner, token, 20, CancellationToken.None));
    }

    [Fact]
    public async Task Set_status_writes_status_and_error()
    {
        var store = await EmptyStoreAsync(clock);
        var ask = await store.CreateAsync(Owner, "q", CancellationToken.None);

        Assert.True(await store.SetStatusAsync(ask.Id, AskStatus.WaitingQuota, "boom", CancellationToken.None));
        var waiting = (await store.GetAsync(Owner, ask.Id, CancellationToken.None))!;
        Assert.Equal(("waiting-quota", "boom"), (waiting.Status, waiting.Error));

        Assert.True(await store.SetStatusAsync(ask.Id, AskStatus.Answering, null, CancellationToken.None));
        var answering = (await store.GetAsync(Owner, ask.Id, CancellationToken.None))!;
        Assert.Equal(("answering", (string?)null, (string?)null), (answering.Status, answering.Error, answering.AnsweredAt));
    }

    [Theory]
    [InlineData(AskStatus.Answered)]
    [InlineData(AskStatus.Failed)]
    public async Task A_final_ask_does_not_change(string final)
    {
        var store = await EmptyStoreAsync(clock);
        var ask = await store.CreateAsync(Owner, "q", CancellationToken.None);
        Assert.True(final == AskStatus.Answered
            ? await store.CompleteAsync(ask.Id, "first", ["item-a"], Evidence, CancellationToken.None)
            : await store.SetStatusAsync(ask.Id, AskStatus.Failed, "boom", CancellationToken.None));
        var before = (await store.GetAsync(Owner, ask.Id, CancellationToken.None))!;
        clock.Now += TimeSpan.FromSeconds(30);

        Assert.False(await store.SetStatusAsync(ask.Id, AskStatus.Answering, null, CancellationToken.None));
        Assert.False(await store.CompleteAsync(ask.Id, "second", ["item-b"], Evidence, CancellationToken.None));

        var after = (await store.GetAsync(Owner, ask.Id, CancellationToken.None))!;
        Assert.Equal(
            (final, before.Answer, before.AnsweredAt, before.Error, before.EvidenceJson),
            (after.Status, after.Answer, after.AnsweredAt, after.Error, after.EvidenceJson));
        Assert.Equal(before.Citations, after.Citations);
    }

    [Fact]
    public async Task Complete_sets_the_answer_citations_evidence_status_and_time_and_clears_the_error()
    {
        var store = await EmptyStoreAsync(clock);
        var ask = await store.CreateAsync(Owner, "q", CancellationToken.None);
        await store.SetStatusAsync(ask.Id, AskStatus.Answering, "old error", CancellationToken.None);
        clock.Now += TimeSpan.FromSeconds(30);

        Assert.True(await store.CompleteAsync(ask.Id, "It is [1] and [2].", ["item-b", "item-a"], Evidence, CancellationToken.None));

        var answered = (await store.GetAsync(Owner, ask.Id, CancellationToken.None))!;
        Assert.Equal(
            ("answered", "It is [1] and [2].", "2026-12-02T12:00:00.000Z", "2026-12-02T12:00:30.000Z", (string?)null),
            (answered.Status, answered.Answer, answered.CreatedAt, answered.AnsweredAt, answered.Error));
        Assert.Equal(["item-b", "item-a"], answered.Citations);
        // A store may reformat the JSON, so compare the values.
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Evidence), JsonNode.Parse(answered.EvidenceJson!)));
    }

    [Fact]
    public async Task Set_status_and_complete_of_a_missing_id_answer_false()
    {
        var store = await EmptyStoreAsync(clock);

        Assert.False(await store.SetStatusAsync("missing", AskStatus.Failed, "boom", CancellationToken.None));
        Assert.False(await store.CompleteAsync("missing", "a", [], Evidence, CancellationToken.None));
        Assert.Null(await store.GetForWorkerAsync("missing", CancellationToken.None));
    }
}
