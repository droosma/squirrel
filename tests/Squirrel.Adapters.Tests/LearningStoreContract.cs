using Squirrel.Core;

namespace Squirrel.Tests;

public abstract class LearningStoreContract
{
    protected abstract Task<LearningStores> EmptyStoresAsync(TimeProvider time);

    protected sealed record LearningStores(ICaptureStore Items, IKnowledgeStore Knowledge, ILearningStore Learnings);

    private static readonly KnowledgeOwner Me = new("github", "1");

    private static readonly KnowledgeOwner Other = new("aad", "1");

    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly FakeClock clock = new();

    private LearningStores stores = null!;

    private ILearningStore Store => stores.Learnings;

    private async Task StartAsync() => stores = await EmptyStoresAsync(clock);

    private async Task<string> ItemAsync(string id, string sourceType = "web", KnowledgeOwner? owner = null, bool ownerless = false)
    {
        var of = owner ?? Me;
        clock.Now += TimeSpan.FromMinutes(1);
        await stores.Items.CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, "Title", null, null, sourceType, CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", "Summary", [], [], null, "2026-12-01T00:00:00.000Z")
        { Owner = ownerless ? null : new ItemOwner(of.Provider, of.UserId) }, Ct);
        return id;
    }

    private static LearningEntry Entry(string text, int position = 0, string? join = null, string? ask = null) =>
        new(text, "why " + text, "how " + text, "quote " + text, position, join, ask);

    private async Task<IReadOnlyList<string>> ReplaceAsync(string itemId, params LearningEntry[] entries)
    {
        clock.Now += TimeSpan.FromMinutes(1);
        return (await Store.ReplaceForItemAsync(Me, itemId, entries, Ct)).Ids;
    }

    private async Task<string> LearnAsync(string itemId, string text, string? join = null, string? ask = null) =>
        Assert.Single(await ReplaceAsync(await ItemAsync(itemId), Entry(text, join: join, ask: ask)));

    private async Task<LearningDetail> DetailAsync(string id) => Assert.IsType<LearningDetail>(await Store.GetAsync(Me, id, Ct));

    private async Task<string[]> SourcesAsync(string id) => (await DetailAsync(id)).Sources.Select(s => s.ItemId).ToArray();

    private async Task<string[]> AsksAsync(string id) => (await DetailAsync(id)).Asks.Select(a => a.Id).ToArray();

    private Task<LearningPage> ListAsync(string sort = LearningSorts.Heard, bool todo = false, string? topicId = null, string? token = null) =>
        Store.ListAsync(Me, new LearningQuery(sort, todo, topicId, token), Ct);

    private Task MentionAsync(string from, string to) =>
        stores.Knowledge.AddLinkAsync(Me, new KnowledgeLink(KnowledgeModel.Mentions, from, to, "model", from), Ct);

    private async Task<string> TopicAsync(string name, params string[] itemIds)
    {
        var topic = (await stores.Knowledge.CreateTopicAsync(Me, name, "topic", "active", null, null, Ct))!;
        foreach (var id in itemIds)
        {
            Assert.True(await stores.Knowledge.AddLinkAsync(Me, new KnowledgeLink("item-topic", id, topic.Id, "model", id), Ct));
        }

        return topic.Id;
    }

    private Task DeleteItemAsync(string id) => stores.Items.DeleteAsync(new OwnerScope(new ItemOwner(Me.Provider, Me.UserId), false), id, Ct);

    [Fact]
    public async Task A_replaced_item_has_a_learning_for_each_entry_with_its_own_words()
    {
        await StartAsync();
        await ItemAsync("a");

        var ids = await ReplaceAsync("a", Entry("two", 1), Entry("one", 0));

        var listed = await Store.ListForItemAsync(Me, "a", Ct);
        Assert.Equal([ids[1], ids[0]], listed.Select(l => l.Id));
        Assert.Equal(new ItemLearning("one", "why one", "how one", "quote one", 0, true), listed[0].Item);
        Assert.Equal(("one", "why one", "how one", 1, 1, false), (listed[0].Text, listed[0].Why, listed[0].How, listed[0].Links, listed[0].Sources, listed[0].Done));
        var source = Assert.Single((await DetailAsync(ids[1])).Sources);
        Assert.Equal(new LearningSource("a", "one", "quote one", true, null), source);
    }

    [Fact]
    public async Task The_details_of_all_learnings_are_the_same_as_each_one()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        var second = await LearnAsync("b", "two", ask: first);
        await LearnAsync("c", "one", join: first);
        await MentionAsync("c", "a");
        await stores.Learnings.ReplaceForItemAsync(Other, await ItemAsync("d", owner: Other), [Entry("theirs")], Ct);

        var all = await Store.ListDetailsAsync(Me, Ct);

        Assert.Equal([second, first], all.Select(d => d.Learning.Id));
        foreach (var detail in all)
        {
            var one = await DetailAsync(detail.Learning.Id);
            Assert.Equal(one.Learning, detail.Learning);
            Assert.Equal(one.Sources, detail.Sources);
            Assert.Equal(one.Asks, detail.Asks);
        }

        Assert.Equal(["c", "a"], all[1].Sources.Select(s => s.ItemId).Order(StringComparer.Ordinal).Reverse());
        Assert.Equal(first, Assert.Single(all[0].Asks).Id);
    }

    [Fact]
    public async Task A_second_run_keeps_the_ids_the_tick_and_the_other_sources()
    {
        await StartAsync();
        await ItemAsync("a");
        var ids = await ReplaceAsync("a", Entry("one"), Entry("two", 1));
        await LearnAsync("b", "same as one", join: ids[0]);
        await Store.SetDoneAsync(Me, ids[0], true, Ct);

        var again = await ReplaceAsync("a", Entry("one"), Entry("two", 1));

        Assert.Equal(ids, again);
        var detail = await DetailAsync(ids[0]);
        Assert.True(detail.Learning.Done);
        Assert.Equal(["a", "b"], detail.Sources.Select(s => s.ItemId));
        Assert.Equal(["a"], await SourcesAsync(ids[1]));
        Assert.Equal(2, (await ListAsync()).Total);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(89)]
    [InlineData(88)]
    public async Task A_learning_that_was_cut_gets_its_whole_text_and_keeps_its_id_tick_and_links(int cut)
    {
        await StartAsync();
        var whole = new string('a', cut) + " and the rest";
        var id = await LearnAsync("a", whole[..cut]);
        await LearnAsync("b", "the same idea", join: id);
        await Store.SetDoneAsync(Me, id, true, Ct);

        Assert.Equal([id], await ReplaceAsync("a", Entry(whole)));

        var detail = await DetailAsync(id);
        Assert.Equal((whole, true), (detail.Learning.Text, detail.Learning.Done));
        Assert.Equal(["a", "b"], detail.Sources.Select(s => s.ItemId).Order());
    }

    [Theory]
    [InlineData(87)]
    [InlineData(91)]
    public async Task A_text_that_no_release_cut_is_another_learning_when_it_grows(int length)
    {
        await StartAsync();
        var whole = new string('a', length) + " and the rest";
        var id = await LearnAsync("a", whole[..length]);

        Assert.NotEqual(id, Assert.Single(await ReplaceAsync("a", Entry(whole))));
    }

    [Fact]
    public async Task A_learning_that_a_run_leaves_without_a_source_is_deleted()
    {
        await StartAsync();
        var old = await LearnAsync("a", "one");

        var id = Assert.Single(await ReplaceAsync("a", Entry("new words")));

        Assert.NotEqual(old, id);
        Assert.Null(await Store.GetAsync(Me, old, Ct));
        Assert.Empty(await ReplaceAsync("a"));
        Assert.Equal(0, (await ListAsync()).Total);
    }

    [Fact]
    public async Task A_ticked_learning_that_a_run_leaves_without_a_source_stays_and_can_get_one_again()
    {
        await StartAsync();
        var ticked = await LearnAsync("a", "one");
        var other = await LearnAsync("b", "two");
        await Store.SetDoneAsync(Me, ticked, true, Ct);

        await ReplaceAsync("a");

        var detail = await DetailAsync(ticked);
        Assert.Equal(("one", true, 0, 0), (detail.Learning.Text, detail.Learning.Done, detail.Learning.Links, detail.Learning.Sources));
        Assert.Empty(detail.Sources);
        var page = await ListAsync();
        Assert.Equal((2, 1, 1), (page.Total, page.Done, page.Links));
        Assert.Equal([other, ticked], page.Learnings.Select(l => l.Id));
        Assert.Contains(await Store.CandidatesAsync(Me, "a", ["one"], 80, Ct), l => l.Id == ticked);

        Assert.Equal([ticked], await ReplaceAsync("a", Entry("one again", join: ticked)));
        detail = await DetailAsync(ticked);
        Assert.Equal(("one again", true, 1), (detail.Learning.Text, detail.Learning.Done, detail.Learning.Links));
    }

    [Fact]
    public async Task A_learning_without_a_source_stays_when_the_user_unticks_it()
    {
        await StartAsync();
        var id = await LearnAsync("a", "one");
        await Store.SetDoneAsync(Me, id, true, Ct);
        await ReplaceAsync("a");

        var open = await Store.SetDoneAsync(Me, id, false, Ct);
        await ReplaceAsync("a");

        Assert.Equal((false, 0, 0), (open!.Done, open.Links, open.Sources));
        Assert.Equal([id], (await ListAsync(todo: true)).Learnings.Select(l => l.Id));
        Assert.True((await Store.SetDoneAsync(Me, id, true, Ct))!.Done);

        await Store.SetDoneAsync(Me, id, false, Ct);
        await ReplaceAsync("a", Entry("one", join: id));
        await DeleteItemAsync("a");

        Assert.Null(await Store.GetAsync(Me, id, Ct));
    }

    [Fact]
    public async Task A_delete_of_an_item_takes_a_ticked_learning_that_only_it_had()
    {
        await StartAsync();
        var id = await LearnAsync("a", "one");
        await Store.SetDoneAsync(Me, id, true, Ct);

        await DeleteItemAsync("a");

        Assert.Null(await Store.GetAsync(Me, id, Ct));
    }

    [Fact]
    public async Task Two_entries_never_go_to_one_learning()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        await ItemAsync("b");

        var ids = await ReplaceAsync("b", Entry("x", 0, first), Entry("y", 1, first), Entry("z", 2, "gone"));

        Assert.Equal(first, ids[0]);
        Assert.Equal(3, ids.Distinct().Count());
        Assert.Equal(3, (await ListAsync()).Total);
    }

    [Fact]
    public async Task A_split_stays_split_and_the_last_answer_of_the_owner_counts()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        await LearnAsync("b", "other words", join: first);
        await Store.SetDoneAsync(Me, first, true, Ct);

        var split = await Store.SplitAsync(Me, first, "b", Ct);

        Assert.Equal(SplitStatus.Split, split.Status);
        var apart = await DetailAsync(split.Id!);
        Assert.Equal(("other words", false), (apart.Learning.Text, apart.Learning.Done));
        Assert.Equal(["a"], await SourcesAsync(first));
        Assert.Equal([split.Id!], await ReplaceAsync("b", Entry("reworded", join: first)));
        Assert.Equal(["a"], await SourcesAsync(first));

        Assert.Equal(first, await Store.AnswerAsync(Me, first, split.Id!, true, Ct));
        Assert.Equal([first], await ReplaceAsync("b", Entry("reworded", join: first)));
        Assert.Equal(["a", "b"], await SourcesAsync(first));
    }

    [Fact]
    public async Task A_refused_join_counts_as_none_when_another_entry_takes_the_learning_of_the_item()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        await LearnAsync("b", "two", join: first);
        var apart = (await Store.SplitAsync(Me, first, "b", Ct)).Id!;

        var ids = await ReplaceAsync("b", Entry("two", 0), Entry("three", 1, first));

        Assert.Equal(apart, ids[0]);
        Assert.DoesNotContain(ids[1], new[] { first, apart });
        Assert.Equal(["a"], await SourcesAsync(first));
    }

    [Fact]
    public async Task A_run_keeps_both_learnings_of_a_different_pair_that_the_item_had()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        var second = await LearnAsync("b", "nine");
        await ItemAsync("c");
        await ReplaceAsync("c", Entry("one", 0, first), Entry("nine", 1, second));
        await Store.AnswerAsync(Me, first, second, false, Ct);
        await Store.SetDoneAsync(Me, first, true, Ct);

        var ids = await ReplaceAsync("c", Entry("one changed", 0, first), Entry("nine changed", 1, second));

        Assert.Equal([first, second], ids);
        Assert.True((await DetailAsync(first)).Learning.Done);
        Assert.Equal(["a", "c"], await SourcesAsync(first));
        Assert.Equal(["b", "c"], await SourcesAsync(second));
    }

    [Fact]
    public async Task A_split_of_the_only_source_or_of_no_source_is_refused()
    {
        await StartAsync();
        var id = await LearnAsync("a", "one");

        Assert.Equal(new SplitResult(SplitStatus.LastSource, null), await Store.SplitAsync(Me, id, "a", Ct));
        Assert.Equal(new SplitResult(SplitStatus.NotFound, null), await Store.SplitAsync(Me, id, "b", Ct));
    }

    [Fact]
    public async Task A_question_is_stored_until_the_item_runs_without_it_and_never_for_a_different_pair()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        var second = await LearnAsync("b", "two", ask: first);

        Assert.Equal([first], await AsksAsync(second));
        Assert.Equal(new LearningAsk(second, "two", "why two"), Assert.Single((await DetailAsync(first)).Asks));

        await ReplaceAsync("b", Entry("two"));
        Assert.Empty(await AsksAsync(first));

        Assert.Equal(first, await Store.AnswerAsync(Me, first, second, false, Ct));
        await ReplaceAsync("b", Entry("two", ask: first));
        Assert.Empty(await AsksAsync(first));

        Assert.Equal([second], await ReplaceAsync("b", Entry("two", ask: second)));
        await ReplaceAsync("a", Entry("one", ask: "gone"));
        Assert.Empty(await AsksAsync(second));
        Assert.Empty(await AsksAsync(first));
    }

    [Fact]
    public async Task A_question_keeps_what_differs_on_both_sides_and_through_a_join()
    {
        await StartAsync();
        var kept = await LearnAsync("a", "kept");
        var gone = await LearnAsync("b", "gone");
        var asking = Assert.Single(await ReplaceAsync(await ItemAsync("c"), Entry("asking", ask: gone) with { AskReason = "One is wider." }));

        Assert.Equal("One is wider.", Assert.Single((await DetailAsync(asking)).Asks).Differs);
        Assert.Equal("One is wider.", Assert.Single((await DetailAsync(gone)).Asks).Differs);

        await Store.AnswerAsync(Me, kept, gone, true, Ct);

        Assert.Equal("One is wider.", Assert.Single((await DetailAsync(kept)).Asks).Differs);

        await ReplaceAsync("c", Entry("asking", ask: kept));
        Assert.Null(Assert.Single((await DetailAsync(kept)).Asks).Differs);
    }

    [Fact]
    public async Task A_learning_has_at_most_five_open_questions()
    {
        await StartAsync();
        var target = await LearnAsync("t", "target");
        for (var i = 0; i < 6; i++)
        {
            await LearnAsync($"a{i}", $"asks {i}", ask: target);
        }

        Assert.Equal(5, (await AsksAsync(target)).Length);
    }

    [Fact]
    public async Task Same_moves_sources_questions_and_pairs_and_keeps_a_double_source_once()
    {
        await StartAsync();
        var kept = await LearnAsync("a", "kept");
        var gone = await LearnAsync("b", "gone");
        var asked = await LearnAsync("c", "asked", ask: gone);
        var different = await LearnAsync("d", "different");
        await Store.AnswerAsync(Me, gone, different, false, Ct);
        await ItemAsync("both");
        await ReplaceAsync("both", Entry("kept here", 0, kept), Entry("gone here", 1, gone));
        await Store.SetDoneAsync(Me, gone, true, Ct);

        Assert.Equal(kept, await Store.AnswerAsync(Me, kept, gone, true, Ct));

        Assert.Null(await Store.GetAsync(Me, gone, Ct));
        var detail = await DetailAsync(kept);
        Assert.Equal(["a", "both", "b"], detail.Sources.Select(s => s.ItemId));
        Assert.Equal("kept here", detail.Sources[1].Text);
        Assert.False(detail.Learning.Done);
        Assert.Equal([asked], await AsksAsync(kept));
        Assert.Equal([different], await ReplaceAsync("d", Entry("different", join: kept)));
    }

    [Fact]
    public async Task Same_keeps_the_tick_of_both_and_a_different_pair_wins_over_a_question()
    {
        await StartAsync();
        var kept = await LearnAsync("a", "kept");
        var gone = await LearnAsync("b", "gone");
        var third = await LearnAsync("c", "third", ask: kept);
        await Store.AnswerAsync(Me, gone, third, false, Ct);
        await Store.SetDoneAsync(Me, kept, true, Ct);
        await Store.SetDoneAsync(Me, gone, true, Ct);

        await Store.AnswerAsync(Me, kept, gone, true, Ct);

        Assert.True((await DetailAsync(kept)).Learning.Done);
        Assert.Empty(await AsksAsync(kept));
        await ReplaceAsync("c", Entry("third", ask: kept));
        Assert.Empty(await AsksAsync(kept));
    }

    [Fact]
    public async Task Same_leaves_at_most_five_questions_and_drops_moved_ones()
    {
        await StartAsync();
        var kept = await LearnAsync("kept", "kept");
        var gone = await LearnAsync("gone", "gone");
        var own = new List<string>();
        var moved = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            own.Add(await LearnAsync($"k{i}", $"k{i}", ask: kept));
            moved.Add(await LearnAsync($"g{i}", $"g{i}", ask: gone));
        }

        await Store.AnswerAsync(Me, kept, gone, true, Ct);

        Assert.Equal(own.Append(moved.Order(StringComparer.Ordinal).First()).Order(StringComparer.Ordinal), await AsksAsync(kept));
    }

    [Fact]
    public async Task The_words_are_those_of_the_leading_source()
    {
        await StartAsync();
        await ItemAsync("reel", "instagram");
        var id = Assert.Single(await ReplaceAsync("reel", Entry("from the reel")));
        await LearnAsync("older", "from the older article", join: id);
        await ItemAsync("younger");
        await ItemAsync("post", "instagram");
        await MentionAsync("post", "younger");
        await ReplaceAsync("post", Entry("from the post", join: id));

        Assert.Equal("from the older article", (await DetailAsync(id)).Learning.Text);

        await ReplaceAsync("younger", Entry("from the mentioned article", join: id));
        var detail = await DetailAsync(id);
        Assert.Equal(("from the mentioned article", "why from the mentioned article", "how from the mentioned article"),
            (detail.Learning.Text, detail.Learning.Why, detail.Learning.How));
        Assert.Equal(["younger", "post", "older", "reel"], detail.Sources.Select(s => s.ItemId));
        Assert.Equal([true, false, false, false], detail.Sources.Select(s => s.Original));

        await DeleteItemAsync("younger");
        Assert.Equal("from the older article", (await DetailAsync(id)).Learning.Text);
    }

    [Fact]
    public async Task The_words_of_a_paper_come_before_those_of_an_older_reel()
    {
        await StartAsync();
        await ItemAsync("reel", "instagram");
        var id = Assert.Single(await ReplaceAsync("reel", Entry("from the reel")));
        await ItemAsync("paper", "arxiv");
        await ReplaceAsync("paper", Entry("from the paper", join: id));

        var detail = await DetailAsync(id);

        Assert.Equal("from the paper", detail.Learning.Text);
        Assert.Equal(["paper", "reel"], detail.Sources.Select(s => s.ItemId));
    }

    [Fact]
    public async Task A_delete_of_the_last_item_deletes_the_learning_and_its_questions()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        var second = await LearnAsync("b", "two", ask: first);
        var third = await LearnAsync("c", "three", ask: first);

        await DeleteItemAsync("b");

        Assert.Null(await Store.GetAsync(Me, second, Ct));
        Assert.Equal([third], await AsksAsync(first));

        await LearnAsync("d", "one too", join: third);
        await DeleteItemAsync("c");

        Assert.Equal(["d"], await SourcesAsync(third));
        Assert.Empty(await AsksAsync(first));
        await DeleteItemAsync("d");
        Assert.Null(await Store.GetAsync(Me, third, Ct));
        Assert.Equal(1, (await ListAsync()).Total);
    }

    [Fact]
    public async Task A_delete_of_an_item_during_a_join_leaves_each_learning_with_a_source()
    {
        await StartAsync();
        for (var i = 0; i < 20; i++)
        {
            var id = await LearnAsync($"a{i}", "one");
            var joining = await ItemAsync($"b{i}");

            var delete = Task.Run(() => DeleteItemAsync($"a{i}"));
            var replace = Task.Run(() => Store.ReplaceForItemAsync(Me, joining, [Entry("one", join: id)], Ct));
            await Task.WhenAll(delete, replace);

            var joined = Assert.Single((await replace).Ids);
            Assert.Equal([joining], await SourcesAsync(joined));
            if (joined != id)
            {
                Assert.Null(await Store.GetAsync(Me, id, Ct));
            }

            await DeleteItemAsync(joining);
        }
    }

    [Fact]
    public async Task A_mentioning_item_is_a_link_and_not_a_source_and_does_not_make_the_learning_known()
    {
        await StartAsync();
        await ItemAsync("article");
        await ItemAsync("reel", "instagram");
        await MentionAsync("reel", "article");
        var id = Assert.Single(await ReplaceAsync("reel", Entry("idea")));
        await ReplaceAsync("article", Entry("idea", join: id));

        var detail = await DetailAsync(id);

        Assert.Equal((2, 1), (detail.Learning.Links, detail.Learning.Sources));
        Assert.Equal(("article", true, (string?)null), (detail.Sources[0].ItemId, detail.Sources[0].Original, detail.Sources[0].About));
        Assert.Equal("article", detail.Sources[1].About);
        Assert.True((await Store.ListForItemAsync(Me, "article", Ct))[0].Item!.IsNew);

        await LearnAsync("third", "idea", join: id);
        Assert.False((await Store.ListForItemAsync(Me, "third", Ct))[0].Item!.IsNew);
        Assert.True((await Store.ListForItemAsync(Me, "reel", Ct))[0].Item!.IsNew);
        await ReplaceAsync("third", Entry("idea", join: id));
        await ReplaceAsync("reel", Entry("idea", join: id));
        Assert.True((await Store.ListForItemAsync(Me, "reel", Ct))[0].Item!.IsNew);
    }

    [Fact]
    public async Task Candidates_are_those_of_the_item_then_of_its_topics_then_with_a_word_in_common()
    {
        await StartAsync();
        var mine = await LearnAsync("mine", "alpha");
        var word = await LearnAsync("word", "hooks guard rules");
        var single = await LearnAsync("single", "beta");
        var heard = await LearnAsync("heard", "gamma");
        await LearnAsync("heard2", "gamma", join: heard);
        await LearnAsync("unrelated", "the delta");
        await TopicAsync("rust", "mine", "single", "heard");

        var all = await Store.CandidatesAsync(Me, "mine", ["about the Hooks", "alpha"], 10, Ct);

        Assert.Equal([mine, heard, single, word], all.Select(l => l.Id));
        Assert.Equal([mine, heard], (await Store.CandidatesAsync(Me, "mine", ["hooks"], 2, Ct)).Select(l => l.Id));
    }

    [Fact]
    public async Task The_counts_per_item_follow_the_join_order_and_leave_out_mentions_and_other_owners()
    {
        await StartAsync();
        var idea = await LearnAsync("older", "one idea");
        await ItemAsync("article");
        await ItemAsync("reel", "instagram");
        await MentionAsync("reel", "article");
        var own = Assert.Single(await ReplaceAsync("article", Entry("the article idea")));
        await ReplaceAsync("reel", Entry("the article idea", join: own));
        await ItemAsync("later");
        await ReplaceAsync("later", Entry("one idea", join: idea), Entry("fresh", 1));
        await ItemAsync("empty");

        var counts = await Store.CountForItemsAsync(Me, ["older", "article", "reel", "later", "empty", "unknown"], Ct);

        Assert.Equal(["article", "later", "older", "reel"], counts.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new ItemLearningCounts(1, 0, 1), counts["older"]);
        Assert.Equal(new ItemLearningCounts(1, 0, 1), counts["article"]);
        Assert.Equal(new ItemLearningCounts(1, 0, 1), counts["reel"]);
        Assert.Equal(new ItemLearningCounts(2, 1, 1), counts["later"]);
        Assert.NotNull(await Store.SetDoneAsync(Me, own, true, Ct));
        Assert.Equal(new ItemLearningCounts(1, 0, 0), (await Store.CountForItemsAsync(Me, ["reel"], Ct))["reel"]);
        Assert.Empty(await Store.CountForItemsAsync(Other, ["older", "later"], Ct));
        Assert.Empty(await Store.CountForItemsAsync(Me, [], Ct));
    }

    [Fact]
    public async Task The_list_is_sorted_filtered_and_counted()
    {
        await StartAsync();
        var oldest = await LearnAsync("a", "oldest");
        var reeled = await LearnAsync("b", "reeled");
        await ItemAsync("reel", "instagram");
        await MentionAsync("reel", "b");
        await ReplaceAsync("reel", Entry("reeled", join: reeled));
        var newest = await LearnAsync("c", "newest");
        var twice = await LearnAsync("d", "twice");
        await LearnAsync("e", "twice", join: twice);
        var topic = await TopicAsync("rust", "a", "e");
        Assert.NotNull(await Store.SetDoneAsync(Me, oldest, true, Ct));

        Assert.Equal([twice, reeled, newest, oldest], (await ListAsync()).Learnings.Select(l => l.Id));
        Assert.Equal([twice, newest, reeled, oldest], (await ListAsync(LearningSorts.Newest)).Learnings.Select(l => l.Id));
        var todo = await ListAsync(todo: true);
        Assert.Equal((3, 4, 1), (todo.Learnings.Count, todo.Total, todo.Done));
        var filtered = await ListAsync(topicId: topic);
        Assert.Equal([twice, oldest], filtered.Learnings.Select(l => l.Id));
        Assert.Equal((2, 1), (filtered.Total, filtered.Done));
        Assert.Equal((6, 6, 3), ((await ListAsync()).Links, todo.Links, filtered.Links));
        Assert.Empty((await ListAsync(topicId: "unknown")).Learnings);
        Assert.Equal(0, (await ListAsync(topicId: "unknown")).Links);
        Assert.False((await Store.SetDoneAsync(Me, oldest, false, Ct))!.Done);
        Assert.Equal(0, (await ListAsync()).Done);
    }

    [Fact]
    public async Task The_list_counts_each_item_with_a_learning_once()
    {
        await StartAsync();
        var shared = await LearnAsync("a", "shared");
        await ReplaceAsync("a", Entry("shared", join: shared), Entry("second", 1));
        await LearnAsync("b", "shared", join: shared);
        await ItemAsync("empty");

        Assert.Equal((2, 2), ((await ListAsync()).Total, (await ListAsync()).Links));
        await DeleteItemAsync("b");
        Assert.Equal((2, 1), ((await ListAsync()).Total, (await ListAsync()).Links));
    }

    [Theory]
    [InlineData(LearningSorts.Heard)]
    [InlineData(LearningSorts.Newest)]
    public async Task The_list_pages_by_fifty_and_refuses_a_token_of_other_parameters(string sort)
    {
        await StartAsync();
        await ItemAsync("a");
        await ReplaceAsync("a", [.. Enumerable.Range(0, 12).Select(i => Entry($"a{i}", i))]);
        for (var item = 0; item < 4; item++)
        {
            await ItemAsync($"b{item}");
            await ReplaceAsync($"b{item}", [.. Enumerable.Range(0, 12).Select(i => Entry($"b{item}-{i}", i))]);
        }

        var shared = (await Store.ListForItemAsync(Me, "a", Ct))[0].Id;
        await LearnAsync("c", "a0", join: shared);

        var first = await ListAsync(sort);
        var second = await ListAsync(sort, token: first.ContinuationToken);

        Assert.Equal((50, 10, 60, null), (first.Learnings.Count, second.Learnings.Count, second.Total, second.ContinuationToken));
        Assert.Equal(60, first.Learnings.Concat(second.Learnings).Select(l => l.Id).Distinct().Count());
        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => ListAsync(sort, todo: true, token: first.ContinuationToken));
        await Assert.ThrowsAsync<InvalidContinuationTokenException>(() => ListAsync(sort, token: "nonsense"));
    }

    [Fact]
    public async Task Another_owner_gets_nothing()
    {
        await StartAsync();
        var first = await LearnAsync("a", "one");
        await LearnAsync("b", "one too", join: first);
        await ItemAsync("theirs", owner: Other);
        var theirs = Assert.Single((await Store.ReplaceForItemAsync(Other, "theirs", [Entry("one", join: first, ask: first)], Ct)).Ids);

        Assert.NotEqual(first, theirs);
        Assert.Empty((await Store.ReplaceForItemAsync(Other, "a", [Entry("one")], Ct)).Ids);
        Assert.Empty((await Store.ReplaceForItemAsync(Me, "gone", [Entry("one")], Ct)).Ids);
        Assert.Equal([theirs], (await Store.CandidatesAsync(Other, "a", ["one"], 10, Ct)).Select(l => l.Id));
        Assert.Empty(await Store.ListForItemAsync(Other, "a", Ct));
        Assert.Equal(1, (await Store.ListAsync(Other, new LearningQuery(LearningSorts.Heard, false, null, null), Ct)).Total);
        Assert.Null(await Store.GetAsync(Other, first, Ct));
        Assert.Null(await Store.SetDoneAsync(Other, first, true, Ct));
        Assert.Equal(SplitStatus.NotFound, (await Store.SplitAsync(Other, first, "b", Ct)).Status);
        Assert.Null(await Store.AnswerAsync(Other, first, theirs, true, Ct));
        Assert.Null(await Store.AnswerAsync(Me, first, theirs, true, Ct));
        Assert.Null(await Store.AnswerAsync(Me, first, first, true, Ct));
        Assert.Empty(await AsksAsync(first));
        Assert.False((await DetailAsync(first)).Learning.Done);
        Assert.Equal(["a", "b"], await SourcesAsync(first));
    }

    [Fact]
    public async Task An_item_without_an_owner_takes_the_learnings_of_the_instance_owner()
    {
        await StartAsync();
        await ItemAsync("free", ownerless: true);

        Assert.Single(await ReplaceAsync("free", Entry("one")));
    }
}
