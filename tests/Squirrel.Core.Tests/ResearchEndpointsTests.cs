using System.Text.Json;
using Squirrel.Adapters;
using Squirrel.Core;
using Captures = Squirrel.Adapters.InMemoryCaptureStore;

namespace Squirrel.Tests;

/// <summary>The research routes (capture contract v18) on the in-memory stores.</summary>
public class ResearchEndpointsTests
{
    private static readonly CallerIdentity A = new("github", "11111111", "instance owner");
    private static readonly CallerIdentity B = new("github", "22222222", "second user");
    private static readonly KnowledgeOwner Mine = new("github", "11111111");
    private static readonly KnowledgeOwner Theirs = new("github", "22222222");

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Captures captures = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryResearchStore research = new(TimeProvider.System);
    private readonly FakeProcessingQueue queue = new();
    private readonly ResearchEndpoints endpoints;

    public ResearchEndpointsTests()
    {
        knowledge = new(captures);
        endpoints = new(research, knowledge, captures, queue, AllowList.Parse("github:11111111,github:22222222"),
            OwnerPolicy.FromConfiguration("github:11111111", null), TimeProvider.System, new ListLogger<ResearchEndpoints>());
    }

    private Task<EndpointResult> Create(string question, string? topicId = null, CallerIdentity? caller = null) =>
        endpoints.CreateAsync(caller ?? A, JsonSerializer.Serialize(new { question, topicId }), default);

    private Task<EndpointResult> Patch(string id, string body, CallerIdentity? caller = null) => endpoints.PatchAsync(caller ?? A, id, body, default);

    private Task<EndpointResult> AddQuestion(string id, string body) => endpoints.AddQuestionAsync(A, id, body, default);

    private static ResearchView View(EndpointResult result) => Assert.IsType<ResearchView>(result.Body);

    private static void Refused(EndpointResult result, int status, string code)
    {
        Assert.Equal(status, result.StatusCode);
        var error = Assert.IsType<ErrorResponse>(result.Body);
        Assert.Equal(code, error.Error);
        Assert.NotEqual("", error.Message);
    }

    private async Task<KnowledgeTopic> Topic(string name, string state = "proposed", KnowledgeOwner? owner = null) =>
        (await knowledge.CreateTopicAsync(owner ?? Mine, name, "topic", state, null, null, default))!;

    private async Task<IReadOnlyList<KnowledgeTopicSummary>> Topics() => await knowledge.ListTopicsAsync(Mine, null, default);

