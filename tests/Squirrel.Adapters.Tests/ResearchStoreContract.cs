using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared ResearchStore suite (D809, docs/pipeline-contract.md "Research store"). Every adapter passes it.</summary>
public abstract class ResearchStoreContract
{
    private static readonly KnowledgeOwner Owner = new("github", "42");
    private static readonly KnowledgeOwner OtherUser = new("github", "43");
    private static readonly KnowledgeOwner OtherProvider = new("aad", "42");
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ResearchResult Empty = new(null, [], [], [], []);

    private readonly FakeClock clock = new();
    private IKnowledgeStore knowledge = null!;
    private int topics;

    /// <summary>The stores of one empty deployment. The research store reads the time from <paramref name="time"/>.</summary>
    protected abstract Task<(IKnowledgeStore Knowledge, IResearchStore Research)> EmptyStoresAsync(TimeProvider time);

    private async Task<IResearchStore> StoreAsync()
    {
        var stores = await EmptyStoresAsync(clock);
        knowledge = stores.Knowledge;
        return stores.Research;
    }

    private async Task<string> TopicAsync(KnowledgeOwner owner) =>
        (await knowledge.CreateTopicAsync(owner, $"topic {++topics}", "topic", "active", null, null, Ct))!.Id;

    private async Task<Research> StartAsync(IResearchStore store, KnowledgeOwner? owner = null) =>
        (await store.StartAsync(owner ?? Owner, await TopicAsync(owner ?? Owner), "Why?", Ct))!;

    private static async Task<int> BeginAsync(IResearchStore store, string id)
    {
        Assert.True(await store.RequestRunAsync(id, Ct));
        return (await store.BeginRunAsync(id, Ct))!.Value;
    }

    private static async Task<Research> ReadAsync(IResearchStore store, string id) => (await store.GetForWorkerAsync(id, Ct))!;

    private static async Task<ResearchMessage> AnsweredAsync(IResearchStore store, string id, bool answered = true)
    {
        var message = (await store.AddMessageAsync(Owner, id, "And?", Ct))!;
        Assert.True(await store.CompleteMessageAsync(message.Id, "Yes [1].", ["item-a"], answered, FindingKind.OneSource, Ct));
        return message;
    }

    private static ResearchResult Result(string finding, params string[] questions) =>
        new("It is [1].", ["item-a"], [new(finding, ["item-a", "item-b"], FindingKind.Agree)], questions, []);

    [Fact]
    public async Task A_started_research_is_pending_and_reads_back()
    {
        var store = await StoreAsync();
        var topic = await TopicAsync(Owner);

        var research = (await store.StartAsync(Owner, topic, "Why?", Ct))!;

        Assert.True(Guid.TryParseExact(research.Id, "D", out _));
        foreach (var read in new[] { research, await store.GetAsync(Owner, research.Id, Ct), await store.GetForWorkerAsync(research.Id, Ct) })
        {
            Assert.NotNull(read);
            Assert.Equal(
                (research.Id, Owner, topic, "Why?", "pending", false, (string?)null, "2026-12-02T12:00:00.000Z", (string?)null, (string?)null),
                (read.Id, read.Owner, read.TopicId, read.Question, read.Status, read.Stopped, read.Answer, read.CreatedAt, read.UpdatedAt, read.Error));
            Assert.Empty(read.Citations);
        }

        Assert.Empty((await store.ListFindingsAsync(Owner, research.Id, Ct))!);
        Assert.Empty((await store.ListQuestionsAsync(Owner, research.Id, Ct))!);
        Assert.Empty((await store.ListMessagesAsync(Owner, research.Id, Ct))!);
    }

