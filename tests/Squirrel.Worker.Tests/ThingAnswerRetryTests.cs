using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>A yes on a guess ends with the item (docs/pipeline-contract.md "Answers on a guess").</summary>
public class ThingAnswerRetryTests
{
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly ItemOwner Mine = new("github", "1");
    private static readonly OwnerScope Scope = new(Mine, IncludeUnowned: false);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly ManualTime time = new(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore items = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryProcessingQueue queue;
    private readonly FailingSteps steps;
    private readonly FoundOptions found = new();
    private readonly WorkerOptions options = new() { Lanes = QueueLanes.Knowledge, MaxAttempts = 2 };
    private readonly CaptureService api;
    private FoundItems step = null!;
    private ThingAnswerJob job = null!;
    private JobProcessor processor = null!;
    private Sweeper sweeper = null!;

    public ThingAnswerRetryTests()
    {
        knowledge = new InMemoryKnowledgeStore(items);
        queue = new InMemoryProcessingQueue(time);
        steps = new FailingSteps(items);
        api = new CaptureService(items, queue, time, NullLogger<CaptureService>.Instance, items,
            thingLabels: new ThingLabels(new Dictionary<string, string> { ["book"] = "Books" }));
        Start();
    }

    /// <summary>A new worker process: the count of the day and the memory of the sweep start again.</summary>
    private void Start()
    {
        step = new FoundItems(items, steps, items, queue, knowledge, Me, found, time, NullLogger<FoundItems>.Instance, TestKinds.All);
        job = new ThingAnswerJob(items, steps, items, step, time);
        processor = new JobProcessor(queue, items, items, null!, options, time, NullLogger<JobProcessor>.Instance, [job]);
        sweeper = new Sweeper(items, new InMemoryResearchStore(time), queue, time, options, NullLogger<Sweeper>.Instance, queue, items, [job]);
    }

    private static string Url(string name) => "https://www.goodreads.com/book/isbn/" + name;

    private async Task GuessAsync(string id, params string[] names)
    {
        await items.CreateIfAbsentAsync(Items.New(id, "summarised", url: $"https://www.instagram.com/reel/{id}/") with { Owner = Mine }, Ct);
        var things = names.Select(n => new PostThing("book", n, null, null, null, ["screen"]) { Status = ToolStatus.Guess, Url = Url(n), Title = n });
        await items.AddAsync(id, new CaptureStep(PipelineSteps.Things, "Things", "1", StepStatus.Done, null, null,
            JsonSerializer.SerializeToElement(new { things }, SquirrelJson.Options), null), Ct);
    }

    private async Task AnswerAsync(string id, string name, string answer = ThingAnswer.Yes) =>
        Assert.Equal(ThingAnswerOutcome.Answered, await api.AnswerThingAsync(Scope, id, new ThingAnswerRequest("book", name, null, Url(name), answer), Ct));

    private async Task<ThingInfo> ThingAsync(string id, string name) => (await api.GetAsync(Scope, id, Ct))!.Things!.Single(t => t.Name == name);

    private async Task AssertPendingAsync(string id, string name, string? waits = null)
    {
        var thing = await ThingAsync(id, name);
        Assert.Equal((ToolStatus.Confirmed, (string?)null, true, waits), (thing.Status, thing.ItemId, thing.Pending, thing.Waits));
    }

    private async Task AssertMadeAsync(string id, string name)
    {
        var thing = await ThingAsync(id, name);
        Assert.NotNull(thing.ItemId);
        Assert.Equal((false, (string?)null), (thing.Pending, thing.Waits));
    }

    private async Task AssertOverAsync(string id, string name)
    {
        var thing = await ThingAsync(id, name);
        Assert.Equal((null, false), (thing.ItemId, thing.Pending));
    }

    private async Task RunJobsAsync()
    {
        while (await processor.ProcessNextAsync(Ct))
        {
            time.Now += TimeSpan.FromSeconds(1);
        }
    }

    private async Task PoisonAsync()
    {
        steps.Fail = true;
        for (var attempt = 0; attempt < options.MaxAttempts; attempt++)
        {
            Assert.True(await processor.ProcessNextAsync(Ct));
            time.Now += options.RetryMaxDelay;
        }

        steps.Fail = false;
        Assert.False(await processor.ProcessNextAsync(Ct));
    }

    [Fact]
    public async Task A_found_step_that_fails_runs_again_and_makes_the_item()
    {
        await GuessAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");
        await AssertPendingAsync("reel", "Dune");

        steps.Fail = true;
        Assert.True(await processor.ProcessNextAsync(Ct));
        await AssertPendingAsync("reel", "Dune");

        steps.Fail = false;
        time.Now += options.RetryMaxDelay;
        await RunJobsAsync();

        await AssertMadeAsync("reel", "Dune");
    }

    [Fact]
    public async Task At_the_limit_of_the_day_the_job_waits_for_the_next_day_without_an_attempt()
    {
        found.MaxPerDay = 1;
        await GuessAsync("first", "Emma");
        await GuessAsync("reel", "Dune");
        await AnswerAsync("first", "Emma");
        await AnswerAsync("reel", "Dune");

        await RunJobsAsync();

        await AssertMadeAsync("first", "Emma");
        await AssertPendingAsync("reel", "Dune", FoundSkips.DailyLimit);

        time.Now = new DateTimeOffset(2026, 12, 29, 23, 59, 0, TimeSpan.Zero);
        Assert.False(await processor.ProcessNextAsync(Ct));

        time.Now = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
        await AssertPendingAsync("reel", "Dune");
        var claimed = (await queue.ClaimAsync(TimeSpan.Zero, QueueLanes.Knowledge, Ct))!;
        Assert.Equal(1, claimed.Attempts);
        await queue.ReleaseAsync(claimed, TimeSpan.Zero, Ct);
        await RunJobsAsync();

        await AssertMadeAsync("reel", "Dune");
    }

    [Fact]
    public async Task A_job_that_waits_for_the_next_day_does_not_stop_the_sweep_and_is_not_queued_twice()
    {
        found.MaxPerDay = 0;
        options.Lanes = "default,knowledge";
        Start();
        await GuessAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");
        await RunJobsAsync();
        await items.CreateIfAbsentAsync(Items.New("stuck"), Ct);
        time.Now += TimeSpan.FromHours(2);

        Assert.Equal(1, await sweeper.SweepAsync(Ct));

        Assert.Equal(["reel", "stuck"], queue.Messages.Select(m => m.ItemId).Order());
    }

    [Fact]
    public async Task The_sweep_queues_a_poisoned_answer_again_after_an_hour_and_then_once_a_day()
    {
        await GuessAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");
        var answered = time.Now;
        await PoisonAsync();
        await AssertPendingAsync("reel", "Dune");

        time.Now = answered + TimeSpan.FromMinutes(59);
        Assert.Equal(0, await sweeper.SweepAsync(Ct));
        time.Now = answered + TimeSpan.FromHours(1);
        var queuedAt = time.Now;
        Assert.Equal(1, await sweeper.SweepAsync(Ct));
        await PoisonAsync();

        time.Now = queuedAt + TimeSpan.FromHours(23);
        Assert.Equal(0, await sweeper.SweepAsync(Ct));
        time.Now = queuedAt + TimeSpan.FromDays(1);
        Assert.Equal(1, await sweeper.SweepAsync(Ct));
        await RunJobsAsync();

        await AssertMadeAsync("reel", "Dune");
        time.Now += TimeSpan.FromDays(2);
        Assert.Equal(0, await sweeper.SweepAsync(Ct));
    }

    [Theory]
    [InlineData("2026-12-28T10:00:00.000Z")]
    [InlineData(null)]
    public async Task An_answer_of_an_earlier_release_without_an_item_is_repaired_by_the_sweep(string? storedAt)
    {
        await GuessAsync("reel", "Dune");
        await items.AddAsync("reel", new CaptureStep(PipelineSteps.Answers, "User", "1", StepStatus.Done, null, storedAt,
            JsonSerializer.SerializeToElement(new { answers = new[] { new { kind = "book", name = "Dune", url = Url("Dune"), answer = "yes" } } }), null), Ct);

        await AssertPendingAsync("reel", "Dune");
        Assert.Equal(1, await sweeper.SweepAsync(Ct));
        await RunJobsAsync();

        await AssertMadeAsync("reel", "Dune");
    }

    [Theory]
    [InlineData("off")]
    [InlineData("item-limit")]
    public async Task A_run_that_makes_no_item_ends_the_wait(string why)
    {
        found.Enabled = why != "off";
        found.MaxPerItem = why == "item-limit" ? 0 : 20;
        await GuessAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");

        await RunJobsAsync();

        await AssertOverAsync("reel", "Dune");
        time.Now += TimeSpan.FromHours(2);
        Assert.Equal(0, await sweeper.SweepAsync(Ct));
    }

    [Fact]
    public async Task An_item_that_the_user_deleted_is_not_waited_for_also_after_the_answer_again()
    {
        await GuessAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");
        await RunJobsAsync();
        await items.DeleteAsync(Scope, (await ThingAsync("reel", "Dune")).ItemId!, Ct);

        await AssertOverAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");
        await AssertOverAsync("reel", "Dune");
        await RunJobsAsync();
        await AssertOverAsync("reel", "Dune");
    }

    [Fact]
    public async Task A_no_after_a_yes_ends_the_wait()
    {
        await GuessAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune", ThingAnswer.No);

        var thing = await ThingAsync("reel", "Dune");

        Assert.Equal((ToolStatus.None, false), (thing.Status, thing.Pending));
    }

    [Fact]
    public async Task The_sweep_leaves_answers_alone_without_the_job_or_the_knowledge_lane()
    {
        await GuessAsync("reel", "Dune");
        await AnswerAsync("reel", "Dune");
        await PoisonAsync();
        time.Now += TimeSpan.FromHours(2);
        var research = new InMemoryResearchStore(time);

        Assert.Equal(0, await new Sweeper(items, research, queue, time, options, NullLogger<Sweeper>.Instance, queue, items).SweepAsync(Ct));
        Assert.Equal(0, await new Sweeper(items, research, queue, time, new WorkerOptions { Lanes = "default" }, NullLogger<Sweeper>.Instance, queue, items, [job]).SweepAsync(Ct));
        Assert.Equal(1, await sweeper.SweepAsync(Ct));
    }

    private sealed class FailingSteps(IStepStore inner) : IStepStore
    {
        public bool Fail { get; set; }

        public Task<IReadOnlyList<CaptureStep>> ListAsync(string itemId, CancellationToken cancellationToken) =>
            Fail ? throw new IOException("store down") : inner.ListAsync(itemId, cancellationToken);

        public Task<bool> AddAsync(string itemId, CaptureStep step, CancellationToken cancellationToken) => inner.AddAsync(itemId, step, cancellationToken);

        public Task<bool> AddIfCountAsync(string itemId, CaptureStep step, int count, CancellationToken cancellationToken) =>
            inner.AddIfCountAsync(itemId, step, count, cancellationToken);

        public Task<IReadOnlyList<string>> ListItemIdsAsync(string step, CancellationToken cancellationToken) => inner.ListItemIdsAsync(step, cancellationToken);

        public Task<IReadOnlyDictionary<string, CaptureStep>> LatestStepsAsync(IReadOnlyCollection<string> itemIds, string step, CancellationToken cancellationToken) =>
            inner.LatestStepsAsync(itemIds, step, cancellationToken);

        public Task<IReadOnlyDictionary<string, CaptureStep>> LatestProblemStepsAsync(IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken) =>
            inner.LatestProblemStepsAsync(itemIds, cancellationToken);
    }
}
