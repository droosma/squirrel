using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>One table of addresses for each step that reads repository addresses (docs/pipeline-contract.md "Repository addresses").</summary>
public class RepositoryAddressTests
{
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>The address, the repository it names, and whether it is the address of that repository itself.</summary>
    public static TheoryData<string, string?, bool> Addresses => new()
    {
        { "https://github.com/acme/widget", "acme/widget", true },
        { "github.com/acme/widget", "acme/widget", true },
        { "http://www.GitHub.com/acme/widget/", "acme/widget", true },
        { "https://github.com/acme/widget.git", "acme/widget", true },
        { "github.com/acme/widget?tab=readme", "acme/widget", true },
        { "https://github.com/acme/widget/tree/main", "acme/widget", false },
        { "https://github.com/acme/widget/issues/1", "acme/widget", false },
        { "https://notgithub.com/acme/widget", null, false },
        { "notgithub.com/acme/widget", null, false },
        { "https://gist.github.com/acme/widget", null, false },
        { "https://example.com/github.com/acme/widget", null, false },
        { "https://github.com/acme/wid…", null, false },
        { "github.com/acme/wid...", null, false },
        { "https://github.com/topics/widget", null, false },
        { "github.com/features/actions", null, false },
        { "https://github.com/acme", null, false },
    };

    private sealed class RecordingGitHub : IGitHubClient
    {
        public List<string> Asked { get; } = [];

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken)
        {
            Asked.Add($"{owner}/{name}");
            return Task.FromResult<GitHubRepo?>(new GitHubRepo($"{owner}/{name}", $"https://github.com/{owner}/{name}"));
        }

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GitHubRepo>>([]);
    }

    private static CaptureItem Reel() => Items.New("a") with { SourceType = "instagram" };

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task GitHubLinks_reads_the_table(string address, string? repository, bool root)
    {
        var github = new RecordingGitHub();

        await new GitHubLinks(github).RunAsync(new PipelineContext(Reel()) { Text = $"see {address} now" }, Ct);

        Assert.Equal(Expected(repository, root, deep: true), github.Asked);
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task ToolRepos_reads_the_table(string address, string? repository, bool root)
    {
        var github = new RecordingGitHub();

        await RunToolReposAsync(github, $"widget: {address} now");

        Assert.Equal(Expected(repository, root, deep: true), github.Asked);
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task EntityConfirm_reads_the_table(string address, string? repository, bool root)
    {
        var items = new InMemoryCaptureStore();
        var knowledge = new InMemoryKnowledgeStore(items);
        var item = Reel() with { Links = [new ItemLink(address, LinkStatus.Confirmed, "acme/widget")] };
        await items.CreateIfAbsentAsync(item, Ct);
        var entity = await knowledge.UpsertEntityAsync(Me, "project", "widget", [], Ct);
        await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-entity", item.Id, entity.Id, "model", item.Id), Ct);
        var github = new RecordingGitHub();

        await new EntityConfirm(knowledge, [], github, new ConfirmOptions(Me)).RunAsync(new PipelineContext(item), Ct);

        Assert.Equal(Expected(repository, root, deep: true), github.Asked);
    }

    [Theory]
    [MemberData(nameof(Addresses))]
    public async Task FoundItems_reads_the_table(string address, string? repository, bool root)
    {
        var items = new InMemoryCaptureStore();
        var step = new FoundItems(items, items, items, new InMemoryProcessingQueue(TimeProvider.System), new InMemoryKnowledgeStore(items), Me,
            new FoundOptions(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FoundItems>.Instance);
        var item = Reel();
        await items.CreateIfAbsentAsync(item, Ct);

        var outcome = await step.RunAsync(new PipelineContext(item) { Text = $"see {address} now" }, Ct);

        Assert.Equal(
            Expected(repository, root, deep: false).Select(r => $"https://github.com/{r}"),
            outcome.Result!["found"]!.AsArray().Select(f => f!["url"]!.GetValue<string>()));
    }

    /// <summary>A page inside a repository names it for a step that asks GitHub, not for one that makes an item of the address.</summary>
    private static List<string> Expected(string? repository, bool root, bool deep) => repository is null || !(root || deep) ? [] : [repository];

    [Theory]
    [InlineData("“github.com/acme/widget”")]
    [InlineData("github.com/acme/widget🔥")]
    [InlineData("github.com/acme/widget—try it")]
    [InlineData("github.com/acme/widget’s docs")]
    [InlineData("github.com/acme/widget, and more.")]
    [InlineData("github.com/acme/widget。")]
    [InlineData("github.com/acme/widgetをチェック")]
    [InlineData("*github.com/acme/widget*.")]
    [InlineData("github.com/acme/widget!.")]
    public void The_text_around_a_URL_is_not_part_of_it(string text) =>
        Assert.Equal(["widget"], PageAddress.Repositories(text).Select(r => r.Name));

    [Theory]
    [InlineData("github.com/acme/wid...")]
    [InlineData("github.com/acme/wid...!.")]
    [InlineData("github.com/acme/wid….")]
    [InlineData("github.com/acme/wid…を")]
    public void A_cut_URL_names_no_repository(string text) => Assert.Empty(PageAddress.Repositories(text));

    [Theory]
    [InlineData("widget: github.com/acme/wid… docs: github.com/acme/docs")]
    [InlineData("widget: github.com/topics/cli docs: github.com/acme/docs")]
    [InlineData("see github.com/topics/widget and github.com/acme/docs")]
    public async Task ToolRepos_does_not_take_a_URL_beside_another_GitHub_URL(string text)
    {
        var github = new RecordingGitHub();

        await RunToolReposAsync(github, text);

        Assert.Empty(github.Asked);
    }

    private static async Task RunToolReposAsync(RecordingGitHub github, string text)
    {
        var items = new InMemoryCaptureStore();
        var cli = new FakeClaudeCli(() => throw new InvalidOperationException("No call expected."));
        var step = new ToolRepos(cli, github, new RepoCandidates(github), new InMemoryKnowledgeStore(items), Me, new ClaudeOptions());
        var context = new PipelineContext(Reel()) { Text = text };
        context.Set(Artifacts.Tools, """[{"name":"widget","entityId":"e1","hint":null}]""");

        await step.RunAsync(context, Ct);
    }

    [Fact]
    public void Two_URLs_with_only_a_comma_between_them_are_both_read() =>
        Assert.Equal(["one", "two"], PageAddress.Repositories("github.com/a/one,github.com/a/two").Select(r => r.Name));
}
