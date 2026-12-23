using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class RepoCandidatesTests
{
    private sealed class StubGitHub(IReadOnlyList<GitHubRepo>? byName = null, IReadOnlyList<GitHubRepo>? byWords = null, bool down = false) : IGitHubClient
    {
        public List<string> Queries { get; } = [];

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            var repos = query.EndsWith(" in:name", StringComparison.Ordinal) ? byName : byWords;
            return down ? throw new GitHubUnavailableException("rate limited") : Task.FromResult<IReadOnlyList<GitHubRepo>>((repos ?? []).Take(max).ToList());
        }
    }

    private static GitHubRepo Repo(string fullName, string? description = null) => new(fullName, $"https://github.com/{fullName}", 0, description);

    private static List<GitHubRepo> Repos(string owner, int count) => Enumerable.Range(1, count).Select(i => Repo($"{owner}/r{i}")).ToList();

    private static Task<IReadOnlyList<GitHubRepo>> Find(StubGitHub github, string name) => new RepoCandidates(github).FindAsync(name, CancellationToken.None);

    [Fact]
    public async Task It_searches_the_dashed_name_and_the_words_and_keeps_the_first_search_first()
    {
        var github = new StubGitHub([Repo("someone/google-workspace-cli")], [Repo("googleworkspace/cli")]);

        var found = await Find(github, "Google Workspace CLI");

        Assert.Equal(["google-workspace-cli in:name", "google workspace cli in:name,description"], github.Queries);
        Assert.Equal(["someone/google-workspace-cli", "googleworkspace/cli"], found.Select(r => r.FullName));
    }

    [Fact]
    public async Task A_repository_of_both_searches_is_listed_once()
    {
        var found = await Find(new StubGitHub([Repo("a/tool")], [Repo("A/Tool"), Repo("b/tool")]), "tool");

        Assert.Equal(["a/tool", "b/tool"], found.Select(r => r.FullName));
    }

    [Theory]
    [InlineData(8, 8, 4, 4)]
    [InlineData(8, 1, 7, 1)]
    [InlineData(8, 0, 8, 0)]
    [InlineData(2, 8, 2, 6)]
    public async Task At_most_eight_candidates_and_the_second_search_keeps_places(int byName, int byWords, int fromName, int fromWords)
    {
        var found = await Find(new StubGitHub(Repos("n", byName), Repos("w", byWords)), "tool");

        Assert.Equal(Repos("n", fromName).Concat(Repos("w", fromWords)), found);
    }

    [Theory]
    [InlineData("x user:evil", "x-user-evil", "x user evil")]
    [InlineData("a:b", "a-b", "a b")]
    [InlineData("-user:x NOT y", "user-x-not-y", "user x not y")]
    [InlineData("\"a\"\norg:b --", "a-org-b", "a org b")]
    public async Task A_tool_name_cannot_add_a_qualifier(string name, string dashed, string words)
    {
        var github = new StubGitHub();

        await Find(github, name);

        Assert.Equal([$"{dashed} in:name", $"{words} in:name,description"], github.Queries);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(":/.!")]
    [InlineData("- --")]
    public async Task A_name_with_nothing_left_makes_no_request(string name)
    {
        var github = new StubGitHub([Repo("a/b")], [Repo("c/d")]);

        Assert.Empty(await Find(github, name));
        Assert.Empty(github.Queries);
    }

    [Fact]
    public async Task The_description_is_cut_to_200_characters()
    {
        var emoji = new string('x', 199) + "😀";
        var found = await Find(new StubGitHub([Repo("a/long", new string('d', 201)), Repo("a/emoji", emoji), Repo("a/none")]), "a");

        Assert.Equal([new string('d', 200), new string('x', 199), null], found.Select(r => r.Description));
    }

    [Fact]
    public async Task GitHub_unavailable_is_passed_to_the_caller()
    {
        await Assert.ThrowsAsync<GitHubUnavailableException>(() => Find(new StubGitHub(down: true), "tool"));
    }
}
