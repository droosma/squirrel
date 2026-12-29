using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class GitHubFinderTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed class StubGitHub : IGitHubClient
    {
        public Func<string, IReadOnlyList<GitHubRepo>> Search { get; init; } = _ => [];

        public Func<string, string?> Readme { get; init; } = _ => null;

        public List<GitHubRepo> Repos { get; } = [];

        public List<string> Lookups { get; } = [];

        public List<string> Searches { get; } = [];

        public List<string> Readmes { get; } = [];

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken)
        {
            Lookups.Add($"{owner}/{name}");
            return Task.FromResult(Repos.FirstOrDefault(r => r.FullName == $"{owner}/{name}"));
        }

        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken)
        {
            Readmes.Add($"{owner}/{repo}");
            return Task.FromResult(Readme($"{owner}/{repo}"));
        }

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken)
        {
            Searches.Add(query);
            return Task.FromResult<IReadOnlyList<GitHubRepo>>(Search(query).Take(max).ToList());
        }
    }

    private static GitHubRepo Repo(string fullName, int stars = 1, string? description = null) =>
        new(fullName, $"https://github.com/{fullName}", stars, description);

    private static ThingToFind Tool(string name, string? maker = null, string text = "") =>
        new("tool", name, maker, null, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => new NamedAddress("https://x.example/", l)).ToList());

    private static Task<FinderResult> FindAsync(IGitHubClient github, params ThingToFind[] things) => new GitHubFinder(github).CandidatesAsync(things, Ct);

    [Fact]
    public async Task It_searches_the_maker_the_name_the_readme_and_the_words()
    {
        var github = new StubGitHub();

        var result = await FindAsync(github, Tool("AI Studio", "Scroll Tide"));

        Assert.Equal(
        [
            "ai studio scroll tide in:name,description,readme",
            "ai-studio in:name",
            "\"ai studio\" in:readme,description stars:>200",
            "ai studio in:name,description",
        ], github.Searches);
        Assert.Equal(("none", false), (result.Answers[0].Status, result.Answers[0].Failed));
    }

    [Theory]
    [InlineData("x user:evil", "x-user-evil")]
    [InlineData("-user:x NOT y", "user-x-not-y")]
    [InlineData("\"a\"\norg:b --", "a-org-b")]
    public async Task A_name_cannot_add_a_qualifier(string name, string dashed)
    {
        var github = new StubGitHub();

        await FindAsync(github, Tool(name, "me in:name"));

        var words = dashed.Replace('-', ' ');
        Assert.Equal($"{words} me in name in:name,description,readme", github.Searches[0]);
        Assert.Equal($"{dashed} in:name", github.Searches[1]);
    }

    [Fact]
    public async Task A_name_with_nothing_left_makes_no_request()
    {
        var github = new StubGitHub();

        var result = await FindAsync(github, Tool(":/.! - --"));

        Assert.Empty(github.Searches);
        Assert.Equal("none", result.Answers[0].Status);
        Assert.Null(new GitHubFinder(github).SearchAddress(Tool("--")));
        Assert.Equal("https://github.com/search?type=repositories&q=nap%20timer%20ada", new GitHubFinder(github).SearchAddress(Tool("Nap Timer", "Ada")));
    }

    [Fact]
    public async Task The_6_best_of_each_query_part_are_candidates_with_evidence()
    {
        var github = new StubGitHub
        {
            Search = q => q.EndsWith("in:name", StringComparison.Ordinal)
                ? Enumerable.Range(1, 8).Select(i => Repo($"n/r{i}", i)).ToList()
                : q.Contains("stars:", StringComparison.Ordinal) ? Enumerable.Range(1, 4).Select(i => Repo($"s/r{i}", 1000 + i)).ToList()
                : [Repo("n/r1", 1), Repo("w/r1", 0)],
        };

        var candidates = (await FindAsync(github, Tool("tool"))).Answers[0].Candidates;

        Assert.Equal(["s/r3", "s/r2", "s/r1", "n/r5", "n/r4", "n/r3"], candidates.Select(c => c.Title));
        Assert.Equal(GitHubFinder.MaxCandidates, github.Readmes.Count);
    }

    [Theory]
    [InlineData("ada/kit", "Ada")]
    [InlineData("someone/nap-timer", null)]
    [InlineData("ada-lovelace/other", "Ada Lovelace")]
    public async Task A_small_repository_with_the_maker_or_the_name_stays_among_popular_ones(string small, string? maker)
    {
        var github = new StubGitHub
        {
            Search = q => q.EndsWith("in:name", StringComparison.Ordinal) ? Enumerable.Range(1, 4).Select(i => Repo($"n/r{i}", 100 + i)).Append(Repo(small, 40)).ToList()
                : q.Contains("stars:", StringComparison.Ordinal) ? Enumerable.Range(1, 3).Select(i => Repo($"s/r{i}", 1000 + i)).ToList()
                : [],
        };

        var candidates = (await FindAsync(github, Tool("Nap Timer", maker))).Answers[0].Candidates;

        Assert.Equal(GitHubFinder.MaxCandidates, candidates.Count);
        Assert.Equal(small, candidates[^1].Title);
    }

    [Fact]
    public async Task The_results_of_the_search_with_the_maker_stay_among_popular_ones()
    {
        var github = new StubGitHub
        {
            Search = q => q.EndsWith("readme", StringComparison.Ordinal) ? [Repo("other/kit", 40)]
                : q.EndsWith("in:name", StringComparison.Ordinal) ? Enumerable.Range(1, 5).Select(i => Repo($"n/r{i}", 100 + i)).ToList()
                : q.Contains("stars:", StringComparison.Ordinal) ? Enumerable.Range(1, 3).Select(i => Repo($"s/r{i}", 1000 + i)).ToList()
                : [],
        };

        var candidates = (await FindAsync(github, Tool("Nap Timer", "Ada"))).Answers[0].Candidates;

        Assert.Equal(["s/r3", "s/r2", "s/r1", "n/r5", "n/r4", "other/kit"], candidates.Select(c => c.Title));
    }

    [Fact]
    public async Task A_renamed_repository_shows_its_old_name_from_the_readme_with_the_start_and_the_topics()
    {
        var repo = Repo("acme/new-name", 5, new string('d', 300)) with { Created = "2026-12-01", Topics = ["claude", "skills"] };
        var readme = "![badge](x.svg) <p align=center>New Name</p> " + new string('a', 900) + " Old Name was its name before. " + new string('b', 900);
        var github = new StubGitHub { Search = _ => [repo], Readme = _ => readme };

        var candidate = Assert.Single((await FindAsync(github, Tool("Old Name"))).Answers[0].Candidates);

        Assert.StartsWith($"description: {new string('d', 200)}\nstars: 5\nstarted: 2026-12-01\ntopics: claude skills\nREADME: New Name aaa", candidate.Evidence);
        Assert.Contains("Old Name was its name before.", candidate.Evidence);
        Assert.DoesNotContain("badge", candidate.Evidence);
        Assert.True(candidate.Evidence.Length <= ThingsStep.MaxEvidence);
        Assert.Equal(("acme", "https://github.com/acme/new-name"), (candidate.Maker, candidate.Url));
    }

    [Fact]
    public async Task A_topic_and_a_path_with_the_name_are_shown_also_when_they_come_late()
    {
        var repo = Repo("acme/engine") with { Topics = ["a", "b", "c", "d", "e", "f", "sprite-stacking"] };
        var readme = new string('a', 600) + " Sprite stacking is old. " + new string('b', 600) + " See skills/sprite-stacking/ for the skill.";
        var github = new StubGitHub { Search = _ => [repo], Readme = _ => readme };

        var evidence = Assert.Single((await FindAsync(github, Tool("Sprite Stacking"))).Answers[0].Candidates).Evidence;

        Assert.Contains("topics: sprite-stacking a b c d e\n", evidence);
        Assert.Contains("skills/sprite-stacking/", evidence);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(2000)]
    public void The_readme_part_is_at_most_550_characters(int before)
    {
        var excerpt = GitHubFinder.Excerpt(new string('a', before) + " widget " + new string('b', 2000), "widget");

        Assert.Equal(GitHubFinder.MaxReadme, excerpt.Length);
        Assert.Contains("widget", excerpt);
    }

    [Fact]
    public async Task A_famous_repository_with_the_same_name_is_one_candidate_beside_the_new_one()
    {
        var github = new StubGitHub
        {
            Search = q => q.Contains("stars:", StringComparison.Ordinal) ? [Repo("big/visualize", 9000)] : [Repo("new/visualize", 3)],
            Readme = full => full == "big/visualize" ? "Charts for data." : "Builds a 3D model.",
        };

        var candidates = (await FindAsync(github, Tool("Visualize"))).Answers[0].Candidates;

        Assert.Equal(["big/visualize", "new/visualize"], candidates.Select(c => c.Title));
        Assert.Contains("3D model", candidates[1].Evidence);
    }

    [Fact]
    public async Task The_readme_of_a_repository_is_read_once_for_the_run()
    {
        var github = new StubGitHub { Search = _ => [Repo("a/both")] };

        await FindAsync(github, Tool("one"), Tool("two"));

        Assert.Equal(["a/both"], github.Readmes);
    }

    [Theory]
    [InlineData("Nutcracker: https://github.com/acme/nut-kit.", "acme/nut-kit")]
    [InlineData("Try nutcracker (github.com/acme/nut-kit)", "acme/nut-kit")]
    [InlineData("Get it at github.com/acme/nutcracker.git today", "acme/nutcracker")]
    [InlineData("github.com/other/nutcracker-old\ngithub.com/acme/nutcracker", "acme/nutcracker")]
    public async Task A_repository_that_the_text_names_for_the_tool_wins_without_a_search(string text, string expected)
    {
        var github = new StubGitHub();
        github.Repos.AddRange([Repo("acme/nut-kit"), Repo("acme/nutcracker")]);

        var answer = (await FindAsync(github, Tool("Nutcracker", text: text))).Answers[0];

        Assert.Equal([expected], github.Lookups);
        Assert.Empty(github.Searches);
        Assert.Equal(("confirmed", $"https://github.com/{expected}", expected, "project"), (answer.Status, answer.Url, answer.Title, answer.Entity));
    }

    [Theory]
    [InlineData("alpha (github.com/acme/alpha) works with beta\ngithub.com/fork/alpha")]
    [InlineData("github.com/Acme/alpha\nalpha: github.com/acme/alpha\ngithub.com/fork/alpha")]
    public async Task Of_two_addresses_with_the_name_the_one_on_a_line_that_names_the_tool_wins(string text)
    {
        var github = new StubGitHub();
        github.Repos.AddRange([Repo("acme/alpha"), Repo("Acme/alpha"), Repo("fork/alpha")]);

        var answer = (await FindAsync(github, Tool("alpha", text: text), Tool("beta", text: text))).Answers[0];

        Assert.Equal("https://github.com/acme/alpha", answer.Url, ignoreCase: true);
    }

    [Fact]
    public async Task The_longer_tool_name_on_a_line_gets_the_address()
    {
        var github = new StubGitHub();
        github.Repos.Add(Repo("acme/cc"));
        const string text = "Claude Code: github.com/acme/cc";

        var result = await FindAsync(github, Tool("Claude", text: text), Tool("Claude Code", text: text));

        Assert.Equal(["none", "confirmed"], result.Answers.Select(a => a.Status));
    }

    [Theory]
    [InlineData("alpha and beta: github.com/acme/kit")]
    [InlineData("alpha: github.com/acme/kit github.com/acme/other")]
    [InlineData("alphabet github.com/acme/kit")]
    [InlineData("alpha\ngithub.com/acme/kit")]
    [InlineData("alpha is better than github.com/acme/beta")]
    public async Task An_unclear_address_is_not_taken(string text)
    {
        var github = new StubGitHub();
        github.Repos.AddRange([Repo("acme/kit"), Repo("acme/beta")]);

        var result = await FindAsync(github, Tool("alpha", text: text), Tool("beta", text: text));

        Assert.NotEqual("confirmed", result.Answers[0].Status);
    }

    [Fact]
    public async Task A_named_address_that_does_not_exist_leaves_the_tool_to_the_search()
    {
        var github = new StubGitHub { Search = _ => [Repo("real/alpha")] };

        var answer = (await FindAsync(github, Tool("alpha", text: "alpha: github.com/gone/alpha"))).Answers[0];

        Assert.Equal(["gone/alpha"], github.Lookups);
        Assert.Equal("https://github.com/real/alpha", Assert.Single(answer.Candidates).Url);
    }

    [Fact]
    public async Task A_search_that_is_refused_half_way_keeps_the_answers_and_fails_the_rest()
    {
        var github = new StubGitHub
        {
            Search = q => q.Contains("beta", StringComparison.Ordinal) ? throw new GitHubUnavailableException("rate limited") : [Repo("a/alpha")],
        };

        var result = await FindAsync(github, Tool("alpha"), Tool("beta"), Tool("gamma"));

        Assert.Equal("rate limited", result.Error);
        Assert.Equal([false, true, true], result.Answers.Select(a => a.Failed));
        Assert.Single(result.Answers[0].Candidates);
        Assert.DoesNotContain(github.Searches, q => q.Contains("gamma", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_readme_stops_the_readmes_and_keeps_the_candidates()
    {
        var github = new StubGitHub
        {
            Search = _ => [Repo("a/one"), Repo("a/two")],
            Readme = _ => throw new GitHubUnavailableException("no more"),
        };

        var result = await FindAsync(github, Tool("alpha"));

        Assert.Equal("no more", result.Error);
        Assert.Equal(2, result.Answers[0].Candidates.Count);
        Assert.Single(github.Readmes);
    }
}