    [Fact]
    public async Task A_second_start_on_a_topic_gives_null_until_the_first_is_stopped()
    {
        var store = await StoreAsync();
        var first = await StartAsync(store);
        var run = await BeginAsync(store, first.Id);
        await store.FinishRunAsync(first.Id, run, Result("kept", "open?"), Ct);

        Assert.Null(await store.StartAsync(Owner, first.TopicId, "Again?", Ct));
        await store.ChangeAsync(Owner, first.Id, null, true, Ct);
        var again = (await store.StartAsync(Owner, first.TopicId, "Again?", Ct))!;

        Assert.Equal((first.Id, "Again?", "pending", false, "It is [1].", first.CreatedAt),
            (again.Id, again.Question, again.Status, again.Stopped, again.Answer, again.CreatedAt));
        Assert.Equal("kept", Assert.Single((await store.ListFindingsAsync(Owner, again.Id, Ct))!).Text);
        Assert.Single((await store.ListQuestionsAsync(Owner, again.Id, Ct))!);
        Assert.True(await store.RequestRunAsync(again.Id, Ct));
    }

    [Fact]
    public async Task List_gives_the_owners_research_newest_first_with_ties_by_id()
    {
        var store = await StoreAsync();
        var oldest = await StartAsync(store);
        await store.ChangeAsync(Owner, oldest.Id, null, true, Ct);
        clock.Now += TimeSpan.FromMinutes(1);
        var tied = new[] { (await StartAsync(store)).Id, (await StartAsync(store)).Id, (await StartAsync(store)).Id };
        await StartAsync(store, OtherUser);
        await StartAsync(store, OtherProvider);

        var listed = await store.ListAsync(Owner, Ct);

        Assert.Equal([.. tied.Order(StringComparer.Ordinal), oldest.Id], listed.Select(r => r.Id));
    }

    [Fact]
    public async Task Another_owners_id_gives_null_or_false()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var message = await AnsweredAsync(store, research.Id);
        await store.ChangeAsync(Owner, research.Id, null, true, Ct);

        foreach (var other in new[] { OtherUser, OtherProvider })
        {
            Assert.Null(await store.StartAsync(other, research.TopicId, "mine?", Ct));
            Assert.Null(await store.GetAsync(other, research.Id, Ct));
            Assert.Null(await store.ChangeAsync(other, research.Id, "mine?", false, Ct));
            Assert.Null(await store.ListFindingsAsync(other, research.Id, Ct));
            Assert.Null(await store.ListQuestionsAsync(other, research.Id, Ct));
            Assert.Null(await store.AddQuestionAsync(other, research.Id, "mine?", Ct));
            Assert.Null(await store.AddMessageAsync(other, research.Id, "mine?", Ct));
            Assert.Null(await store.ListMessagesAsync(other, research.Id, Ct));
            Assert.Null(await store.KeepAsync(other, research.Id, message.Id, Ct));
            Assert.Empty(await store.ListAsync(other, Ct));
            Assert.Empty(await store.ListRecentMessagesAsync(other, 10, Ct));
        }

