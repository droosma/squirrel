using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The topic digest job and the digest button (D93): the run, the prompt, the counts and the worker rules.</summary>
public class TopicDigestTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly KnowledgeOwner Me = new("github", "1");

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue;
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryResearchStore research;
    private int builds;
    private Func<ClaudeCliResult> response;
    private readonly FakeClaudeCli cli;
    private readonly TopicDigestJob job;
    private readonly JobProcessor processor;

    public TopicDigestTests()
    {
        queue = new InMemoryProcessingQueue(time);
        knowledge = new InMemoryKnowledgeStore(store);
        research = new InMemoryResearchStore(time);
        response = () => Digest($"digest {++builds}");
        cli = new FakeClaudeCli(() => response());
        job = new TopicDigestJob(knowledge, cli, new OwnerPolicy(new ItemOwner(Me.Provider, Me.UserId)), new ClaudeOptions(), research);
        var runner = new PipelineRunner(new HandlerRegistry([]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        processor = new JobProcessor(queue, store, store, runner, new WorkerOptions(), time, NullLogger<JobProcessor>.Instance, [job]);
    }

    private static ClaudeCliResult Digest(string digest) => new(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = new { digest } }), "");

    private async Task<KnowledgeTopic> TopicAsync(string name = "Rust") => (await knowledge.CreateTopicAsync(Me, name, "topic", "active", "About Rust", null, Ct))!;

    private async Task AddItemAsync(string id, string summary, KnowledgeTopic? topic)
    {
        await store.CreateIfAbsentAsync(Items.New(id) with { Summary = summary }, Ct);
        await knowledge.AddClaimAsync(Me, id, "claim of " + id, null, null, Ct);
        if (topic is not null)
        {
            await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-topic", id, topic.Id, "model", id), Ct);
        }
    }

    [Fact]
    public async Task TopicDigest_a_run_of_another_user_digests_that_users_topics_only()
    {
        var other = new KnowledgeOwner("github", "2");
        await AddItemAsync("mine", "MINE-SUMMARY", await TopicAsync());
        await store.CreateIfAbsentAsync(Items.New("theirs") with { Summary = "THEIRS-SUMMARY", Owner = new ItemOwner("github", "2") }, Ct);
        var topic = (await knowledge.CreateTopicAsync(other, "Rust", "topic", "active", null, null, Ct))!;
        await knowledge.AddLinkAsync(other, new KnowledgeLink("item-topic", "theirs", topic.Id, "model", "theirs"), Ct);
        var (run, _) = await knowledge.RequestDigestRunAsync(other, Ct);

        await job.RunAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest), false, Ct);

        var finished = (await knowledge.GetDigestRunAsync(other, run.Id, Ct))!;
        Assert.Equal((DigestRunStatus.Done, 1, 0), (finished.Status, finished.TopicsUpdated, finished.Skipped));
        Assert.Contains("THEIRS-SUMMARY", Assert.Single(cli.Calls).Stdin);
        Assert.DoesNotContain("MINE-SUMMARY", cli.Calls[0].Stdin);
    }

    [Fact]
    public async Task TopicDigest_a_second_item_changes_the_digest_and_the_first_items_text_is_not_in_the_prompt()
    {
        var topic = await TopicAsync();
        await AddItemAsync("a", "ALPHA-SUMMARY", topic);
        var first = await job.RunAsync(Me, Ct);
        Assert.Equal((1, 1), (first.TopicsUpdated, first.ItemsFolded));
        Assert.Contains("ALPHA-SUMMARY", cli.Calls[0].Stdin);
        Assert.Contains("claim of a", cli.Calls[0].Stdin);
        Assert.Contains("About Rust", cli.Calls[0].Stdin);

        await AddItemAsync("b", "BETA-SUMMARY", topic);
        var second = await job.RunAsync(Me, Ct);

        Assert.Equal((1, 1), (second.TopicsUpdated, second.ItemsFolded));
        Assert.Contains("digest 1", cli.Calls[1].Stdin);
        Assert.Contains("BETA-SUMMARY", cli.Calls[1].Stdin);
        Assert.DoesNotContain("ALPHA-SUMMARY", cli.Calls[1].Stdin);
        var read = (await knowledge.GetTopicAsync(Me, topic.Id, Ct))!;
        Assert.Equal(("digest 2", 2, 2, "b"), (read.Digest, read.BuiltFromItemCount, read.DigestVersion, read.DigestLastItemId));
    }

    [Fact]
    public async Task TopicDigest_makes_no_call_for_a_topic_without_new_items_and_counts_items_without_topic_as_skipped()
    {
        var topic = await TopicAsync();
        await AddItemAsync("a", "s", topic);
        await AddItemAsync("c", "no topic yet", null);
        await job.RunAsync(Me, Ct);

        var again = await job.RunAsync(Me, Ct);

        Assert.Single(cli.Calls);
        Assert.Equal((0, 0, 1), (again.TopicsUpdated, again.ItemsFolded, again.Skipped));
    }

    [Fact]
    public async Task TopicDigest_cuts_a_long_digest_and_skips_archived_topics()
    {
        var topic = await TopicAsync();
        var archived = await TopicAsync("Old");
        await knowledge.SetTopicStateAsync(Me, archived.Id, "archived", Ct);
        await AddItemAsync("a", "s", topic);
        await AddItemAsync("b", "s", archived);
        response = () => Digest(new string('x', 3000));

        await job.RunAsync(Me, Ct);

        Assert.Single(cli.Calls);
        Assert.Equal(TopicDigestJob.MaxDigestChars, (await knowledge.GetTopicAsync(Me, topic.Id, Ct))!.Digest!.Length);
    }

    [Fact]
    public async Task TopicDigest_makes_no_call_for_a_topic_with_running_research_and_digests_it_after_a_stop()
    {
        var plain = await TopicAsync();
        var researched = await TopicAsync("Laptops");
        await AddItemAsync("a", "PLAIN-SUMMARY", plain);
        await AddItemAsync("b", "RESEARCHED-SUMMARY", researched);
        var started = (await research.StartAsync(Me, researched.Id, "Which laptop?", false, Ct))!;

        var result = await job.RunAsync(Me, Ct);

        Assert.Equal((1, 1), (result.TopicsUpdated, result.ItemsFolded));
        Assert.Contains("PLAIN-SUMMARY", Assert.Single(cli.Calls).Stdin);

        await research.ChangeAsync(Me, started.Id, null, true, null, Ct);
        await job.RunAsync(Me, Ct);

        Assert.Contains("RESEARCHED-SUMMARY", cli.Calls[^1].Stdin);
        Assert.Equal(2, cli.Calls.Count);
    }

    [Fact]
    public async Task TopicDigest_two_presses_while_queued_give_one_run_and_one_job_and_the_worker_finishes_it()
    {
        var topic = await TopicAsync();
        await AddItemAsync("a", "s", topic);
        await AddItemAsync("c", "no topic yet", null);
        var endpoints = new DigestEndpoints(knowledge, queue, AllowList.Parse("github:1"), NullLogger<DigestEndpoints>.Instance);
        var caller = new CallerIdentity("github", "1", null);

        var one = await endpoints.PostAsync(caller, Ct);
        var two = await endpoints.PostAsync(caller, Ct);

        Assert.Equal(202, one.StatusCode);
        Assert.Equal(((DigestRunView)one.Body!).RunId, ((DigestRunView)two.Body!).RunId);
        Assert.Equal([JobKinds.TopicDigest, JobKinds.DistilBackfill], queue.Messages.Select(m => m.Kind));
        Assert.All(queue.Messages, m => Assert.Equal(QueueLanes.Knowledge, m.Lane));

        Assert.True(await processor.ProcessNextAsync(Ct));

        var run = (await knowledge.GetDigestRunAsync(Me, ((DigestRunView)one.Body!).RunId, Ct))!;
        Assert.Equal((DigestRunStatus.Done, 1, 1, 1), (run.Status, run.TopicsUpdated, run.ItemsFolded, run.Skipped));
        Assert.Single(queue.Messages); // the backfill job is left
    }

    [Fact]
    public async Task TopicDigest_press_is_refused_for_a_caller_off_the_allow_list_and_a_new_run_starts_after_the_old_one_finished()
    {
        var endpoints = new DigestEndpoints(knowledge, queue, AllowList.Parse("github:1"), NullLogger<DigestEndpoints>.Instance);

        Assert.Equal(401, (await endpoints.PostAsync(null, Ct)).StatusCode);
        Assert.Equal(403, (await endpoints.PostAsync(new CallerIdentity("github", "2", null), Ct)).StatusCode);
        Assert.Empty(queue.Messages);

        var first = (DigestRunView)(await endpoints.PostAsync(new CallerIdentity("github", "1", null), Ct)).Body!;
        await knowledge.FinishDigestRunAsync(Me, first.RunId, DigestRunStatus.Done, 0, 0, 0, Ct);
        var next = (DigestRunView)(await endpoints.PostAsync(new CallerIdentity("github", "1", null), Ct)).Body!;

        Assert.NotEqual(first.RunId, next.RunId);
    }

    [Fact]
    public async Task TopicDigest_a_usage_limit_releases_the_job_and_leaves_the_run_running()
    {
        var topic = await TopicAsync();
        await AddItemAsync("a", "s", topic);
        var (run, _) = await knowledge.RequestDigestRunAsync(Me, Ct);
        await queue.EnqueueAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest, Lane: QueueLanes.Knowledge), Ct);
        response = () => new ClaudeCliResult(1, JsonSerializer.Serialize(new { type = "result", is_error = true, api_error_status = 429, result = "You have hit your limit" }), "");

        Assert.True(await processor.ProcessNextAsync(Ct));

        Assert.Equal(DigestRunStatus.Running, (await knowledge.GetDigestRunAsync(Me, run.Id, Ct))!.Status);
        Assert.Single(queue.Messages);
        Assert.False(await processor.ProcessNextAsync(Ct)); // invisible for QuotaDelay
        time.Advance(new WorkerOptions().QuotaDelay + TimeSpan.FromSeconds(1));
        response = () => Digest("later");
        Assert.True(await processor.ProcessNextAsync(Ct));
        Assert.Equal(DigestRunStatus.Done, (await knowledge.GetDigestRunAsync(Me, run.Id, Ct))!.Status);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task TopicDigest_the_run_fails_when_the_last_attempt_fails()
    {
        var topic = await TopicAsync();
        await AddItemAsync("a", "s", topic);
        var (run, _) = await knowledge.RequestDigestRunAsync(Me, Ct);
        response = () => new ClaudeCliResult(1, "boom", "");

        await Assert.ThrowsAsync<InvalidOperationException>(() => job.RunAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest), true, Ct));

        Assert.Equal(DigestRunStatus.Failed, (await knowledge.GetDigestRunAsync(Me, run.Id, Ct))!.Status);
    }

    [Fact]
    public async Task TopicDigest_a_failing_job_is_retried_and_poisoned_after_the_attempts()
    {
        var topic = await TopicAsync();
        await AddItemAsync("a", "s", topic);
        var (run, _) = await knowledge.RequestDigestRunAsync(Me, Ct);
        await queue.EnqueueAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest, Lane: QueueLanes.Knowledge), Ct);
        response = () => new ClaudeCliResult(1, "boom", "");
        var options = new WorkerOptions { MaxAttempts = 2 };
        var runner = new PipelineRunner(new HandlerRegistry([]), store, store, store, time, NullLogger<PipelineRunner>.Instance);
        var strict = new JobProcessor(queue, store, store, runner, options, time, NullLogger<JobProcessor>.Instance, [job]);

        await strict.ProcessNextAsync(Ct);
        Assert.Single(queue.Messages);
        time.Advance(options.RetryMaxDelay);
        await strict.ProcessNextAsync(Ct);

        Assert.Empty(queue.Messages);
        Assert.Single(queue.PoisonMessages);
        Assert.Equal(DigestRunStatus.Failed, (await knowledge.GetDigestRunAsync(Me, run.Id, Ct))!.Status);
    }

    [Fact]
    public async Task TopicDigest_a_job_for_an_unknown_run_is_completed()
    {
        await queue.EnqueueAsync(new ProcessingMessage("nope", ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest, Lane: QueueLanes.Knowledge), Ct);

        Assert.True(await processor.ProcessNextAsync(Ct));

        Assert.Empty(queue.Messages);
        Assert.Empty(cli.Calls);
    }
}
