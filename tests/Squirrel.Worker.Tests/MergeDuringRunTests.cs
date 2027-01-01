using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>A step that runs for an item at the moment its owner is merged into another user writes for that one.</summary>
public sealed class MergeDuringRunTests : IAsyncDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ItemOwner From = new("github", "1");
    private static readonly ItemOwner Into = new("github", "2");
    private static readonly KnowledgeOwner Old = new("github", "1");
    private static readonly KnowledgeOwner New = new("github", "2");

    private readonly ServiceProvider provider;
    private readonly ICaptureStore items;
    private readonly IKnowledgeStore knowledge;

    public MergeDuringRunTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory" }).Build();
        var services = new ServiceCollection();
        services.AddSquirrelStorage(config);
        provider = services.BuildServiceProvider();
        items = provider.GetRequiredService<ICaptureStore>();
        knowledge = provider.GetRequiredService<IKnowledgeStore>();
    }

    public ValueTask DisposeAsync() => provider.DisposeAsync();

    private void Merge() => provider.GetRequiredService<IUserDataStore>().MergeAsync(From, Into, Ct).GetAwaiter().GetResult();

    /// <summary>The instance owner of a worker that has not read it again since the merge.</summary>
    private FallbackOwner Fallback() => new(new OwnerPolicy(From), (IUserLogins)provider.GetRequiredService<IUserStore>());

    /// <summary>The item as the step read it, before the merge. Without an owner it is one of the instance owner.</summary>
    private async Task<CaptureItem> SaveAsync(bool unowned = false)
    {
        foreach (var user in new[] { From, Into })
        {
            await provider.GetRequiredService<IUserStore>().AddAsync(
                new AppUser(user.Provider, user.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UtcNow), Ct);
        }

        var item = Items.New("a", url: "https://www.instagram.com/reel/abc/") with { Summary = "A summary.", Owner = unowned ? null : From };
        await items.CreateIfAbsentAsync(item, Ct);
        return item;
    }

    private Task StoreStepAsync(string step, object result) => provider.GetRequiredService<IStepStore>().AddAsync("a",
        new CaptureStep(step, step, "1", StepStatus.Done, null, null, JsonSerializer.SerializeToElement(result), null, "run-" + step), Ct);

    private static ClaudeCliResult Answer(object output) => new(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = output }), "");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Distil_writes_for_the_user_that_the_item_went_to(bool unowned)
    {
        var item = await SaveAsync(unowned);
        var topic = (await knowledge.CreateTopicAsync(Old, "rust", "topic", "active", null, null, Ct))!;
        var mine = (await knowledge.CreateTopicAsync(New, "Rust", "topic", "active", null, null, Ct))!;
        var cli = new FakeClaudeCli(() =>
        {
            Merge();
            return Answer(new
            {
                topics = new[] { new { name = "rust", fromNote = false } },
                entities = new[] { new { name = "Ada", type = "person" } },
                claims = new[] { new { text = "Ada wrote it.", quote = "", entity = "Ada" } },
                questions = Array.Empty<string>(),
            });
        });
        var step = new KnowledgeDistil(cli, knowledge, Fallback(), new ClaudeOptions(), provider.GetRequiredService<IResearchStore>(),
            provider.GetRequiredService<IProcessingQueue>(), NullLogger<KnowledgeDistil>.Instance);

        var outcome = await step.RunAsync(new PipelineContext(item) { Text = "Page." }, Ct);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Null(await knowledge.GetTopicAsync(Old, topic.Id, Ct));
        Assert.Empty(await knowledge.ListTopicsAsync(Old, null, Ct));
        Assert.Contains((await knowledge.NeighboursAsync(New, KnowledgeModel.Item, "a", 1, Ct)).Select(n => n.Id), id => id == mine.Id);
        Assert.Single(await knowledge.ListClaimsAsync(New, "a", Ct));
        Assert.Single(await knowledge.FindEntityCandidatesAsync(New, "Ada", 5, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Found_items_and_their_edges_are_of_the_user_that_the_source_went_to(bool unowned)
    {
        var item = await SaveAsync(unowned);
        var captures = (InMemoryCaptureStore)items;
        await StoreStepAsync(PipelineSteps.Repos, new { tools = new[] { new { name = "alpha", status = "none" } } });
        await StoreStepAsync(PipelineSteps.Summarise, new { });
        Merge();
        var step = new FoundItems(items, captures, captures, provider.GetRequiredService<IProcessingQueue>(), knowledge, Fallback(), new FoundOptions(),
            TimeProvider.System, NullLogger<FoundItems>.Instance, TestKinds.All);

        await step.RunAsync(new PipelineContext(item) { Text = "https://github.com/RinDig/icm-architect" }, Ct);

        var edge = Assert.Single(await knowledge.ListItemEdgesAsync(New, ["a"], Ct));
        Assert.Equal(Into, (await items.GetAsync(edge.ToId, Ct))!.Owner);
        Assert.Equal(["alpha"], (await items.GetAsync("a", Ct))!.Tags);
    }

    [Fact]
    public async Task The_tags_are_applied_when_the_merge_comes_right_before_the_update()
    {
        var item = await SaveAsync();
        var captures = (InMemoryCaptureStore)items;
        await StoreStepAsync(PipelineSteps.Repos, new { tools = new[] { new { name = "alpha", status = "none" } } });
        await StoreStepAsync(PipelineSteps.Summarise, new { });
        var merging = MergeBeforeUpdate.Wrap(items, Merge);
        var step = new FoundItems(merging, captures, captures, provider.GetRequiredService<IProcessingQueue>(), knowledge, Old, new FoundOptions(),
            TimeProvider.System, NullLogger<FoundItems>.Instance, TestKinds.All);

        var outcome = await step.RunAsync(new PipelineContext(item) { Text = "A reel." }, Ct);

        var stored = (await items.GetAsync("a", Ct))!;
        Assert.Equal(Into, stored.Owner);
        Assert.Equal(["alpha"], stored.Tags);
        Assert.True((bool)outcome.Result!["tagsApplied"]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_repository_of_a_tool_is_set_for_the_user_that_the_item_went_to(bool unowned)
    {
        var item = await SaveAsync(unowned);
        var entity = await knowledge.UpsertEntityAsync(Old, "project", "alpha", [], Ct);
        Assert.True(await knowledge.AddLinkAsync(Old, new KnowledgeLink("item-entity", "a", entity.Id, "model", "a"), Ct));
        var content = provider.GetRequiredService<IContentStore>();
        await content.SaveAsync("a", Artifacts.Text, "alpha", Ct);
        var github = new OneRepository(new GitHubRepo("acme/alpha", "https://github.com/acme/alpha", 1, null));
        var cli = new QueueClaude(
            () => Answer(new { things = new[] { new { kind = "tool", name = "alpha", maker = "", said = "", rating = "", seen = new[] { "caption" } } } }),
            () =>
            {
                Merge();
                return Answer(new { choices = new[] { new { id = 0, candidate = "https://github.com/acme/alpha", confidence = 0.9 } } });
            });
        var step = new ThingsStep(cli, [new CaptionReader(content)], ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]), [new GitHubFinder(github)], knowledge,
            provider.GetRequiredService<IStepStore>(), content, Fallback(), new ClaudeOptions(), TimeProvider.System);

        await step.RunAsync(new PipelineContext(item) { Text = "alpha" }, Ct);

        Assert.Equal("https://github.com/acme/alpha", (await knowledge.GetEntityAsync(New, entity.Id, Ct))!.Url);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_check_of_an_entity_is_stored_for_the_user_that_the_item_went_to(bool unowned)
    {
        var item = await SaveAsync(unowned);
        var entity = await knowledge.UpsertEntityAsync(Old, "skill", "Pairing", [], Ct);
        Assert.True(await knowledge.AddLinkAsync(Old, new KnowledgeLink("item-entity", "a", entity.Id, "model", "a"), Ct));
        // The merge comes after the step read the graph and before it writes.
        var merging = MergeAfterRead.Wrap(knowledge, Merge);

        await new EntityConfirm(merging, new OneRepository(null), new ConfirmOptions(Fallback())).RunAsync(new PipelineContext(item), Ct);

        Assert.Equal(EntityStatus.Unverified, (await knowledge.GetEntityAsync(New, entity.Id, Ct))!.Status);
    }

    [Fact]
    public async Task The_check_goes_to_the_entity_that_stays_when_both_users_have_one()
    {
        var item = await SaveAsync();
        var entity = await knowledge.UpsertEntityAsync(Old, "skill", "Pairing", [], Ct);
        var mine = await knowledge.UpsertEntityAsync(New, "skill", "pairing", [], Ct);
        Assert.True(await knowledge.AddLinkAsync(Old, new KnowledgeLink("item-entity", "a", entity.Id, "model", "a"), Ct));
        var merging = MergeAfterRead.Wrap(knowledge, Merge);

        var outcome = await new EntityConfirm(merging, new OneRepository(null), new ConfirmOptions(Old)).RunAsync(new PipelineContext(item), Ct);

        Assert.Equal(EntityStatus.Unverified, (await knowledge.GetEntityAsync(New, mine.Id, Ct))!.Status);
        Assert.Single(outcome.Result!["entities"]!.AsArray());
    }

    [Fact]
    public async Task A_check_that_is_not_stored_is_not_in_the_result()
    {
        var item = await SaveAsync();
        var entity = await knowledge.UpsertEntityAsync(Old, "skill", "Pairing", [], Ct);
        Assert.True(await knowledge.AddLinkAsync(Old, new KnowledgeLink("item-entity", "a", entity.Id, "model", "a"), Ct));
        var deleting = MergeAfterRead.Wrap(knowledge,
            () => provider.GetRequiredService<IUserDataStore>().DeleteAllAsync(From, Ct).GetAwaiter().GetResult());

        var outcome = await new EntityConfirm(deleting, new OneRepository(null), new ConfirmOptions(Old)).RunAsync(new PipelineContext(item), Ct);

        Assert.Empty(outcome.Result!["entities"]!.AsArray());
    }

    [Fact]
    public async Task A_digest_run_that_a_merge_ends_writes_no_digest_and_asks_no_more()
    {
        var (first, second) = ((await knowledge.CreateTopicAsync(Old, "rust", "topic", "active", null, null, Ct))!,
            (await knowledge.CreateTopicAsync(Old, "go", "topic", "active", null, null, Ct))!);
        await SaveAsync();
        foreach (var topic in new[] { first, second })
        {
            Assert.True(await knowledge.AddLinkAsync(Old, new KnowledgeLink("item-topic", "a", topic.Id, "model", "a"), Ct));
        }

        var mine = (await knowledge.CreateTopicAsync(New, "Rust", "topic", "active", null, null, Ct))!;
        var (run, _) = await knowledge.RequestDigestRunAsync(Old, Ct);
        var cli = new FakeClaudeCli(() =>
        {
            Merge();
            return Answer(new { digest = "Of the old user." });
        });
        var job = new TopicDigestJob(knowledge, cli, new OwnerPolicy(From), new ClaudeOptions(), provider.GetRequiredService<IResearchStore>());

        await job.RunAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest), false, Ct);

        Assert.Single(cli.Calls);
        Assert.Null((await knowledge.GetTopicAsync(New, mine.Id, Ct))!.Digest);
        Assert.Equal(DigestRunStatus.Failed, (await knowledge.GetDigestRunAsync(New, run.Id, Ct))!.Status);
    }

    private sealed class OneRepository(GitHubRepo? repo) : IGitHubClient
    {
        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken) => Task.FromResult(repo);

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GitHubRepo>>(repo is null ? [] : [repo]);
    }

    /// <summary>Calls <c>merge</c> before the first update of an item.</summary>
    public class MergeBeforeUpdate : System.Reflection.DispatchProxy
    {
        private ICaptureStore inner = null!;
        private Action? merge;

        public static ICaptureStore Wrap(ICaptureStore inner, Action merge)
        {
            var proxy = Create<ICaptureStore, MergeBeforeUpdate>();
            var self = (MergeBeforeUpdate)(object)proxy;
            (self.inner, self.merge) = (inner, merge);
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(ICaptureStore.UpdateAsync) && Interlocked.Exchange(ref merge, null) is { } run)
            {
                run();
            }

            return targetMethod.Invoke(inner, args);
        }
    }

    /// <summary>Calls <c>merge</c> after the first entity that is read.</summary>
    public class MergeAfterRead : System.Reflection.DispatchProxy
    {
        private IKnowledgeStore inner = null!;
        private Action? merge;

        public static IKnowledgeStore Wrap(IKnowledgeStore inner, Action merge)
        {
            var proxy = Create<IKnowledgeStore, MergeAfterRead>();
            var self = (MergeAfterRead)(object)proxy;
            (self.inner, self.merge) = (inner, merge);
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(inner, args);
            if (targetMethod.Name == nameof(IKnowledgeStore.GetEntitiesAsync) && Interlocked.Exchange(ref merge, null) is { } run)
            {
                run();
            }

            return result;
        }
    }
}