        var unchanged = await ReadAsync(store, research.Id);
        Assert.Equal(("Why?", true), (unchanged.Question, unchanged.Stopped));
        Assert.Single((await store.ListMessagesAsync(Owner, research.Id, Ct))!);
        Assert.Empty((await store.ListQuestionsAsync(Owner, research.Id, Ct))!);
    }

    [Fact]
    public async Task An_unknown_id_gives_null_or_false()
    {
        var store = await StoreAsync();

        Assert.Null(await store.GetAsync(Owner, "missing", Ct));
        Assert.Null(await store.GetForWorkerAsync("missing", Ct));
        Assert.Null(await store.ChangeAsync(Owner, "missing", "q", null, Ct));
        Assert.False(await store.RequestRunAsync("missing", Ct));
        Assert.Null(await store.BeginRunAsync("missing", Ct));
        Assert.False(await store.WaitRunAsync("missing", 1, Ct));
        Assert.False(await store.FailRunAsync("missing", "boom", null, Ct));
        Assert.False(await store.FinishRunAsync("missing", 1, Empty, Ct));
        Assert.Null(await store.GetMessageForWorkerAsync("missing", Ct));
        Assert.False(await store.SetMessageStatusAsync("missing", AskStatus.Failed, "boom", Ct));
        Assert.False(await store.CompleteMessageAsync("missing", "a", [], true, FindingKind.OneSource, Ct));
        var research = await StartAsync(store);
        Assert.Null(await store.KeepAsync(Owner, research.Id, "missing", Ct));
    }

    [Fact]
    public async Task Change_writes_only_the_given_values()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);

        var asked = (await store.ChangeAsync(Owner, research.Id, "How?", null, Ct))!;
        Assert.Equal(("How?", false, "pending"), (asked.Question, asked.Stopped, asked.Status));

        var stopped = (await store.ChangeAsync(Owner, research.Id, null, true, Ct))!;
        Assert.Equal(("How?", true, "ready"), (stopped.Question, stopped.Stopped, stopped.Status));

        var resumed = (await store.ChangeAsync(Owner, research.Id, null, false, Ct))!;
        Assert.Equal(("How?", false, "ready"), (resumed.Question, resumed.Stopped, resumed.Status));
        Assert.Equal(resumed with { Citations = [] }, (await ReadAsync(store, research.Id)) with { Citations = [] });
    }

    [Theory]
    [InlineData(ResearchStatus.Pending, ResearchStatus.Ready)]
    [InlineData(ResearchStatus.Running, ResearchStatus.Ready)]
    [InlineData(ResearchStatus.WaitingQuota, ResearchStatus.Ready)]
    [InlineData(ResearchStatus.Failed, ResearchStatus.Failed)]
    public async Task A_stop_ends_the_run_and_clears_the_error(string before, string after)
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        Assert.True(await store.RequestRunAsync(research.Id, Ct));
        if (before != ResearchStatus.Pending)
        {
            var run = (await store.BeginRunAsync(research.Id, Ct))!.Value;
            await store.RequestRunAsync(research.Id, Ct);
            if (before == ResearchStatus.WaitingQuota)
            {
                await store.WaitRunAsync(research.Id, run, Ct);
            }
            else if (before == ResearchStatus.Failed)
            {
                Assert.True(await store.FailRunAsync(research.Id, "boom", run, Ct));
                await store.FailRunAsync(research.Id, "boom", null, Ct);
            }
        }

        Assert.Equal(before, (await ReadAsync(store, research.Id)).Status);
        var stopped = (await store.ChangeAsync(Owner, research.Id, null, true, Ct))!;

        Assert.Equal((after, (string?)null), (stopped.Status, stopped.Error));
        Assert.Empty(await store.ListQueuedRunsAsync(Ct));
        Assert.False(await store.RequestRunAsync(research.Id, Ct));
        Assert.Null(await store.BeginRunAsync(research.Id, Ct));
    }

    [Fact]
    public async Task A_run_from_before_a_stop_writes_nothing_and_keeps_the_new_request()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var old = await BeginAsync(store, research.Id);
        await store.ChangeAsync(Owner, research.Id, null, true, Ct);

        Assert.False(await store.FinishRunAsync(research.Id, old, Result("late"), Ct));
        await store.StartAsync(Owner, research.TopicId, "Again?", Ct);
        Assert.True(await store.RequestRunAsync(research.Id, Ct));
        Assert.False(await store.WaitRunAsync(research.Id, old, Ct));
        Assert.False(await store.FailRunAsync(research.Id, "late", old, Ct));
        Assert.False(await store.FinishRunAsync(research.Id, old, Result("late"), Ct));

        var read = await ReadAsync(store, research.Id);
        Assert.Equal(("pending", (string?)null, (string?)null), (read.Status, read.Answer, read.Error));
        Assert.Empty((await store.ListFindingsAsync(Owner, research.Id, Ct))!);
        Assert.Equal([research.Id], await store.ListQueuedRunsAsync(Ct));
    }

    [Fact]
    public async Task Only_the_first_request_before_a_run_asks_for_a_job()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        Assert.Empty(await store.ListQueuedRunsAsync(Ct));
        Assert.Null(await store.BeginRunAsync(research.Id, Ct));

        Assert.True(await store.RequestRunAsync(research.Id, Ct));
        Assert.False(await store.RequestRunAsync(research.Id, Ct));

        Assert.Equal([research.Id], await store.ListQueuedRunsAsync(Ct));
    }

    [Fact]
    public async Task A_request_during_a_run_makes_finish_ask_for_one_more_job()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var run = await BeginAsync(store, research.Id);
        Assert.Equal("running", (await ReadAsync(store, research.Id)).Status);
        Assert.Empty(await store.ListQueuedRunsAsync(Ct));

        Assert.False(await store.RequestRunAsync(research.Id, Ct));
        Assert.True(await store.FinishRunAsync(research.Id, run, Empty, Ct));

        Assert.Equal("pending", (await ReadAsync(store, research.Id)).Status);
        Assert.Equal([research.Id], await store.ListQueuedRunsAsync(Ct));
        var next = (await store.BeginRunAsync(research.Id, Ct))!.Value;
        Assert.True(next > run);
        Assert.False(await store.FinishRunAsync(research.Id, next, Empty, Ct));
        Assert.Equal("ready", (await ReadAsync(store, research.Id)).Status);
    }

    [Fact]
    public async Task A_retry_gets_a_new_run_number_and_keeps_the_request()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var first = await BeginAsync(store, research.Id);
        await store.RequestRunAsync(research.Id, Ct);

        var retry = (await store.BeginRunAsync(research.Id, Ct))!.Value;

        Assert.True(retry > first);
        Assert.False(await store.FinishRunAsync(research.Id, first, Result("old"), Ct));
        Assert.True(await store.FinishRunAsync(research.Id, retry, Empty, Ct));
    }

    [Fact]
    public async Task A_waiting_run_takes_no_new_job_and_can_begin_again()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var run = await BeginAsync(store, research.Id);

        Assert.True(await store.WaitRunAsync(research.Id, run, Ct));

        Assert.Equal("waiting-quota", (await ReadAsync(store, research.Id)).Status);
        Assert.False(await store.RequestRunAsync(research.Id, Ct));
        Assert.NotNull(await store.BeginRunAsync(research.Id, Ct));
        Assert.Equal("running", (await ReadAsync(store, research.Id)).Status);
    }

    [Fact]
    public async Task A_failed_run_keeps_the_last_answer_and_a_new_request_clears_the_error()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        await store.FinishRunAsync(research.Id, await BeginAsync(store, research.Id), Result("first", "open?"), Ct);
        var run = await BeginAsync(store, research.Id);

        Assert.False(await store.FailRunAsync(research.Id, "boom", run, Ct));

        var failed = await ReadAsync(store, research.Id);
        Assert.Equal(("failed", "boom", "It is [1]."), (failed.Status, failed.Error, failed.Answer));
        Assert.Single((await store.ListFindingsAsync(Owner, research.Id, Ct))!);
        Assert.Single((await store.ListQuestionsAsync(Owner, research.Id, Ct))!);
        Assert.Null(await store.BeginRunAsync(research.Id, Ct));
        Assert.True(await store.RequestRunAsync(research.Id, Ct));
        var pending = await ReadAsync(store, research.Id);
        Assert.Equal(("pending", (string?)null), (pending.Status, pending.Error));
    }

    [Fact]
    public async Task A_failed_run_with_a_request_asks_for_one_more_job()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var run = await BeginAsync(store, research.Id);
        await store.RequestRunAsync(research.Id, Ct);

        Assert.True(await store.FailRunAsync(research.Id, "boom", run, Ct));

        var read = await ReadAsync(store, research.Id);
        Assert.Equal(("pending", (string?)null), (read.Status, read.Error));
        Assert.Equal([research.Id], await store.ListQueuedRunsAsync(Ct));
    }

    [Fact]
    public async Task A_request_without_a_job_can_fail()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        Assert.True(await store.RequestRunAsync(research.Id, Ct));

        Assert.False(await store.FailRunAsync(research.Id, "no queue", null, Ct));

        var read = await ReadAsync(store, research.Id);
        Assert.Equal(("failed", "no queue"), (read.Status, read.Error));
        Assert.Empty(await store.ListQueuedRunsAsync(Ct));
        await store.ChangeAsync(Owner, research.Id, null, true, Ct);
        Assert.False(await store.FailRunAsync(research.Id, "later", null, Ct));
        Assert.Null((await ReadAsync(store, research.Id)).Error);
    }

    [Fact]
    public async Task Finish_replaces_what_the_model_made_and_keeps_what_the_user_and_the_chat_made()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        await store.FinishRunAsync(research.Id, await BeginAsync(store, research.Id), Result("old", "old open?"), Ct);
        var message = await AnsweredAsync(store, research.Id);
        var chat = (await store.KeepAsync(Owner, research.Id, message.Id, Ct))!;
        await store.AddQuestionAsync(Owner, research.Id, "still open?", Ct);
        await store.AddQuestionAsync(Owner, research.Id, "answered now?", Ct);
        clock.Now += TimeSpan.FromMinutes(1);

        await store.FinishRunAsync(research.Id, await BeginAsync(store, research.Id), new ResearchResult("New [1].", ["item-b"],
            [new("new one", ["item-b"], FindingKind.OneSource), new("new two", ["item-a", "item-b"], FindingKind.Disagree)],
            ["new open?"], ["answered now?"]), Ct);

        var read = await ReadAsync(store, research.Id);
        Assert.Equal(("ready", "New [1].", "2026-12-02T12:01:00.000Z"), (read.Status, read.Answer, read.UpdatedAt));
        Assert.Equal(["item-b"], read.Citations);
        var findings = (await store.ListFindingsAsync(Owner, research.Id, Ct))!;
        Assert.Equal([("new one", "one-source", "model"), ("new two", "disagree", "model"), ("Yes [1].", "one-source", "chat")],
            findings.Select(f => (f.Text, f.Kind, f.Origin)));
        Assert.Equal(["item-a", "item-b"], findings[1].Citations);
        Assert.Equal(chat.Id, findings[2].Id);
        Assert.Equal([("still open?", "user"), ("new open?", "model")],
            (await store.ListQuestionsAsync(Owner, research.Id, Ct))!.Select(q => (q.Text, q.Origin)));
    }

    [Fact]
    public async Task A_research_takes_at_most_20_user_questions()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        await store.FinishRunAsync(research.Id, await BeginAsync(store, research.Id), Result("f", "model?"), Ct);
        for (var i = 0; i < 20; i++)
        {
            clock.Now += TimeSpan.FromSeconds(1);
            var added = await store.AddQuestionAsync(Owner, research.Id, $"q{i}", Ct);
            Assert.Equal(($"q{i}", "user"), (added!.Text, added.Origin));
        }

        Assert.Null(await store.AddQuestionAsync(Owner, research.Id, "one too many", Ct));

        Assert.Equal(["model?", .. Enumerable.Range(0, 20).Select(i => $"q{i}")],
            (await store.ListQuestionsAsync(Owner, research.Id, Ct))!.Select(q => q.Text));
    }

    [Fact]
    public async Task A_message_is_pending_until_it_is_answered()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);

        var message = (await store.AddMessageAsync(Owner, research.Id, "And?", Ct))!;

        Assert.Equal((research.Id, "And?", "pending", (string?)null, (bool?)null, (string?)null, "2026-12-02T12:00:00.000Z"),
            (message.ResearchId, message.Question, message.Status, message.Answer, message.Answered, message.KeptFindingId, message.CreatedAt));
        Assert.True(await store.SetMessageStatusAsync(message.Id, AskStatus.WaitingQuota, "old", Ct));
        var waiting = (await store.GetMessageForWorkerAsync(message.Id, Ct))!;
        Assert.Equal(("waiting-quota", "old"), (waiting.Status, waiting.Error));
        Assert.True(await store.CompleteMessageAsync(message.Id, "Yes [1][2].", ["item-b", "item-a"], true, FindingKind.Agree, Ct));
        var answered = (await store.GetMessageForWorkerAsync(message.Id, Ct))!;
        Assert.Equal(("answered", "Yes [1][2].", true, (string?)null), (answered.Status, answered.Answer, answered.Answered, answered.Error));
        Assert.Equal(["item-b", "item-a"], answered.Citations);
    }

    [Theory]
    [InlineData(AskStatus.Answered)]
    [InlineData(AskStatus.Failed)]
    public async Task A_final_message_does_not_change(string final)
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var message = (await store.AddMessageAsync(Owner, research.Id, "And?", Ct))!;
        Assert.True(final == AskStatus.Answered
            ? await store.CompleteMessageAsync(message.Id, "first", ["item-a"], true, FindingKind.OneSource, Ct)
            : await store.SetMessageStatusAsync(message.Id, AskStatus.Failed, "boom", Ct));
        var before = (await store.GetMessageForWorkerAsync(message.Id, Ct))!;

        Assert.False(await store.SetMessageStatusAsync(message.Id, AskStatus.Answering, null, Ct));
        Assert.False(await store.CompleteMessageAsync(message.Id, "second", ["item-b"], false, FindingKind.Agree, Ct));

        var after = (await store.GetMessageForWorkerAsync(message.Id, Ct))!;
        Assert.Equal((final, before.Answer, before.Answered, before.Error), (after.Status, after.Answer, after.Answered, after.Error));
        Assert.Equal(before.Citations, after.Citations);
    }

    [Fact]
    public async Task Messages_list_the_newest_200_oldest_first_and_recent_ones_newest_first()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var second = await StartAsync(store);
        var added = new List<string>();
        for (var i = 0; i < 201; i++)
        {
            clock.Now += TimeSpan.FromSeconds(1);
            added.Add((await store.AddMessageAsync(Owner, research.Id, $"m{i}", Ct))!.Id);
        }

        clock.Now += TimeSpan.FromSeconds(1);
        var tied = new[]
        {
            (await store.AddMessageAsync(Owner, second.Id, "a", Ct))!.Id,
            (await store.AddMessageAsync(Owner, second.Id, "b", Ct))!.Id,
        }.Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(added.Skip(1), (await store.ListMessagesAsync(Owner, research.Id, Ct))!.Select(m => m.Id));
        Assert.Equal(tied, (await store.ListMessagesAsync(Owner, second.Id, Ct))!.Select(m => m.Id));
        Assert.Equal([.. tied, added[200]], (await store.ListRecentMessagesAsync(Owner, 3, Ct)).Select(m => m.Id));
    }

    [Fact]
    public async Task Keep_twice_gives_one_finding_also_on_a_stopped_research()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var message = await AnsweredAsync(store, research.Id);
        await store.ChangeAsync(Owner, research.Id, null, true, Ct);

        var first = (await store.KeepAsync(Owner, research.Id, message.Id, Ct))!;
        var second = (await store.KeepAsync(Owner, research.Id, message.Id, Ct))!;

        Assert.Equal(("Yes [1].", "one-source", "chat"), (first.Text, first.Kind, first.Origin));
        Assert.Equal(["item-a"], first.Citations);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Id, Assert.Single((await store.ListFindingsAsync(Owner, research.Id, Ct))!).Id);
        Assert.Equal(first.Id, (await store.GetMessageForWorkerAsync(message.Id, Ct))!.KeptFindingId);
    }

    [Fact]
    public async Task Keep_gives_null_without_an_answer_from_the_sources()
    {
        var store = await StoreAsync();
        var research = await StartAsync(store);
        var pending = (await store.AddMessageAsync(Owner, research.Id, "And?", Ct))!;
        var unanswered = await AnsweredAsync(store, research.Id, answered: false);
        var elsewhere = await AnsweredAsync(store, (await StartAsync(store)).Id);

        Assert.Null(await store.KeepAsync(Owner, research.Id, pending.Id, Ct));
        Assert.Null(await store.KeepAsync(Owner, research.Id, unanswered.Id, Ct));
        Assert.Null(await store.KeepAsync(Owner, research.Id, elsewhere.Id, Ct));
        Assert.Empty((await store.ListFindingsAsync(Owner, research.Id, Ct))!);
    }
}