    private async Task Item(string id, string capturedAt, string? topicId = null, string? title = null, string? display = null, string? summary = null)
    {
        _ = await captures.CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, title, null, null, "web", "captured",
            capturedAt, "2026-11-01T00:00:00.000Z", "pwa/1", summary, [], [], null, "2026-11-01T00:00:00.000Z", DisplayTitle: display)
        {
            Owner = new ItemOwner("github", "11111111"),
        }, default);
        if (topicId is not null)
        {
            await knowledge.AddLinkAsync(Mine, new KnowledgeLink("item-topic", id, topicId, "owner"), default);
        }
    }

    private async Task<string> Finish(string id, string? answer, IReadOnlyList<string> citations, params ResearchResultFinding[] findings)
    {
        var run = (await research.BeginRunAsync(id, default))!.Value;
        await research.FinishRunAsync(id, run, new ResearchResult(answer, citations, findings, ["Cost?"], []), default);
        return id;
    }

    [Fact]
    public async Task A_start_from_nothing_makes_an_active_topic_and_queues_one_run()
    {
        var result = await Create("  Can I run\0 AI at home??  ");

        Assert.Equal(202, result.StatusCode);
        var view = View(result);
        Assert.Equal("Can I run AI at home??", view.Question);
        Assert.Equal("Can I run AI at home", view.Name);
        Assert.Equal(ResearchStatus.Pending, view.Status);
        Assert.False(view.Stopped);
        var topic = Assert.Single(await Topics()).Topic;
        Assert.Equal((view.TopicId, "active", "topic"), (topic.Id, topic.State, topic.Kind));
        var job = Assert.Single(queue.Messages);
        Assert.Equal((view.Id, "research-run", "research-run", "knowledge"), (job.ItemId, job.Reason, job.Kind, job.Lane));
    }

    public static TheoryData<string, string> Names => new()
    {
        { "Why ? ?", "Why" },
        { "???", "???" },
        { new string('a', 60), new string('a', 60) },
        { new string('a', 59) + " bb", new string('a', 59) },
        { new string('a', 60) + " bb", new string('a', 60) },
        { new string('a', 50) + " " + new string('b', 20) + "?", new string('a', 50) },
        { new string('a', 70), new string('a', 60) },
        { new string('a', 59) + "😀x", new string('a', 59) },
        { new string('a', 58) + "😀xx", new string('a', 58) + "😀" },
    };

    [Theory]
    [MemberData(nameof(Names))]
    public async Task The_topic_name_is_the_question_cut_at_a_word(string question, string name) =>
        Assert.Equal(name, View(await Create(question)).Name);

    [Fact]
    public async Task A_taken_topic_name_gets_the_first_free_number()
    {
        await Topic("ai at home");
        await Topic("AI at home 2");

        Assert.Equal("AI at home 3", View(await Create("AI at home?")).Name);
    }

    [Fact]
    public async Task A_proposed_topic_becomes_active()
    {
        var topic = await Topic("Proposed");

        var view = View(await Create("Why?", topic.Id));

        Assert.Equal((topic.Id, "Proposed"), (view.TopicId, view.Name));
        Assert.Equal("active", (await knowledge.GetTopicAsync(Mine, topic.Id, default))!.State);
        Assert.Single(queue.Messages);
    }

    [Theory]
    [InlineData("not json", "invalid-body")]
    [InlineData("[]", "invalid-body")]
    [InlineData("{}", "invalid-body")]
    [InlineData("""{"question":1}""", "invalid-body")]
    [InlineData("""{"question":"\ud800"}""", "invalid-body")]
    [InlineData("""{"question":"q","topicId":1}""", "invalid-body")]
    [InlineData("""{"question":"  "}""", "invalid-question")]
    public async Task A_bad_start_is_refused_and_creates_nothing(string body, string code)
    {
        Refused(await endpoints.CreateAsync(A, body, default), 400, code);

        Assert.Empty(await Topics());
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_question_holds_at_most_500_characters()
    {
        Refused(await Create(new string('q', 501)), 400, "invalid-question");
        Assert.Equal(202, (await Create(new string('q', 500))).StatusCode);
    }

    [Fact]
    public async Task An_unknown_topic_and_the_topic_of_another_user_give_404()
    {
        var theirs = await Topic("Theirs", owner: Theirs);

        Refused(await Create("q", "unknown"), 404, "not-found");
        Refused(await Create("q", theirs.Id), 404, "not-found");
        Assert.Equal("proposed", (await knowledge.GetTopicAsync(Theirs, theirs.Id, default))!.State);
    }

    [Fact]
    public async Task A_second_start_on_a_topic_gives_research_exists()
    {
        var topicId = View(await Create("first")).TopicId;

        Refused(await Create("second", topicId), 409, "research-exists");
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task The_eleventh_running_research_is_refused_and_changes_no_topic()
    {
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(202, (await Create($"question {i}")).StatusCode);
        }

        var proposed = await Topic("Proposed");

        Refused(await Create("eleven"), 409, "too-many-research");
        Refused(await Create("eleven", proposed.Id), 409, "too-many-research");
        Assert.Equal(11, (await Topics()).Count);
        Assert.Equal("proposed", (await knowledge.GetTopicAsync(Mine, proposed.Id, default))!.State);
        Assert.Equal(202, (await Create("their own", caller: B)).StatusCode);
    }

    [Fact]
    public async Task A_stopped_research_does_not_count_and_a_new_start_opens_it_again()
    {
        var first = View(await Create("question 0"));
        for (var i = 1; i < 10; i++)
        {
            await Create($"question {i}");
        }

        await Finish(first.Id, "Yes.", []);
        await Patch(first.Id, """{"stopped":true}""");
        Assert.Equal(202, (await Create("question 10")).StatusCode);

        Refused(await Create("again", first.TopicId), 409, "too-many-research");
        Refused(await Patch(first.Id, """{"stopped":false,"question":"changed"}"""), 409, "too-many-research");
        var unchanged = View(await endpoints.GetAsync(A, first.Id, default));
        Assert.Equal(("question 0", true), (unchanged.Question, unchanged.Stopped));
        Assert.Equal(200, (await Patch(first.Id, """{"stopped":true}""")).StatusCode);
    }

    [Fact]
    public async Task A_start_on_the_topic_of_a_stopped_research_brings_the_findings_back()
    {
        await Item("a", "2026-11-01T00:00:00.000Z");
        var first = View(await Create("old"));
        await Finish(first.Id, "Yes [1].", ["a"], new ResearchResultFinding("Fact [1]", ["a"], "one-source"));
        await Patch(first.Id, """{"stopped":true}""");

        var again = View(await Create("new", first.TopicId));

        Assert.Equal((first.Id, "new", "Yes [1].", false), (again.Id, again.Question, again.Answer, again.Stopped));
        Assert.Equal("Fact [1]", Assert.Single(again.Findings).Text);
        Assert.Equal(2, queue.Messages.Count);
    }

    [Fact]
    public async Task A_refused_queue_fails_the_research()
    {
        queue.FailWith = new InvalidOperationException("queue down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create("q"));

        var stored = Assert.Single(await research.ListAsync(Mine, default));
        Assert.Equal(ResearchStatus.Failed, stored.Status);
        Assert.NotNull(stored.Error);
        Assert.Empty(await research.ListQueuedRunsAsync(default));
    }

    [Fact]
    public async Task A_refused_queue_fails_a_changed_research()
    {
        var id = await Finish(View(await Create("q")).Id, "Yes.", []);
        queue.FailWith = new InvalidOperationException("queue down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Patch(id, """{"question":"other"}"""));

        Assert.Equal(ResearchStatus.Failed, (await research.GetAsync(Mine, id, default))!.Status);
    }

    [Fact]
    public async Task A_read_gives_the_research_shape_with_its_sources()
    {
        var topic = await Topic("Sources");
        for (var i = 1; i <= 31; i++)
        {
            await Item($"t{i:00}", $"2026-11-01T00:00:{i:00}.000Z", topic.Id);
        }

        await Item("out", "2026-10-01T00:00:00.000Z", title: "Title", display: "Display", summary: "Sum");
        await Item("titled", "2026-10-02T00:00:00.000Z", title: "Title");
        var id = View(await Create("q", topic.Id)).Id;
        await Finish(id, "Yes [1][2].", ["out", "t01"], new ResearchResultFinding("F [1][2][3]", ["titled", "t31", "deleted"], "agree"));

        var view = View(await endpoints.GetAsync(A, id, default));

        Assert.Equal(("Sources", ResearchStatus.Ready, "Yes [1][2]."), (view.Name, view.Status, view.Answer));
        Assert.Equal(["out", "t01"], view.Citations);
        Assert.Equal("F [1][2][3]", Assert.Single(view.Findings).Text);
        Assert.Equal("Cost?", Assert.Single(view.Questions).Text);
        Assert.NotNull(view.UpdatedAt);
        Assert.Null(view.Error);
        Assert.Equal([.. Enumerable.Range(2, 30).Reverse().Select(i => $"t{i:00}"), "out", "t01", "titled"], view.Sources.Select(s => s.Id));
        Assert.Equal(new ResearchSourceView("out", "Display", "https://example.com/out", "web", "2026-10-01T00:00:00.000Z", "Sum"), view.Sources[30]);
        Assert.Equal("https://example.com/t01", view.Sources[31].Title);
        Assert.Equal("Title", view.Sources[32].Title);
    }

    [Fact]
    public async Task Sources_of_one_instant_are_ordered_by_id()
    {
        var topic = await Topic("Tie");
        await Item("b", "2026-11-01T00:00:00.000Z", topic.Id);
        await Item("a", "2026-11-01T00:00:00.000Z", topic.Id);

        Assert.Equal(["a", "b"], View(await Create("q", topic.Id)).Sources.Select(s => s.Id));
    }

    [Fact]
    public async Task The_research_of_another_user_is_not_found()
    {
        var id = View(await Create("q")).Id;

        Refused(await endpoints.GetAsync(B, id, default), 404, "not-found");
        Refused(await endpoints.GetAsync(A, "unknown", default), 404, "not-found");
        Refused(await Patch(id, """{"stopped":true}""", B), 404, "not-found");
        Refused(await endpoints.AddQuestionAsync(B, id, """{"text":"x"}""", default), 404, "not-found");
        Assert.False((await research.GetAsync(Mine, id, default))!.Stopped);
    }

    private Task<EndpointResult> Ask(string id, string question, CallerIdentity? caller = null) =>
        endpoints.AddMessageAsync(caller ?? A, id, JsonSerializer.Serialize(new { question }), default);

    private Task<EndpointResult> Keep(string id, string messageId, CallerIdentity? caller = null) => endpoints.KeepAsync(caller ?? A, id, messageId, default);

    private async Task<IReadOnlyList<ResearchMessageView>> Messages(string id)
    {
        var result = await endpoints.ListMessagesAsync(A, id, default);
        Assert.Equal(200, result.StatusCode);
        return Assert.IsType<ResearchMessagesResponse>(result.Body).Messages;
    }

    private async Task<string> Asked(string id) => Assert.IsType<ResearchMessageView>((await Ask(id, "Cheaper?")).Body).Id;

    private async Task<string> Answered(string id, bool answered = true)
    {
        var messageId = await Asked(id);
        await research.CompleteMessageAsync(messageId, "Yes [1].", answered ? ["a"] : [], answered, FindingKind.OneSource, default);
        return messageId;
    }

    [Fact]
    public async Task A_question_is_stored_pending_and_queues_one_chat_job()
    {
        var id = View(await Create("q")).Id;

        var result = await Ask(id, " Is it\0 cheaper? ");

        Assert.Equal(202, result.StatusCode);
        var message = Assert.IsType<ResearchMessageView>(result.Body);
        Assert.Equal(("Is it cheaper?", AskStatus.Pending, (string?)null), (message.Question, message.Status, message.Answer));
        Assert.Equal(2, queue.Messages.Count);
        var job = queue.Messages[^1];
        Assert.Equal((message.Id, "research-chat", "research-chat", "ask"), (job.ItemId, job.Reason, job.Kind, job.Lane));
    }

    [Fact]
    public async Task A_second_question_is_accepted_and_the_list_is_oldest_first()
    {
        var clock = new Clock();
        var timed = new InMemoryResearchStore(clock);
        var routes = new ResearchEndpoints(timed, knowledge, captures, queue, AllowList.Parse("github:11111111"),
            OwnerPolicy.FromConfiguration("github:11111111", null), TimeProvider.System, new ListLogger<ResearchEndpoints>());
        var id = View(await routes.CreateAsync(A, """{"question":"q"}""", default)).Id;

        Assert.Equal(202, (await routes.AddMessageAsync(A, id, """{"question":"first"}""", default)).StatusCode);
        clock.Now = clock.Now.AddSeconds(1);
        Assert.Equal(202, (await routes.AddMessageAsync(A, id, """{"question":"second"}""", default)).StatusCode);

        var list = Assert.IsType<ResearchMessagesResponse>((await routes.ListMessagesAsync(A, id, default)).Body);
        Assert.Equal(["first", "second"], list.Messages.Select(m => m.Question));
    }

    [Theory]
    [InlineData("[]", "invalid-body")]
    [InlineData("{}", "invalid-body")]
    [InlineData("""{"question":1}""", "invalid-body")]
    [InlineData("""{"question":" "}""", "invalid-question")]
    public async Task A_bad_question_is_refused_and_stored_nowhere(string body, string code)
    {
        var id = View(await Create("q")).Id;

        Refused(await endpoints.AddMessageAsync(A, id, body, default), 400, code);

        Assert.Empty(await Messages(id));
        Assert.Single(queue.Messages);
    }

    [Fact]
    public async Task A_refused_queue_fails_the_message()
    {
        var id = View(await Create("q")).Id;
        queue.FailWith = new InvalidOperationException("queue down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Ask(id, "why?"));

        var message = Assert.Single(await Messages(id));
        Assert.Equal(AskStatus.Failed, message.Status);
        Assert.NotNull(message.Error);
    }

    [Fact]
    public async Task A_kept_answer_is_one_finding_that_survives_the_next_run()
    {
        await Item("a", "2026-11-01T00:00:00.000Z");
        var id = await Finish(View(await Create("q")).Id, "Yes.", []);
        var messageId = await Answered(id);

        var first = await Keep(id, messageId);
        var second = await Keep(id, messageId);

        Assert.Equal((200, 200), (first.StatusCode, second.StatusCode));
        var finding = Assert.IsType<ResearchFinding>(first.Body);
        Assert.Equal(("Yes [1].", "chat", "one-source"), (finding.Text, finding.Origin, finding.Kind));
        Assert.Equal(finding.Id, Assert.IsType<ResearchFinding>(second.Body).Id);
        Assert.Equal(finding.Id, Assert.Single(await Messages(id)).KeptFindingId);

        await Patch(id, """{"question":"other"}""");
        await Finish(id, "No.", [], new ResearchResultFinding("New [1]", ["a"], "one-source"));

        var view = View(await endpoints.GetAsync(A, id, default));
        Assert.Equal(["New [1]", "Yes [1]."], view.Findings.Select(f => f.Text));
        Assert.Equal(finding.Id, view.Findings[1].Id);
        Assert.Equal("a", Assert.Single(view.Sources).Id);
    }

    [Fact]
    public async Task A_message_without_an_answer_from_a_source_has_nothing_to_keep()
    {
        var id = View(await Create("q")).Id;
        var open = await Asked(id);
        var unanswered = await Answered(id, answered: false);

        Refused(await Keep(id, open), 409, "nothing-to-keep");
        Refused(await Keep(id, unanswered), 409, "nothing-to-keep");
        Assert.Empty(View(await endpoints.GetAsync(A, id, default)).Findings);
    }

    [Fact]
    public async Task A_stopped_research_keeps_its_messages_and_takes_no_new_one()
    {
        var id = View(await Create("q")).Id;
        var messageId = await Answered(id);
        await Patch(id, """{"stopped":true}""");

        Refused(await Ask(id, "more?"), 409, "research-stopped");
        Assert.Equal(messageId, Assert.Single(await Messages(id)).Id);
        Assert.Equal(200, (await Keep(id, messageId)).StatusCode);
    }

    [Fact]
    public async Task The_chat_of_another_user_is_not_found()
    {
        var id = View(await Create("q")).Id;
        var messageId = await Answered(id);
        var theirs = View(await Create("theirs", caller: B)).Id;

        Refused(await endpoints.ListMessagesAsync(B, id, default), 404, "not-found");
        Refused(await Ask(id, "x", B), 404, "not-found");
        Refused(await Keep(id, messageId, B), 404, "not-found");
        Refused(await Keep(theirs, messageId, B), 404, "not-found");
        Refused(await Keep(id, "unknown"), 404, "not-found");
        Assert.Null(Assert.Single(await Messages(id)).KeptFindingId);
    }

    [Fact]
    public async Task Without_a_login_or_a_listing_every_route_refuses()
    {
        foreach (var (caller, status) in new (CallerIdentity?, int)[] { (null, 401), (new("github", "33", "stranger"), 403) })
        {
            Assert.Equal(status, (await endpoints.CreateAsync(caller, """{"question":"q"}""", default)).StatusCode);
            Assert.Equal(status, (await endpoints.GetAsync(caller, "x", default)).StatusCode);
            Assert.Equal(status, (await endpoints.PatchAsync(caller, "x", "{}", default)).StatusCode);
            Assert.Equal(status, (await endpoints.AddQuestionAsync(caller, "x", """{"text":"q"}""", default)).StatusCode);
            Assert.Equal(status, (await endpoints.ListMessagesAsync(caller, "x", default)).StatusCode);
            Assert.Equal(status, (await endpoints.AddMessageAsync(caller, "x", """{"question":"q"}""", default)).StatusCode);
            Assert.Equal(status, (await endpoints.KeepAsync(caller, "x", "y", default)).StatusCode);
        }

        Assert.Empty(await Topics());
    }

    [Theory]
    [InlineData("not json", "invalid-body")]
    [InlineData("[]", "invalid-body")]
    [InlineData("""{"question":null}""", "invalid-body")]
    [InlineData("""{"stopped":"true"}""", "invalid-body")]
    [InlineData("""{"stopped":null}""", "invalid-body")]
    [InlineData("""{"question":" ","stopped":true}""", "invalid-question")]
    public async Task A_bad_patch_is_refused_and_changes_nothing(string body, string code)
    {
        var id = View(await Create("q")).Id;

        Refused(await Patch(id, body), 400, code);
        var stored = (await research.GetAsync(Mine, id, default))!;
        Assert.Equal(("q", false), (stored.Question, stored.Stopped));
    }

    [Fact]
    public async Task A_new_question_queues_a_run_and_the_same_question_does_not()
    {
        var id = await Finish(View(await Create("q")).Id, "Yes.", []);

        var same = View(await Patch(id, """{"question":" q "}"""));
        var empty = View(await Patch(id, "{}"));
        var notStopped = View(await Patch(id, """{"stopped":false}"""));
        Assert.Single(queue.Messages);
        Assert.All(new[] { same, empty, notStopped }, v => Assert.Equal(ResearchStatus.Ready, v.Status));

        var changed = View(await Patch(id, """{"question":"other"}"""));

        Assert.Equal(("other", ResearchStatus.Pending, "Yes."), (changed.Question, changed.Status, changed.Answer));
        Assert.Equal(2, queue.Messages.Count);
    }

    [Fact]
    public async Task A_stop_ends_the_run_and_a_start_again_queues_one()
    {
        var id = View(await Create("q")).Id;

        var stopped = View(await Patch(id, """{"stopped":true}"""));
        Assert.Equal((true, ResearchStatus.Ready), (stopped.Stopped, stopped.Status));
        Assert.Equal("new", View(await Patch(id, """{"question":"new"}""")).Question);
        Assert.Single(queue.Messages);

        var started = View(await Patch(id, """{"stopped":false}"""));

        Assert.Equal((false, ResearchStatus.Pending), (started.Stopped, started.Status));
        Assert.Equal(2, queue.Messages.Count);
    }

    [Fact]
    public async Task An_open_question_of_the_user_is_stored_and_queues_no_run()
    {
        var id = View(await Create("q")).Id;

        var result = await AddQuestion(id, """{"text":" What\u0000 does it cost? "}""");

        Assert.Equal(201, result.StatusCode);
        var added = Assert.IsType<ResearchQuestion>(result.Body);
        Assert.Equal(("What does it cost?", "user"), (added.Text, added.Origin));
        Assert.Equal([added], View(await endpoints.GetAsync(A, id, default)).Questions);
        Assert.Single(queue.Messages);
    }

    [Theory]
    [InlineData("[]", "invalid-body")]
    [InlineData("{}", "invalid-body")]
    [InlineData("""{"text":1}""", "invalid-body")]
    [InlineData("""{"text":""}""", "invalid-question")]
    public async Task A_bad_open_question_is_refused(string body, string code) =>
        Refused(await AddQuestion(View(await Create("q")).Id, body), 400, code);

    [Fact]
    public async Task The_21st_open_question_of_the_user_is_refused()
    {
        var id = View(await Create("q")).Id;
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(201, (await AddQuestion(id, """{"text":"x"}""")).StatusCode);
        }

        Refused(await AddQuestion(id, """{"text":"x"}"""), 409, "too-many-questions");
    }
}
