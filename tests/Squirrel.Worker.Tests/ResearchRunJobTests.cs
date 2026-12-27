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
    private readonly InMemoryLearningStore learnings;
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
        learnings = new InMemoryLearningStore(store, knowledge, time);
        research = new InMemoryResearchStore(time);
        cli = new FakeClaudeCli(() => response());
        var runner = new PipelineRunner(new HandlerRegistry([]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        processor = new JobProcessor(queue, store, store, runner, options, time, NullLogger<JobProcessor>.Instance, [Job(queue)]);
    }

    private ResearchEvidence Evidence(IRecallStore? recall = null) =>
        new(knowledge, recall ?? new InMemoryRecallStore(store, knowledge), store, store, new OwnerPolicy(null), learnings);

    private ResearchRunJob Job(IProcessingQueue jobs, IRecallStore? recall = null) =>
        new(research, knowledge, Evidence(recall), cli, new ClaudeOptions(), jobs, NullLogger<ResearchRunJob>.Instance);

    private static ClaudeCliResult Output(object structured) =>
        new(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = structured }), "");

    private static ClaudeCliResult Answer(string answer, params string[] citations) =>
        Output(new
        {
            answer,
            citations,
            findings = citations.Length == 0 ? [] : new[] { new { text = "Found [1].", citations = new[] { citations[0] }, kind = "one-source", why = "Because." } },
            openQuestions = Array.Empty<string>(),
            answeredQuestions = Array.Empty<string>(),
        });

    private static ClaudeCliResult Unlisted(string answer) =>
        Output(new { answer, citations = new[] { "a" }, findings = Array.Empty<object>(), openQuestions = Array.Empty<string>(), answeredQuestions = Array.Empty<string>() });

    private static ClaudeCliResult Failure(string result, int status) =>
        new(1, JsonSerializer.Serialize(new { type = "result", is_error = true, result, api_error_status = status }), "");

    private async Task AddAsync(string id, bool inTopic = true, ItemOwner? owner = null, string? summary = null, string? text = null,
        string capturedAt = "2026-11-29T10:00:00.000Z", string? title = null, string? url = null, bool found = false, string? displayTitle = null)
    {
        var by = owner ?? Me;
        await store.CreateIfAbsentAsync(Items.New(id) with { Owner = by, Summary = summary, CapturedAt = capturedAt, Title = found ? null : title ?? "Title " + id, DisplayTitle = displayTitle, Url = url ?? Items.New(id).Url }, Ct);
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
        // Each text gets the same share, to one character of rounding.
        Assert.InRange(sources.Max(s => s.Text!.Length) - sources.Min(s => s.Text!.Length), 0, 1);
        Assert.All(sources, s => Assert.Equal($"only the first {s.Text!.Length} of 5000 characters are here", s.TextCut));
        Assert.Equal(80_000, sources.Sum(s => s.Title.Length + (s.Summary?.Length ?? 0) + s.Text!.Length));
    }

    [Fact]
    public async Task ResearchEvidence_says_that_each_text_is_missing_when_summaries_and_claims_fill_the_room()
    {
        for (var i = 0; i < 30; i++)
        {
            await AddAsync($"i{i:00}", summary: new string('s', 1000), text: new string('t', 500));
            for (var claim = 0; claim < 10; claim++)
            {
                Assert.NotNull(await knowledge.AddClaimAsync(Owner, $"i{i:00}", claim + new string('c', 300), null, null, Ct));
            }
        }

        var sources = await Evidence().ReadAsync(await StartAsync(), withRecall: false, Ct);

        Assert.Equal(80_000, sources.Sum(s => s.Title.Length + (s.Summary?.Length ?? 0) + s.Claims.Sum(c => c.Length)));
        Assert.All(sources, s => Assert.Equal((null, "only the first 0 of 500 characters are here"), (s.Text, s.TextCut)));
    }

    /// <summary>One long text first, then seven short ones.</summary>
    private async Task<IReadOnlyList<ResearchSource>> ReadLongAndShortAsync(int longLength)
    {
        await AddAsync("long", text: new string('l', longLength), capturedAt: "2026-11-29T11:00:00.000Z");
        for (var i = 0; i < 7; i++)
        {
            await AddAsync($"s{i}", summary: "Summary.", text: new string('s', 1000));
        }

        return await Evidence().ReadAsync(await StartAsync(), withRecall: false, Ct);
    }

    [Fact]
    public async Task ResearchEvidence_gives_a_long_text_all_the_room_that_short_ones_leave()
    {
        var sources = await ReadLongAndShortAsync(100_000);

        Assert.All(sources.Skip(1), s => Assert.Equal((1000, null), (s.Text!.Length, s.TextCut)));
        Assert.All(sources.Skip(1), s => Assert.Equal("Summary.", s.Summary));
        Assert.Equal(80_000, sources.Sum(s => s.Title.Length + (s.Summary?.Length ?? 0) + s.Text!.Length));
        Assert.Equal($"only the first {sources[0].Text!.Length} of 100000 characters are here", sources[0].TextCut);
    }

    [Fact]
    public async Task ResearchEvidence_gives_a_text_that_fits_whole_and_without_a_cut_note()
    {
        var sources = await ReadLongAndShortAsync(62_221);

        Assert.Equal((62_221, null), (sources[0].Text!.Length, sources[0].TextCut));
    }

    [Theory]
    [InlineData("What are the learnings of the blog post Rethinking Claude Code best practices? List each.", true)]
    [InlineData("What does HTTPS://claude.dev/blog/rethinking/ say?", true)]
    [InlineData("What does claude.dev/blog/rethinking say?", true)]
    [InlineData("What does claude.dev/blog/rethinking-more say?", false)]
    [InlineData("What are the Claude Code practices?", false)]
    public async Task ResearchEvidence_gives_an_item_that_the_question_names_its_text_first(string question, bool named)
    {
        await AddAsync("a", text: new string('a', 62_000), title: "Rethinking Claude Code best practices | Claude",
            url: "https://www.claude.dev/blog/rethinking/", capturedAt: "2026-11-29T09:00:00.000Z");
        await AddAsync("b", text: new string('b', 70_000));
        var started = await StartAsync(question);

        var sources = await Evidence().ReadAsync(started, withRecall: false, Ct);
        var turn = await Evidence().ReadAsync(started with { Question = "Why?" }, withRecall: false, Ct, question);

        foreach (var read in new[] { sources, turn })
        {
            Assert.Equal(["b", "a"], read.Select(s => s.Id));
            Assert.Equal(named, read[1].Text!.Length == 62_000);
            Assert.Equal(named, read[1].TextCut is null);
        }
    }

    private const string ModelTitle = "Rethinking Claude Code best practices: configure your setup for long-running ses";
    private const string PageTitle = "Rethinking Claude Code best practices / claude.dev Blog";
    private const string Measured = "What are the learnings of the blog post Rethinking Claude Code best practices?";

    [Theory]
    [InlineData(ModelTitle, PageTitle)]
    [InlineData(null, PageTitle)]
    public async Task ResearchEvidence_reads_the_named_article_of_the_measured_case_in_full(string? displayTitle, string pageTitle)
    {
        // A found item has no captured title.
        await AddAsync("article", text: new string('a', 62_000), capturedAt: "2026-11-29T09:00:00.000Z", found: true, displayTitle: displayTitle);
        await store.SaveAsync("article", Artifacts.Title, pageTitle, Ct);

        for (var i = 0; i < 7; i++)
        {
            await AddAsync($"s{i}", summary: "Summary.", text: new string('s', 1000));
        }

        foreach (var id in new[] { "r1", "r2" })
        {
            await AddAsync(id, inTopic: false, summary: new string('r', 1000), text: new string('r', 60_000));
        }

        var sources = await Evidence(new FixedRecallStore("r1", "r2")).ReadAsync(await StartAsync(Measured), withRecall: true, Ct);

        var named = Assert.Single(sources, s => s.NamedByQuestion);
        Assert.Equal(("article", 62_000, null), (named.Id, named.Text!.Length, named.TextCut));
        Assert.All(sources.Where(s => s.Id.StartsWith('s')), s => Assert.Null(s.TextCut));
        Assert.Equal(10, sources.Count);
    }

    [Theory]
    [InlineData("Alpha beta: gamma delta epsilon zeta", "What is alpha beta?", false)]
    [InlineData("Alpha beta: gamma delta", "What is alpha beta?", false)]
    [InlineData("Alpha beta: gamma delta", "What is alpha beta and gamma delta?", true)]
    [InlineData("Gamma delta epsilon | Alpha beta", "What is alpha beta?", false)]
    [InlineData("How to get started with Kubernetes", "How to get started with Claude Code?", false)]
    [InlineData("Get the most out of Cursor", "How do I get the most out of Claude Code?", false)]
    [InlineData("Best practices for writing unit tests", "What are the best practices for writing skills?", false)]
    [InlineData("How to build fast parsers", "How to build fast parsers?", true)]
    [InlineData("Gamma delta: alpha beta epsilon", "What is alpha beta epsilon?", true)]
    [InlineData("Alpha beta gamma / Some Blog", "What is alpha beta gamma?", true)]
    [InlineData("Alpha beta gamma delta epsilon", "What is alpha beta gamma?", false)]
    [InlineData("Alpha beta gamma delta epsilon", "What is alpha beta gamma delta?", false)]
    [InlineData("Alpha beta gamma delta epsilon", "What is beta gamma delta epsilon?", false)]
    [InlineData("Alpha beta", "What is alpha beta?", true)]
    [InlineData("Alpha", "What is alpha?", false)]
    [InlineData("Hooks | Claude Code", "What is new in Claude Code?", false)]
    [InlineData("Claude Code - Tips", "What is new in Claude Code?", false)]
    public async Task ResearchEvidence_knows_a_title_that_the_question_holds(string title, string question, bool named)
    {
        await AddAsync("a", title: title);

        var source = Assert.Single(await Evidence().ReadAsync(await StartAsync(question), withRecall: false, Ct));

        Assert.Equal(named, source.NamedByQuestion);
    }

    [Theory]
    [InlineData("Configure hooks for teams | Claude Code")]
    [InlineData("Claude Code: release notes")]
    [InlineData("Claude Code")]
    public async Task ResearchEvidence_does_not_name_an_item_by_the_generic_part_of_its_title(string generic)
    {
        await AddAsync("article", title: PageTitle, text: new string('a', 62_000));
        await AddAsync("b", title: generic);

        var sources = await Evidence().ReadAsync(await StartAsync(Measured), withRecall: false, Ct);

        Assert.Equal(["article"], sources.Where(s => s.NamedByQuestion).Select(s => s.Id));
    }

    [Fact]
    public async Task ResearchEvidence_names_an_item_by_its_address_also_when_the_address_is_short()
    {
        await AddAsync("a", url: "https://a.io");
        await AddAsync("b", title: PageTitle);

        var sources = await Evidence().ReadAsync(await StartAsync("Compare a.io with Rethinking Claude Code best practices"), withRecall: false, Ct);

        Assert.DoesNotContain(sources, s => s.NamedByQuestion);
    }

    [Theory]
    [InlineData("https://github.com/foo/bar", "https://github.com/foo/bar-cli")]
    [InlineData("https://a.io/blog", "https://a.io/blog/post")]
    public async Task ResearchEvidence_names_both_items_when_one_address_is_the_start_of_the_other(string shorter, string longer)
    {
        await AddAsync("a", url: shorter, text: new string('a', 30_000));
        await AddAsync("b", url: longer, text: new string('b', 30_000));
        await AddAsync("c", text: new string('c', 70_000));

        var sources = await Evidence().ReadAsync(await StartAsync($"Compare {shorter} with {longer}"), withRecall: false, Ct);

        Assert.All(sources.Where(s => s.Id != "c"), s => Assert.Null(s.TextCut));
        Assert.DoesNotContain(sources, s => s.NamedByQuestion);
    }

    [Fact]
    public async Task ResearchEvidence_names_an_item_by_the_address_in_a_chat_turn_although_its_title_is_a_piece_of_another()
    {
        await AddAsync("a", title: "Alpha beta gamma", url: "https://a.io");
        await AddAsync("b", title: "Alpha beta gamma delta");
        var started = await StartAsync("What is alpha beta gamma delta?");

        var sources = await Evidence().ReadAsync(started, withRecall: false, Ct, "And a.io?");

        Assert.DoesNotContain(sources, s => s.NamedByQuestion);
    }

    [Fact]
    public async Task ResearchEvidence_drops_a_piece_of_a_longer_title_only_within_one_question()
    {
        await AddAsync("a", title: "Alpha beta gamma", text: new string('a', 30_000));
        await AddAsync("b", title: "Alpha beta gamma delta", text: new string('b', 30_000));
        await AddAsync("c", text: new string('c', 70_000));
        var started = await StartAsync("What is alpha beta gamma delta?");

        var sources = await Evidence().ReadAsync(started, withRecall: false, Ct, "What does alpha beta gamma say?");

        Assert.All(sources.Where(s => s.Id != "c"), s => Assert.Null(s.TextCut));
        Assert.DoesNotContain(sources, s => s.NamedByQuestion);
    }

    [Fact]
    public async Task ResearchEvidence_gives_the_texts_of_the_topic_room_before_anything_of_recall()
    {
        await AddAsync("a", text: new string('a', 50_000));
        await AddAsync("b", text: new string('b', 50_000));
        await AddAsync("r", inTopic: false, summary: new string('r', 1000), text: new string('r', 10));

        var sources = await Evidence(new FixedRecallStore("r")).ReadAsync(await StartAsync(), withRecall: true, Ct);

        Assert.Equal(["a", "b"], sources.Select(s => s.Id));
        Assert.Equal(80_000, sources.Sum(s => s.Title.Length + s.Text!.Length));
    }

    [Fact]
    public async Task ResearchEvidence_gives_a_named_item_of_the_topic_its_text_first_and_keeps_the_order()
    {
        await AddAsync("a", text: new string('a', 70_000), capturedAt: "2026-11-29T11:00:00.000Z");
        await AddAsync("b", title: "Alpha beta", text: new string('b', 30_000));

        var sources = await Evidence().ReadAsync(await StartAsync("What is alpha beta?"), withRecall: false, Ct);

        Assert.Equal(["a", "b"], sources.Select(s => s.Id));
        Assert.Equal((30_000, true), (sources[1].Text!.Length, sources[1].NamedByQuestion));
        Assert.NotNull(sources[0].TextCut);
    }

    [Theory]
    [InlineData("Claude Code", null)]
    [InlineData(Measured, null)]
    [InlineData("Release notes", "https://a.io/blog")]
    public async Task ResearchEvidence_never_names_an_item_of_recall(string title, string? url)
    {
        await AddAsync("a", text: new string('a', 62_000));
        await AddAsync("b", text: new string('b', 10_000));
        await AddAsync("r", inTopic: false, title: title, url: url, text: new string('r', 60_000));

        var sources = await Evidence(new FixedRecallStore("r")).ReadAsync(await StartAsync($"{Measured} See a.io/blog"), withRecall: true, Ct);

        Assert.Equal(["a", "b", "r"], sources.Select(s => s.Id));
        Assert.All(sources.Take(2), s => Assert.Null(s.TextCut));
        Assert.DoesNotContain(sources, s => s.NamedByQuestion);
    }

    [Fact]
    public async Task ResearchRun_tells_the_model_which_source_the_question_names_only_when_it_is_one()
    {
        await AddAsync("a", title: "Alpha beta");
        await AddAsync("b", title: "Gamma delta");

        var started = await StartAsync("What is alpha beta?");
        await RunAsync(started.Id);

        Assert.Equal(["a"], Sources().Where(s => s.TryGetProperty("namedByQuestion", out var v) && v.GetBoolean()).Select(s => s.GetProperty("id").GetString()));

        var both = await Evidence().ReadAsync(started with { Question = "Alpha beta or gamma delta?" }, withRecall: false, Ct);
        Assert.DoesNotContain(both, s => s.NamedByQuestion);
    }

    [Fact]
    public async Task ResearchRun_asks_once_more_for_the_findings_of_an_answer_without_any()
    {
        await AddAsync("a");
        response = () => cli.Calls.Count == 1 ? Unlisted("The list is (1) x [1].") : Answer("Two things [1].", "a");
        var started = await StartAsync();

        var done = await RunAsync(started.Id);

        Assert.Equal("Two things [1].", done.Answer);
        Assert.Equal("Because.", Assert.Single((await research.ListFindingsAsync(Owner, started.Id, Ct))!).Why);
        Assert.Equal(2, cli.Calls.Count);
        var nonces = cli.Calls.Select(c => System.Text.RegularExpressions.Regex.Match(c.Stdin, "^<<<QUESTION-([^ ]+) START>>>").Groups[1].Value).ToList();
        Assert.NotEqual(nonces[0], nonces[1]);
        Assert.Equal(
            cli.Calls[0].Stdin.Replace(nonces[0], nonces[1])
                + ResearchPrompt.Block("EARLIERANSWER", """{"answer":"The list is (1) x [1].","citations":["a"]}""", nonces[1]),
            cli.Calls[1].Stdin);
        Assert.Equal(SummaryPrompt.Arguments("", ResearchPrompt.FindingsRequest, ResearchPrompt.FindingsSchema, ResearchPrompt.SystemPrompt), cli.Calls[1].Arguments);
    }

    [Theory]
    [InlineData("no structured output")]
    [InlineData("refused")]
    [InlineData("login")]
    [InlineData("wrong shape")]
    [InlineData("dropped finding")]
    [InlineData("no source")]
    public async Task ResearchRun_takes_the_findings_from_the_first_answer_when_the_second_call_has_none(string second)
    {
        await AddAsync("a");
        response = () => cli.Calls.Count == 1 ? Unlisted("First [1].") : second switch
        {
            "no structured output" => new(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "No findings." }), ""),
            "refused" => Failure("The output does not fit the schema.", 0),
            "login" => Failure("Invalid API key", 401),
            "wrong shape" => Output(new { answer = "Second [1]." }),
            "dropped finding" => Output(new
            {
                answer = "Second [1].",
                citations = new[] { "a" },
                findings = new[] { new { text = "Lost [1].", citations = new[] { "nope" }, kind = "one-source", why = "" } },
                openQuestions = Array.Empty<string>(),
                answeredQuestions = Array.Empty<string>(),
            }),
            _ => Answer("No source."),
        };
        var started = await StartAsync();

        var done = await RunAsync(started.Id);

        Assert.Equal((ResearchStatus.Ready, "First [1]."), (done.Status, done.Answer));
        var finding = Assert.Single((await research.ListFindingsAsync(Owner, started.Id, Ct))!);
        Assert.Equal(("First [1].", "one-source", null), (finding.Text, finding.Kind, finding.Why));
        Assert.Equal(["a"], finding.Citations);
        Assert.Equal(2, cli.Calls.Count);
    }

    [Theory]
    [InlineData("No source.")]
    [InlineData("")]
    public async Task ResearchRun_keeps_the_first_answer_when_the_second_call_has_findings_and_no_answer(string answer)
    {
        await AddAsync("a");
        response = () => cli.Calls.Count == 1 ? Unlisted("First [1].") : Output(new
        {
            answer,
            citations = Array.Empty<string>(),
            findings = new[] { new { text = "Found [1].", citations = new[] { "a" }, kind = "one-source", why = "Because." } },
            openQuestions = Array.Empty<string>(),
            answeredQuestions = Array.Empty<string>(),
        });
        var started = await StartAsync();

        var done = await RunAsync(started.Id);

        Assert.Equal((ResearchStatus.Ready, "First [1]."), (done.Status, done.Answer));
        Assert.Equal(["a"], done.Citations);
        Assert.Equal("Found [1].", Assert.Single((await research.ListFindingsAsync(Owner, started.Id, Ct))!).Text);
    }

    [Fact]
    public async Task ResearchRun_makes_no_second_call_for_an_answer_without_a_source()
    {
        await AddAsync("a");
        response = () => Answer("A guess.");
        var started = await StartAsync();

        await RunAsync(started.Id);

        Assert.Single(cli.Calls);
    }

    [Fact]
    public async Task ResearchRun_waits_when_the_second_call_hits_the_usage_limit()
    {
        await AddAsync("a");
        response = () => cli.Calls.Count == 1 ? Unlisted("First [1].") : Failure("Claude AI usage limit reached", 429);
        var started = await StartAsync();

        var waiting = await RunAsync(started.Id);

        Assert.Equal((ResearchStatus.WaitingQuota, null), (waiting.Status, waiting.Answer));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ResearchEvidence_keeps_a_named_article_whole_beside_29_items_with_full_summaries(int named)
    {
        var length = named == 1 ? 62_000 : 40_000;
        for (var n = 0; n < named; n++)
        {
            await AddAsync($"article{n}", title: n == 0 ? "Alpha beta" : "Gamma delta", text: new string('a', length), capturedAt: "2026-11-29T09:00:00.000Z");
        }

        for (var i = 0; i < 30 - named; i++)
        {
            await AddAsync($"s{i:00}", summary: new string('s', 1000), text: new string('s', 5000));
        }

        var sources = await Evidence().ReadAsync(await StartAsync("Compare alpha beta with gamma delta"), withRecall: false, Ct);

        Assert.Equal(30, sources.Count);
        var articles = sources.Where(s => s.Id.StartsWith('a')).ToList();
        if (named == 1)
        {
            Assert.Equal((62_000, null), (articles[0].Text!.Length, articles[0].TextCut));
        }
        else
        {
            Assert.All(articles, s => Assert.InRange(s.Text!.Length, 32_480, 32_500));
        }

        Assert.Equal(80_000, sources.Sum(s => s.Title.Length + (s.Summary?.Length ?? 0) + (s.Text?.Length ?? 0)));
    }

    [Fact]
    public async Task ResearchEvidence_holds_a_named_text_to_65000_characters_when_others_need_the_rest()
    {
        await AddAsync("a", title: "Alpha beta", text: new string('a', 75_000));
        await AddAsync("b", text: new string('b', 70_000));

        var sources = await Evidence().ReadAsync(await StartAsync("What is alpha beta?"), withRecall: false, Ct);

        var article = Assert.Single(sources, s => s.Id == "a");
        Assert.Equal(65_000, article.Title.Length + article.Text!.Length);
        Assert.Equal(80_000, sources.Sum(s => s.Title.Length + s.Text!.Length));
    }

    [Fact]
    public async Task ResearchEvidence_gives_a_named_text_the_room_that_nothing_else_uses()
    {
        await AddAsync("a", title: "Alpha beta", text: new string('a', 75_000));

        var source = Assert.Single(await Evidence().ReadAsync(await StartAsync("What is alpha beta?"), withRecall: false, Ct));

        Assert.Equal((75_000, null), (source.Text!.Length, source.TextCut));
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

    private Task TeachAsync(string id, params LearningEntry[] entries) => learnings.ReplaceForItemAsync(Owner, id, entries, Ct);

    private static LearningEntry Lesson(string text, int position, string why = "Why.", string? how = null, string? join = null) =>
        new(text, why, how, null, position, join);

    private async Task MentionAsync(string from, string to) =>
        Assert.True(await knowledge.AddLinkAsync(Owner, new KnowledgeLink(KnowledgeModel.Mentions, from, to, "model", from), Ct));

    private static int Length(ResearchSource source) =>
        source.Title.Length + (source.Summary?.Length ?? 0) + (source.Text?.Length ?? 0) + source.Claims.Sum(c => c.Length)
        + (source.Learnings?.Sum(l => l.Text.Length + (l.Why?.Length ?? 0) + (l.How?.Length ?? 0)) ?? 0);

    [Fact]
    public async Task The_learnings_of_ten_long_articles_are_all_in_the_input_of_a_run()
    {
        for (var i = 0; i < 10; i++)
        {
            await AddAsync($"i{i}", summary: new string('s', 1000), text: new string('t', 60_000));
            await TeachAsync($"i{i}", Enumerable.Range(0, 12).Select(n => Lesson($"Lesson {i}-{n}", n, how: "Do it.")).ToArray());
        }

        var started = await StartAsync();

        await RunAsync(started.Id);

        var sources = Sources();
        Assert.Equal(10, sources.Count);
        foreach (var source in sources)
        {
            var i = source.GetProperty("id").GetString()![1..];
            var given = source.GetProperty("learnings").EnumerateArray().ToList();
            Assert.Equal(Enumerable.Range(0, 12).Select(n => $"Lesson {i}-{n}"), given.Select(l => l.GetProperty("text").GetString()));
            Assert.All(given, l => Assert.Equal(("Why.", "Do it."), (l.GetProperty("why").GetString(), l.GetProperty("how").GetString())));
            Assert.False(source.TryGetProperty("mentions", out _));
        }

        var total = (await Evidence().ReadAsync(started, withRecall: true, Ct)).Sum(Length);
        Assert.InRange(total, 1, ResearchEvidence.MaxTotalLength);
    }

    [Fact]
    public async Task ResearchEvidence_gives_claims_only_for_an_item_without_learnings()
    {
        await AddAsync("taught");
        await AddAsync("claimed");
        foreach (var id in new[] { "taught", "claimed" })
        {
            Assert.NotNull(await knowledge.AddClaimAsync(Owner, id, "A claim.", null, null, Ct));
        }

        await TeachAsync("taught", Lesson("A lesson", 0));

        var sources = await Evidence().ReadAsync(await StartAsync(), withRecall: false, Ct);

        var taught = sources.Single(s => s.Id == "taught");
        Assert.Empty(taught.Claims);
        Assert.Equal("A lesson", Assert.Single(taught.Learnings!).Text);
        var claimed = sources.Single(s => s.Id == "claimed");
        Assert.Equal(["A claim."], claimed.Claims);
        Assert.Null(claimed.Learnings);
    }

    [Fact]
    public async Task ResearchEvidence_gives_sources_that_share_a_learning_the_same_learningId()
    {
        await AddAsync("a");
        await AddAsync("b");
        await TeachAsync("a", Lesson("Shared", 0));
        var id = Assert.Single(await learnings.ListForItemAsync(Owner, "a", Ct)).Id;
        await TeachAsync("b", Lesson("Said in other words", 0, join: id), Lesson("Own", 1));

        var sources = await Evidence().ReadAsync(await StartAsync(), withRecall: false, Ct);

        var a = sources.Single(s => s.Id == "a").Learnings!;
        var b = sources.Single(s => s.Id == "b").Learnings!;
        Assert.Equal((id, "Shared"), (a[0].LearningId, a[0].Text));
        Assert.Equal((id, "Said in other words"), (b[0].LearningId, b[0].Text));
        Assert.NotEqual(id, b[1].LearningId);
    }

    [Theory]
    [InlineData(13, 10, 12)]
    [InlineData(12, 240, 6)]
    public async Task ResearchEvidence_gives_at_most_12_learnings_and_1500_characters_of_one_item(int stored, int why, int given)
    {
        await AddAsync("a");
        await TeachAsync("a", Enumerable.Range(0, stored).Select(n => Lesson($"Lesson {n:00}", n, new string('w', why))).ToArray());

        var source = Assert.Single(await Evidence().ReadAsync(await StartAsync(), withRecall: false, Ct));

        Assert.Equal(Enumerable.Range(0, given).Select(n => $"Lesson {n:00}"), source.Learnings!.Select(l => l.Text));
        Assert.All(source.Learnings!, l => Assert.Equal((why, null), (l.Why!.Length, l.How)));
    }

    [Theory]
    [InlineData(false, "one-source")]
    [InlineData(true, "agree")]
    public async Task A_reel_and_its_article_are_one_source_of_a_finding(bool third, string expected)
    {
        await AddAsync("article");
        await AddAsync("reel");
        await AddAsync("other");
        await MentionAsync("reel", "article");
        string[] cited = third ? ["reel", "article", "other"] : ["reel", "article"];
        response = () => Output(new
        {
            answer = "Yes [1].",
            citations = new[] { "article" },
            findings = new[] { new { text = "Found [1][2][3].", citations = cited, kind = "agree", why = "" } },
            openQuestions = Array.Empty<string>(),
            answeredQuestions = Array.Empty<string>(),
        });
        var started = await StartAsync();

        await RunAsync(started.Id);

        Assert.Equal(expected, Assert.Single((await research.ListFindingsAsync(Owner, started.Id, Ct))!).Kind);
    }

    [Fact]
    public async Task A_finding_from_the_answer_does_not_count_a_reel_and_its_article_twice()
    {
        await AddAsync("article");
        await AddAsync("reel");
        await MentionAsync("reel", "article");
        response = () => Output(new
        {
            answer = "Yes [1][2].",
            citations = new[] { "reel", "article" },
            findings = Array.Empty<object>(),
            openQuestions = Array.Empty<string>(),
            answeredQuestions = Array.Empty<string>(),
        });
        var started = await StartAsync();

        await RunAsync(started.Id);

        Assert.Equal("one-source", Assert.Single((await research.ListFindingsAsync(Owner, started.Id, Ct))!).Kind);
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
