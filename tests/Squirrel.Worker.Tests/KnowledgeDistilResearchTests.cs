using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>A new link renews the running research of its topic (D809; docs/pipeline-contract.md "Renewal").</summary>
public class KnowledgeDistilResearchTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly KnowledgeOwner Me = new("github", "1");

    private readonly InMemoryCaptureStore items = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryResearchStore research = new(TimeProvider.System);
    private readonly InMemoryProcessingQueue queue = new(TimeProvider.System);
    private readonly FakeClaudeCli cli = new(() => new ClaudeCliResult(0, JsonSerializer.Serialize(new
    {
        type = "result",
        is_error = false,
        result = "",
        structured_output = new
        {
            topics = new[] { new { name = "laptops", fromNote = false } },
            entities = Array.Empty<object>(),
            tools = Array.Empty<object>(),
            claims = Array.Empty<object>(),
            questions = Array.Empty<string>(),
        },
    }), ""));
    private readonly Log log = new();

    public KnowledgeDistilResearchTests() => knowledge = new InMemoryKnowledgeStore(items);

    private async Task<Research> StartAsync(string topicName = "laptops")
    {
        var topic = (await knowledge.CreateTopicAsync(Me, topicName, "topic", "active", null, null, Ct))!;
        return (await research.StartAsync(Me, topic.Id, "Which laptop?", false, Ct))!;
    }

    private async Task<StepOutcome> DistilAsync(string id, IProcessingQueue? jobs = null)
    {
        var item = Items.New(id) with { Summary = "A summary." };
        await items.CreateIfAbsentAsync(item, Ct);
        var handler = new KnowledgeDistil(cli, knowledge, Me, new ClaudeOptions(), research, jobs ?? queue, log);
        return await handler.RunAsync(new PipelineContext(item) { Text = "Page." }, Ct);
    }

    private async Task<string> StatusAsync(Research started) => (await research.GetForWorkerAsync(started.Id, Ct))!.Status;

    [Fact]
    public async Task Items_that_join_a_topic_with_running_research_queue_one_job()
    {
        var started = await StartAsync();

        await DistilAsync("a");
        await DistilAsync("b");
        await DistilAsync("c");

        var message = Assert.Single(queue.Messages);
        Assert.Equal((started.Id, ProcessingReason.ResearchRun, JobKinds.ResearchRun, QueueLanes.Knowledge), (message.ItemId, message.Reason, message.Kind, message.Lane));
        Assert.NotNull(await research.BeginRunAsync(started.Id, Ct));
    }

    [Theory]
    [InlineData("laptops", true)]
    [InlineData("gardens", false)]
    public async Task No_job_for_stopped_research_or_research_of_another_topic(string researchTopic, bool stopped)
    {
        var started = await StartAsync(researchTopic);
        if (stopped)
        {
            await research.ChangeAsync(Me, started.Id, null, true, null, Ct);
        }

        await DistilAsync("a");

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task No_job_for_a_topic_without_research()
    {
        await DistilAsync("a");

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_queue_that_refuses_the_job_does_not_fail_the_step_and_the_next_link_asks_again()
    {
        var started = await StartAsync();

        var outcome = await DistilAsync("a", new BrokenQueue());

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Contains(started.Id, Assert.Single(log.Warnings));
        Assert.Equal(ResearchStatus.Failed, await StatusAsync(started));

        await DistilAsync("b");

        Assert.Equal(started.Id, Assert.Single(queue.Messages).ItemId);
        Assert.Equal(ResearchStatus.Pending, await StatusAsync(started));
    }

    private sealed class Log : ILogger<KnowledgeDistil>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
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
