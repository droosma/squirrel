using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The research run (D809; docs/pipeline-contract.md "Research"): evidence, links, result, statuses and the next job.</summary>
public class ResearchRunJobTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ItemOwner Me = new("github", "1");
    private static readonly KnowledgeOwner Owner = new("github", "1");

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryProcessingQueue queue;
    private readonly InMemoryResearchStore research;
    private readonly FakeClaudeCli cli;
    private readonly WorkerOptions options = new();
    private readonly JobProcessor processor;
    private Func<ClaudeCliResult> response = () => Answer("Answer [1].", "a");
    private string topicId = "";

    public ResearchRunJobTests()
    {
        knowledge = new InMemoryKnowledgeStore(store);
        queue = new InMemoryProcessingQueue(time);
        research = new InMemoryResearchStore(time);
        cli = new FakeClaudeCli(() => response());
        var runner = new PipelineRunner(new HandlerRegistry([]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        processor = new JobProcessor(queue, store, store, runner, options, time, NullLogger<JobProcessor>.Instance, [Job(queue)]);
    }

    private ResearchEvidence Evidence(IRecallStore? recall = null) =>
        new(knowledge, recall ?? new InMemoryRecallStore(store, knowledge), store, store, new OwnerPolicy(null));

    private ResearchRunJob Job(IProcessingQueue jobs, IRecallStore? recall = null) =>
        new(research, knowledge, Evidence(recall), cli, new ClaudeOptions(), jobs, NullLogger<ResearchRunJob>.Instance);

    private static ClaudeCliResult Output(object structured) =>
        new(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = structured }), "");

    private static ClaudeCliResult Answer(string answer, params string[] citations) =>
        Output(new { answer, citations, findings = Array.Empty<object>(), openQuestions = Array.Empty<string>(), answeredQuestions = Array.Empty<string>() });

    private static ClaudeCliResult Failure(string result, int status) =>
        new(1, JsonSerializer.Serialize(new { type = "result", is_error = true, result, api_error_status = status }), "");

    private async Task AddAsync(string id, bool inTopic = true, ItemOwner? owner = null, string? summary = null, string? text = null,
        string capturedAt = "2026-11-29T10:00:00.000Z", string? title = null)
    {
        var by = owner ?? Me;
        await store.CreateIfAbsentAsync(Items.New(id) with { Owner = by, Summary = summary, CapturedAt = capturedAt, Title = title ?? "Title " + id }, Ct);
        if (text is not null)
        {
            await store.SaveAsync(id, Artifacts.Text, text, Ct);
        }

        if (inTopic)
        {
            Assert.True(await knowledge.AddLinkAsync(new KnowledgeOwner(by.Provider, by.UserId), new KnowledgeLink("item-topic", id, await TopicAsync(by), "model", id), Ct));
        }
    }

    private async Task<string> TopicAsync(ItemOwner? owner = null)
    {
        var by = owner ?? Me;
        var who = new KnowledgeOwner(by.Provider, by.UserId);
        var existing = (await knowledge.ListTopicsAsync(who, null, Ct)).Select(t => t.Topic.Id).FirstOrDefault();
        var id = existing ?? (await knowledge.CreateTopicAsync(who, "Laptops", "topic", "active", null, null, Ct))!.Id;
        return who == Owner ? topicId = id : id;
    }

    private async Task<Research> StartAsync(string question = "Which laptop has the best keyboard?")
    {
        var started = (await research.StartAsync(Owner, await TopicAsync(), question, false, Ct))!;
        await RequestAsync(started.Id);
        return started;
    }

    private async Task RequestAsync(string id)
    {
        Assert.True(await research.RequestRunAsync(id, Ct));
        await queue.EnqueueAsync(Message(id), Ct);
    }

    private static ProcessingMessage Message(string id) => new(id, ProcessingReason.ResearchRun, Kind: JobKinds.ResearchRun, Lane: QueueLanes.Knowledge);

    private async Task<Research> RunAsync(string id)
    {
        Assert.True(await processor.ProcessNextAsync(Ct));
        return (await research.GetForWorkerAsync(id, Ct))!;
    }

    private async Task<string[]> TopicItemsAsync() =>
        (await knowledge.ListItemsAfterAsync(Owner, topicId, null, Ct)).Select(i => i.Id).Order(StringComparer.Ordinal).ToArray();

    private List<JsonElement> Sources()
    {
        var lines = Assert.Single(cli.Calls).Stdin.TrimEnd('\n').Split('\n');
        Assert.StartsWith("<<<SOURCES-", lines[^3], StringComparison.Ordinal);
        using var document = JsonDocument.Parse(lines[^2]);
        return document.RootElement.EnumerateArray().Select(i => i.Clone()).ToList();
    }

    [Fact]
    public async Task A_request_with_no_job_runs_after_the_sweep()
    {
        var started = (await research.StartAsync(Owner, await TopicAsync(), "Which laptop?", false, Ct))!;
        Assert.True(await research.RequestRunAsync(started.Id, Ct));
        var sweeper = new Sweeper(store, research, queue, time, options, NullLogger<Sweeper>.Instance);

        Assert.Equal(1, await sweeper.SweepAsync(Ct));

        Assert.Equal(ResearchStatus.Ready, (await RunAsync(started.Id)).Status);
    }

    [Fact]
    public async Task A_start_with_no_request_runs_after_the_sweep()
    {
        var started = (await research.StartAsync(Owner, await TopicAsync(), "Which laptop?", false, Ct))!;
        var sweeper = new Sweeper(store, research, queue, time, options, NullLogger<Sweeper>.Instance);

        Assert.Equal(1, await sweeper.SweepAsync(Ct));

        Assert.False(await research.RequestRunAsync(started.Id, Ct));
        Assert.Equal(ResearchStatus.Ready, (await RunAsync(started.Id)).Status);
    }

    [Fact]
    public async Task ResearchRun_stores_the_answer_findings_and_open_questions_with_their_sources()
    {
        await AddAsync("a", summary: "Keyboard of A.", text: "Long text of A.");
        await AddAsync("b", summary: "Keyboard of B.");
        response = () => Output(new
        {
            answer = "A is best [1].",
            citations = new[] { "a" },
            findings = new[] { new { text = "Both are good [1][2].", citations = new[] { "a", "b" }, kind = "agree" } },
            openQuestions = new[] { "How long does it last?" },
            answeredQuestions = new[] { "What is the price?" },
        });
        var started = await StartAsync();
        await research.AddQuestionAsync(Owner, started.Id, "What is the price?", Ct);
        await research.AddQuestionAsync(Owner, started.Id, "Is it loud?", Ct);
        await knowledge.AddClaimAsync(Owner, "a", "A claim of A.", null, null, Ct);

        var done = await RunAsync(started.Id);

        Assert.Equal((ResearchStatus.Ready, "A is best [1]."), (done.Status, done.Answer));
        Assert.Equal(["a"], done.Citations);
        var finding = Assert.Single((await research.ListFindingsAsync(Owner, started.Id, Ct))!);
        Assert.Equal(("Both are good [1][2].", "agree"), (finding.Text, finding.Kind));
        Assert.Equal(["a", "b"], finding.Citations);
        Assert.Equal(["Is it loud?", "How long does it last?"], (await research.ListQuestionsAsync(Owner, started.Id, Ct))!.Select(q => q.Text));
        var (arguments, stdin) = Assert.Single(cli.Calls);
        Assert.Equal(SummaryPrompt.Arguments("", ResearchPrompt.Request, ResearchPrompt.Schema, ResearchPrompt.SystemPrompt), arguments);
        Assert.Contains("Which laptop has the best keyboard?", stdin);
        Assert.Contains("Is it loud?", stdin);
        var a = Sources()[0];
        Assert.Equal(("Title a", "Keyboard of A.", "Long text of A."), (a.GetProperty("title").GetString(), a.GetProperty("summary").GetString(), a.GetProperty("text").GetString()));
        Assert.Equal("A claim of A.", Assert.Single(a.GetProperty("claims").EnumerateArray()).GetString());
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task ResearchRun_links_the_cited_items_that_recall_found_and_no_others()
    {
        await AddAsync("a");
        await AddAsync("b");
        await AddAsync("c");
        await AddAsync("d", inTopic: false, title: "keyboard review D");
        await AddAsync("e", inTopic: false, title: "keyboard review E");
        await AddAsync("f", inTopic: false, title: "keyboard review F");
        response = () => Output(new
        {
            answer = "D says so [1].",
            citations = new[] { "d" },
            findings = new[] { new { text = "F too [1].", citations = new[] { "f" }, kind = "one-source" } },
            openQuestions = Array.Empty<string>(),
            answeredQuestions = Array.Empty<string>(),
        });
        var started = await StartAsync("Which keyboard?");

        await RunAsync(started.Id);

        Assert.Equal(6, Sources().Count);
        Assert.Equal(["a", "b", "c", "d", "f"], await TopicItemsAsync());
    }

    [Fact]
    public async Task ResearchRun_without_links_is_ready_with_no_answer_and_makes_no_call()
    {
        var started = await StartAsync();

        var done = await RunAsync(started.Id);

        Assert.Equal((ResearchStatus.Ready, null, null), (done.Status, done.Answer, done.Error));
        Assert.NotNull(done.UpdatedAt);
        Assert.Empty(cli.Calls);
        Assert.Empty(queue.Messages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResearchRun_completes_the_job_of_stopped_or_deleted_research_without_a_call(bool stopped)
    {
        await AddAsync("a");
        var id = "gone";
        if (stopped)
        {
            id = (await StartAsync()).Id;
            await research.ChangeAsync(Owner, id, null, true, null, Ct);
        }
        else
        {
            await queue.EnqueueAsync(Message(id), Ct);
        }

        Assert.True(await processor.ProcessNextAsync(Ct));

        Assert.Empty(cli.Calls);
        Assert.Empty(queue.Messages);
        Assert.Empty(queue.PoisonMessages);
    }

    private async Task<Research> AnsweredAsync()
    {
        await AddAsync("a");
        var started = await StartAsync();
        var done = await RunAsync(started.Id);
        await RequestAsync(started.Id);
        return done;
    }

    [Fact]
    public async Task ResearchRun_keeps_the_last_answer_after_a_usage_limit_and_does_not_count_the_attempt()
    {
        var first = await AnsweredAsync();
        response = () => Failure("Claude AI usage limit reached", 429);

        var waiting = await RunAsync(first.Id);

        Assert.Equal((ResearchStatus.WaitingQuota, "Answer [1].", null), (waiting.Status, waiting.Answer, waiting.Error));
        time.Advance(options.QuotaDelay);
        Assert.Equal(1, (await queue.ClaimAsync(options.Lease, QueueLanes.Knowledge, Ct))!.Attempts);
    }

    [Fact]
    public async Task ResearchRun_fails_only_at_the_last_attempt_with_a_short_error_and_keeps_the_answer()
    {
        var first = await AnsweredAsync();
        response = () => throw new InvalidOperationException("boom " + new string('x', 300));

        for (var attempt = 1; attempt < options.MaxAttempts; attempt++)
        {
            Assert.Equal(ResearchStatus.Running, (await RunAsync(first.Id)).Status);
            time.Advance(options.RetryMaxDelay);
        }

        var done = await RunAsync(first.Id);

        Assert.Equal((ResearchStatus.Failed, "Answer [1].", ResearchRunJob.MaxErrorLength), (done.Status, done.Answer, done.Error!.Length));
        Assert.Empty(queue.Messages);
        Assert.Single(queue.PoisonMessages);
    }

    [Fact]
    public async Task ResearchRun_an_auth_failure_fails_the_research_at_once_and_keeps_the_answer()
    {
        var first = await AnsweredAsync();
        response = () => Failure("Invalid API key", 401);

        var done = await RunAsync(first.Id);

        Assert.Equal((ResearchStatus.Failed, "Answer [1]."), (done.Status, done.Answer));
        Assert.Empty(queue.Messages);
        Assert.Empty(queue.PoisonMessages);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("auth")]
    [InlineData("last attempt")]
    public async Task ResearchRun_queues_one_more_job_for_a_request_during_the_run(string end)
    {
        await AddAsync("a");
        var started = await StartAsync();
        response = () =>
        {
            Assert.False(research.RequestRunAsync(started.Id, Ct).Result);
            return end == "success" ? Answer("Answer [1].", "a")
                : end == "auth" ? Failure("Invalid API key", 401)
                : throw new InvalidOperationException("boom");
        };

        if (end == "last attempt")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Job(queue).RunAsync(Message(started.Id), finalAttempt: true, Ct));
            Assert.Equal(2, queue.Messages.Count);
        }
        else
        {
            await RunAsync(started.Id);
            Assert.Single(queue.Messages);
        }

        var next = queue.Messages[^1];
        Assert.Equal((started.Id, JobKinds.ResearchRun, QueueLanes.Knowledge), (next.ItemId, next.Kind, next.Lane));
        Assert.Equal(ResearchStatus.Pending, (await research.GetForWorkerAsync(started.Id, Ct))!.Status);
    }

    [Fact]
    public async Task ResearchRun_fails_the_research_when_the_next_job_cannot_be_queued()
    {
        await AddAsync("a");
        var started = await StartAsync();
        response = () =>
        {
            Assert.False(research.RequestRunAsync(started.Id, Ct).Result);
            return Answer("Answer [1].", "a");
        };

        var result = await Job(new BrokenQueue()).RunAsync(Message(started.Id), finalAttempt: false, Ct);

        Assert.Equal(KindJobResult.Done, result);
        var done = (await research.GetForWorkerAsync(started.Id, Ct))!;
        Assert.Equal((ResearchStatus.Failed, "Answer [1]."), (done.Status, done.Answer));
        Assert.Empty(await research.ListQueuedRunsAsync(Ct));
    }

    [Fact]
    public async Task ResearchRun_a_shutdown_on_the_last_attempt_changes_nothing()
    {
        await AddAsync("a");
        var started = await StartAsync();
        using var stop = new CancellationTokenSource();
        response = () =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => Job(queue).RunAsync(Message(started.Id), finalAttempt: true, stop.Token));

        var done = (await research.GetForWorkerAsync(started.Id, Ct))!;
        Assert.Equal((ResearchStatus.Running, null), (done.Status, done.Error));
    }

    [Fact]
    public async Task ResearchRun_a_claim_beyond_the_attempt_limit_fails_the_research_without_work()
    {
        await AddAsync("a");
        var started = await StartAsync();
        for (var lost = 0; lost < options.MaxAttempts; lost++)
        {
            Assert.NotNull(await queue.ClaimAsync(options.Lease, QueueLanes.Knowledge, Ct));
            time.Advance(options.Lease);
        }

        var done = await RunAsync(started.Id);

        Assert.Equal(ResearchStatus.Failed, done.Status);
        Assert.NotNull(done.Error);
        Assert.Empty(cli.Calls);
        Assert.Single(queue.PoisonMessages);
    }

    [Fact]
    public async Task ResearchEvidence_never_reads_an_item_of_another_user()
    {
        var other = new ItemOwner("github", "2");
        await AddAsync("a");
        await AddAsync("theirs", inTopic: false, owner: other, title: "keyboard secret");
        // A link in my graph to their item, as a wrong link would leave it.
        Assert.True(await knowledge.AddLinkAsync(Owner, new KnowledgeLink("item-topic", "theirs", topicId, "model", "theirs"), Ct));
        var started = await StartAsync("Which keyboard?");

        var sources = await Evidence(new FixedRecallStore("theirs", "gone")).ReadAsync(started, withRecall: true, Ct);

        Assert.Equal(["a"], sources.Select(s => s.Id));
    }

    [Fact]
    public async Task ResearchEvidence_takes_the_newest_30_links_within_80000_characters_and_cuts_texts_first()
    {
        for (var i = 0; i < 40; i++)
        {
            await AddAsync($"i{i:00}", summary: new string('s', 1500), text: new string('t', 5000), capturedAt: $"2026-11-29T10:00:{i:00}.000Z");
        }

        var started = await StartAsync();

        var sources = await Evidence().ReadAsync(started, withRecall: false, Ct);

        Assert.Equal(Enumerable.Range(10, 30).Reverse().Select(i => $"i{i:00}"), sources.Select(s => s.Id));
        Assert.All(sources, s => Assert.Equal(1000, s.Summary!.Length));
        Assert.Equal(3000, sources[0].Text!.Length);
        Assert.Null(sources[^1].Text);
        Assert.Equal(80_000, sources.Sum(s => s.Title.Length + (s.Summary?.Length ?? 0) + (s.Text?.Length ?? 0)));
    }

    [Fact]
    public async Task ResearchEvidence_adds_at_most_20_items_of_recall_and_none_for_a_chat_turn()
    {
        await AddAsync("a");
        var ids = Enumerable.Range(0, 25).Select(i => $"r{i:00}").ToArray();
        foreach (var id in ids)
        {
            await AddAsync(id, inTopic: false, title: "keyboard " + id);
        }

        var started = await StartAsync("Which keyboard?");

        Assert.Equal(21, (await Evidence().ReadAsync(started, withRecall: true, Ct)).Count);
        Assert.Equal(["a"], (await Evidence().ReadAsync(started, withRecall: false, Ct)).Select(s => s.Id));
    }

    [Fact]
    public void ResearchRun_is_registered_in_the_worker_host()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Store:Provider"] = "InMemory";
        builder.Configuration["Queue:Provider"] = "InMemory";
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();

        Assert.Single(host.Services.GetServices<IKindJob>().OfType<ResearchRunJob>());
    }

    private sealed class FixedRecallStore(params string[] ids) : IRecallStore
    {
        public Task<RecallResult> SearchAsync(OwnerScope scope, RecallQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new RecallResult(
                ids.Select(id => new RecallItemHit(id, id, "web", "2026-12-22T12:00:00Z", false, 1, [], "")).ToList(), [], [], []));
    }

    private sealed class BrokenQueue : IProcessingQueue
    {
        public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken) => throw new InvalidOperationException("queue down");

        public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
