using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class EntityConfirmTests
{
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly InMemoryCaptureStore items = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly ConfirmOptions options = new(Me);

    public EntityConfirmTests() => knowledge = new InMemoryKnowledgeStore(items);

    private sealed class StubGitHub(GitHubRepo? repo, bool down = false) : IGitHubClient
    {
        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public int Calls;

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken)
        {
            Calls++;
            return down ? throw new GitHubUnavailableException("rate limited") : Task.FromResult(repo);
        }

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private async Task<(StepOutcome Outcome, KnowledgeEntity Entity, CaptureItem Item)> RunAsync(
        string type, string name, IGitHubClient? github = null, IReadOnlyList<ItemLink>? links = null, string? entityUrl = null)
    {
        var item = Items.New("a") with { Links = links };
        await items.CreateIfAbsentAsync(item, Ct);
        var entity = await knowledge.UpsertEntityAsync(Me, type, name, [], Ct);
        await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-entity", item.Id, entity.Id, "model", item.Id), Ct);
        var step = new EntityConfirm(knowledge, github ?? new StubGitHub(null), options);
        var outcome = await step.RunAsync(new PipelineContext(item), Ct);
        return (outcome, (await knowledge.GetEntityAsync(Me, entity.Id, Ct))!, item);
    }

    [Theory]
    [InlineData("2")]
    [InlineData(null)]
    public async Task Only_the_entities_of_the_item_owner_are_read_and_updated(string? userId)
    {
        var them = new KnowledgeOwner("github", "2");
        var item = Items.New("a") with { Owner = userId is null ? null : new ItemOwner("github", userId) };
        await items.CreateIfAbsentAsync(item, Ct);
        var owner = userId is null ? Me : them;
        var other = userId is null ? them : Me;
        async Task<KnowledgeEntity> LinkedAsync(KnowledgeOwner graph, string name)
        {
            var entity = await knowledge.UpsertEntityAsync(graph, "skill", name, [], Ct);
            await knowledge.AddLinkAsync(graph, new KnowledgeLink("item-entity", item.Id, entity.Id, "model", item.Id), Ct);
            return entity;
        }

        var theirs = await LinkedAsync(owner, "Pairing");
        var foreign = await LinkedAsync(other, "Mobbing");
        var step = new EntityConfirm(knowledge, new StubGitHub(null), options);

        var outcome = await step.RunAsync(new PipelineContext(item), Ct);

        Assert.Equal("Pairing", Assert.Single(outcome.Result!["entities"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Equal("unverified", (await knowledge.GetEntityAsync(owner, theirs.Id, Ct))!.Status);
        Assert.Null((await knowledge.GetEntityAsync(other, foreign.Id, Ct))!.Status);
    }

    [Fact]
    public async Task A_book_is_not_looked_up()
    {
        var (outcome, entity, _) = await RunAsync("book", "Clean Code by Robert C. Martin");

        Assert.Empty(outcome.Result!["entities"]!.AsArray());
        Assert.Equal((null, null, null), (entity.Status, entity.Url, entity.CheckedAt));
    }

    [Fact]
    public async Task A_skill_is_unverified_and_makes_no_request()
    {
        var (outcome, entity, _) = await RunAsync("skill", "Event storming");

        Assert.Equal(("unverified", null), (entity.Status, entity.Url));
        Assert.Null(outcome.Result!["error"]);
    }

    [Fact]
    public async Task A_project_with_a_confirmed_github_link_is_checked_with_the_github_api()
    {
        var github = new StubGitHub(new GitHubRepo("acme/widget", "https://github.com/acme/widget"));
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var (_, entity, _) = await RunAsync("project", "Widget", github, [link]);

        Assert.Equal(1, github.Calls);
        Assert.Equal(("confirmed", "https://github.com/acme/widget"), (entity.Status, entity.Url));
    }

    [Fact]
    public async Task An_unknown_github_repo_is_unconfirmed()
    {
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var none = new StubGitHub(null);
        var (_, gone, _) = await RunAsync("project", "Widget", none, [link]);
        Assert.Equal(("unconfirmed", null), (gone.Status, gone.Url));
    }

    [Fact]
    public async Task A_project_without_a_github_url_is_not_touched()
    {
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var github = new StubGitHub(null);
        var (_, plain, _) = await RunAsync("project", "Gadget", github, [link]);

        Assert.Equal(0, github.Calls);
        Assert.Null(plain.Status);
    }

    [Fact]
    public async Task A_github_outage_is_a_done_step_with_error()
    {
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var (outcome, entity, _) = await RunAsync("project", "Widget", new StubGitHub(null, down: true), [link]);

        Assert.Equal("rate limited", outcome.Result!["error"]!.GetValue<string>());
        Assert.Null(entity.Status);
    }

    [Fact]
    public async Task An_error_keeps_the_entities_checked_before_it()
    {
        var item = Items.New("a");
        await items.CreateIfAbsentAsync(item, Ct);
        foreach (var (type, name) in new[] { ("skill", "Alpha"), ("project", "Beta") })
        {
            var e = await knowledge.UpsertEntityAsync(Me, type, name, [], Ct);
            await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-entity", item.Id, e.Id, "model", item.Id), Ct);
        }

        var links = new[] { new ItemLink("https://github.com/acme/beta", LinkStatus.Confirmed, "acme/beta") };
        var outcome = await new EntityConfirm(knowledge, new StubGitHub(null, down: true), options).RunAsync(new PipelineContext(item with { Links = links }), Ct);

        Assert.NotNull(outcome.Result!["error"]);
        Assert.Single(outcome.Result["entities"]!.AsArray());
        var skill = (await knowledge.FindEntityCandidatesAsync(Me, "Alpha", 1, Ct))[0];
        Assert.Equal("unverified", skill.Status);
    }

    [Fact]
    public void The_step_is_optional_and_comes_after_distil()
    {
        Assert.Equal([PipelineSteps.Distil, PipelineSteps.Things, PipelineSteps.Confirm, PipelineSteps.Articles, PipelineSteps.Found, PipelineSteps.Learnings, PipelineSteps.Extracts], PipelineSteps.InOrder.TakeLast(7));
        var registry = new HandlerRegistry([]);
        Assert.DoesNotContain(registry.Plan(Items.New("a")), p => p.Step == PipelineSteps.Confirm);
    }
}
