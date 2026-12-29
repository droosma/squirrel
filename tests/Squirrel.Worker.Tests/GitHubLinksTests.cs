using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class GitHubLinksTests
{
    internal sealed class StubGitHub(Func<string, string, GitHubRepo?>? repo = null, IReadOnlyList<GitHubRepo>? matches = null, bool down = false) : IGitHubClient
    {
        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public List<string> Calls { get; } = [];

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken)
        {
            Calls.Add($"repo {owner}/{name}");
            return down ? throw new GitHubUnavailableException("rate limited") : Task.FromResult(repo?.Invoke(owner, name));
        }

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken)
        {
            Calls.Add($"search {query}");
            return down ? throw new GitHubUnavailableException("rate limited") : Task.FromResult<IReadOnlyList<GitHubRepo>>((matches ?? []).Take(max).ToList());
        }
    }

    private static GitHubRepo Repo(string fullName) => new(fullName, $"https://github.com/{fullName}");

    private static PipelineContext Context(string caption, string sourceType = "instagram") =>
        new(Items.New("a") with { SourceType = sourceType }) { Text = $"Instagram reel by shadcn\n\n{caption}" };

    private static async Task<(StepOutcome Outcome, PipelineContext Context)> Run(IGitHubClient github, string caption, string sourceType = "instagram")
    {
        var context = Context(caption, sourceType);
        return (await new GitHubLinks(github).RunAsync(context, CancellationToken.None), context);
    }

    private sealed class ThrowingGitHub(Exception ex) : IGitHubClient
    {
        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken) => throw ex;

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken) => throw ex;
    }

    public static TheoryData<Exception> Failures => new() { new TaskCanceledException("timeout"), new JsonException("bad body"), new InvalidOperationException("odd") };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Any_github_failure_is_recorded_as_an_error_and_the_step_is_done(Exception failure)
    {
        var (outcome, context) = await Run(new ThrowingGitHub(failure), "see github.com/a/b");

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(failure.Message, outcome.Result!["error"]!.GetValue<string>());
        Assert.Null(context.Links);
    }

    [Fact]
    public async Task A_cancelled_job_token_still_propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            new GitHubLinks(new ThrowingGitHub(new TaskCanceledException())).RunAsync(Context("see github.com/a/b"), cts.Token));
    }

    private const string ReelPage = """
        <html><head><meta name="keywords" content="openai,mcpfs,agent building,folder structure,cli,token usage,model collection"></head>
        <body><ul class="comments"><li>@stranger try https://github.com/hyperlibs/hyperstackhtmx</li></ul></body></html>
        """;

    private static async Task<(StepOutcome Outcome, PipelineContext Context)> RunPage(IGitHubClient github, string html, string caption = "comment MCP for the link")
    {
        var context = Context(caption);
        context.Page = new FetchedPage(new Uri("https://www.instagram.com/reel/Dgkmm3yIXNy/"), "text/html", html);
        return (await new GitHubLinks(github).RunAsync(context, CancellationToken.None), context);
    }

    [Fact]
    public async Task Page_keywords_find_the_repository_and_a_comment_never_counts()
    {
        var github = new StubGitHub(repo: (o, n) => $"{o}/{n}" == "openai/mcpfs" ? Repo("openai/mcpfs") : null);

        var (_, context) = await RunPage(github, ReelPage);

        Assert.Equal([new ItemLink("https://github.com/openai/mcpfs", "confirmed", "openai/mcpfs")], context.Links);
        Assert.Equal(["repo openai/mcpfs"], github.Calls);
    }

    [Fact]
    public async Task A_caption_repository_wins_and_no_keyword_lookup_runs()
    {
        var github = new StubGitHub(repo: (o, n) => Repo($"{o}/{n}"));

        var (_, context) = await RunPage(github, ReelPage, "see github.com/a/b");

        Assert.Equal(["repo a/b"], github.Calls);
        Assert.Equal("a/b", Assert.Single(context.Links!).Title);
    }

    [Fact]
    public async Task Keyword_lookups_are_capped_at_6_pairs_and_1_search()
    {
        var github = new StubGitHub();
        var keywords = string.Join(",", Enumerable.Range(1, 8).Select(i => $"k{i}"));

        var (_, context) = await RunPage(github, $"<meta name=\"keywords\" content=\"{keywords}\">");

        Assert.Equal(6, github.Calls.Count(c => c.StartsWith("repo ")));
        Assert.Equal(["search k1 in:name"], github.Calls.Where(c => c.StartsWith("search")));
        Assert.Empty(context.Links!);
    }

    [Fact]
    public async Task A_generic_keyword_is_never_looked_up_and_the_name_the_caption_also_gives_is_searched()
    {
        var github = new StubGitHub(matches: [Repo("RinDig/icm-architect") with { Stars = 14850 }]);

        var (_, context) = await RunPage(github, "<meta name=\"keywords\" content=\"GitHub,icm-architect,folder structure,workspace\">", "It's called icm-architect on GitHub");

        Assert.Equal(["search icm-architect in:name"], github.Calls);
        Assert.Equal([new ItemLink("https://github.com/RinDig/icm-architect", "guess", "RinDig/icm-architect")], context.Links);
    }

    [Theory]
    [InlineData("it is Beta on GitHub", "beta")]
    [InlineData("comment LINK", "alpha")]
    public async Task The_name_search_prefers_a_candidate_that_the_caption_names(string caption, string searched)
    {
        var github = new StubGitHub();

        await RunPage(github, "<meta name=\"keywords\" content=\"alpha,beta\">", caption);

        Assert.Equal([$"search {searched} in:name"], github.Calls.Where(c => c.StartsWith("search")));
    }

    [Fact]
    public async Task A_page_with_only_generic_keywords_gives_no_lookup()
    {
        var github = new StubGitHub(matches: [Repo("phodal/github") with { Stars = 11432 }]);

        var (_, context) = await RunPage(github, "<meta name=\"keywords\" content=\"github,workspace,productivity\">");

        Assert.Empty(github.Calls);
        Assert.Empty(context.Links!);
    }

    [Theory]
    [InlineData(14850)]
    [InlineData(49)]
    public async Task A_match_on_one_keyword_is_a_guess_whatever_the_stars(int stars)
    {
        var github = new StubGitHub(matches: [Repo("x/other") with { Stars = 999 }, Repo("x/mcpfs") with { Stars = stars }]);

        var (outcome, context) = await RunPage(github, "<meta name=\"keywords\" content=\"mcpfs\">");

        Assert.Equal(["search mcpfs in:name"], github.Calls);
        Assert.Equal([new ItemLink("https://github.com/x/mcpfs", "guess", "x/mcpfs")], context.Links);
        Assert.Equal(0, outcome.Result!["confirmed"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_github_error_during_the_keyword_lookup_keeps_the_stored_links()
    {
        var (outcome, context) = await RunPage(new StubGitHub(down: true), ReelPage);

        Assert.Equal("rate limited", outcome.Result!["error"]!.GetValue<string>());
        Assert.Null(context.Links);
    }

    [Fact]
    public async Task A_github_url_in_the_caption_is_confirmed_by_the_api()
    {
        var github = new StubGitHub(repo: (o, n) => Repo($"{o}/{n}"));

        var (outcome, context) = await Run(github, "Get it: https://github.com/shadcn-ui/ui/tree/main and github.com/vercel/next.js.git");

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(["repo shadcn-ui/ui", "repo vercel/next.js"], github.Calls);
        Assert.Equal(
            [new ItemLink("https://github.com/shadcn-ui/ui", "confirmed", "shadcn-ui/ui"), new ItemLink("https://github.com/vercel/next.js", "confirmed", "vercel/next.js")],
            context.Links);
    }

    [Fact]
    public async Task A_caption_with_five_repo_urls_makes_at_most_two_lookups_and_three_requests()
    {
        var github = new StubGitHub(repo: (_, _) => null);

        await Run(github, "github.com/a/one github.com/b/two github.com/c/three github.com/d/four github.com/e/five");

        Assert.Equal(["repo a/one", "repo b/two"], github.Calls.Take(2));
        Assert.Equal(2, github.Calls.Count(c => c.StartsWith("repo ")));
        Assert.True(github.Calls.Count <= 3);
    }

    [Theory]
    [InlineData("see github.com/foo/bar.", "foo/bar")]
    [InlineData("see github.com/foo/bar.git.", "foo/bar")]
    [InlineData("github.com/foo/bar.js", "foo/bar.js")]
    public async Task Trailing_punctuation_is_not_part_of_the_repo_name(string caption, string expected)
    {
        var github = new StubGitHub(repo: (o, n) => Repo($"{o}/{n}"));

        await Run(github, caption);

        Assert.Equal([$"repo {expected}"], github.Calls);
    }

    [Fact]
    public async Task A_caption_repo_that_github_does_not_know_gives_no_link_and_no_search()
    {
        var github = new StubGitHub();

        var (_, context) = await Run(github, "see github.com/nobody/nothing now, from bob");

        Assert.Empty(context.Links!);
        Assert.Equal(["repo nobody/nothing"], github.Calls);
    }

    private const string Caption1 = "Improve is a free, open source agent skill from shadcn, the creator of shadcn/ui. Your most capable model audits the codebase and writes self-contained plans, then cheaper models do the building, and it never edits your source code itself. Would you let your best model only plan? Comment PLAN and I'll send you the link. #claudecode #aitools #opensource #shadcn #aicoding";

    private const string Caption2 = "... The board is based on RemiFM's open-source USB-LiDAR-VL53L9 design ...";

    [Fact]
    public async Task Caption_1_gives_the_repo_whose_name_is_a_word_of_the_caption_with_one_search_for_the_author_only()
    {
        var github = new StubGitHub(matches: [Repo("shadcn/improve"), Repo("shadcn/unrelated")]);

        var (_, context) = await Run(github, Caption1);

        Assert.Equal([new ItemLink("https://github.com/shadcn/improve", "confirmed", "shadcn/improve")], context.Links);
        Assert.Equal("search user:shadcn", Assert.Single(github.Calls));
    }

    [Fact]
    public async Task Caption_2_gives_the_repo_named_after_a_possessive_owner_by_an_exact_lookup()
    {
        var github = new StubGitHub(repo: (o, n) => o == "RemiFM" && n == "USB-LiDAR-VL53L9" ? Repo("RemiFM/USB-LiDAR-VL53L9") : null);

        var (_, context) = await Run(github, Caption2);

        Assert.Equal([new ItemLink("https://github.com/RemiFM/USB-LiDAR-VL53L9", "confirmed", "RemiFM/USB-LiDAR-VL53L9")], context.Links);
        Assert.Equal(["repo RemiFM/USB-LiDAR-VL53L9"], github.Calls);
    }

    [Fact]
    public async Task A_stop_word_is_never_an_author_or_a_search_term()
    {
        var github = new StubGitHub();

        await Run(github, "Here is it, from the best. It's a tool that helps");

        Assert.Empty(github.Calls);
    }

    [Theory]
    [InlineData("the")]
    [InlineData("a")]
    [InlineData("an")]
    [InlineData("and")]
    [InlineData("or")]
    [InlineData("of")]
    [InlineData("to")]
    [InlineData("in")]
    [InlineData("on")]
    [InlineData("it")]
    [InlineData("is")]
    [InlineData("this")]
    [InlineData("that")]
    [InlineData("my")]
    [InlineData("our")]
    [InlineData("your")]
    [InlineData("his")]
    [InlineData("her")]
    [InlineData("its")]
    [InlineData("new")]
    [InlineData("open")]
    [InlineData("source")]
    [InlineData("open-source")]
    [InlineData("free")]
    [InlineData("design")]
    [InlineData("project")]
    [InlineData("repo")]
    [InlineData("tool")]
    [InlineData("here")]
    [InlineData("there")]
    [InlineData("let")]
    [InlineData("what")]
    [InlineData("who")]
    [InlineData("me")]
    [InlineData("you")]
    [InlineData("i")]
    [InlineData("we")]
    public async Task Every_stop_word_is_refused_as_an_author_and_as_a_possessive_owner(string word)
    {
        var github = new StubGitHub(matches: [Repo($"x/{word}")]);

        var (_, context) = await Run(github, $"from {word} and {word}'s thing");

        Assert.Empty(github.Calls);
        Assert.Empty(context.Links!);
    }

    [Fact]
    public async Task The_step_result_names_its_counts_and_links_and_the_handler_describes_itself()
    {
        var github = new StubGitHub(matches: [Repo("bob/one")]);

        var (outcome, _) = await Run(github, "by bob: one");
        var result = JsonSerializer.SerializeToElement(outcome.Result);
        var handler = new GitHubLinks(github);

        Assert.Equal(1, result.GetProperty("confirmed").GetInt32());
        Assert.False(result.TryGetProperty("guesses", out _));
        Assert.Equal("https://github.com/bob/one", result.GetProperty("links")[0].GetProperty("url").GetString());
        Assert.Equal("GitHubLinks", handler.Name);
        Assert.Equal("links=2", handler.Configuration);
    }

    [Fact]
    public async Task A_stop_word_repo_name_in_the_caption_is_not_a_match()
    {
        var github = new StubGitHub(matches: [Repo("bob/tool")]);

        var (_, context) = await Run(github, "by bob: tool");

        Assert.Empty(context.Links!);
    }

    [Fact]
    public async Task A_possessive_with_no_known_repo_falls_through_to_the_author_search()
    {
        var github = new StubGitHub(matches: [Repo("bob/widget")]);

        var (_, context) = await Run(github, "from bob, Ann's widget");

        Assert.Equal(["repo Ann/widget", "search user:bob"], github.Calls);
        Assert.Equal("bob/widget", Assert.Single(context.Links!).Title);
    }

    [Fact]
    public async Task No_match_gives_no_link()
    {
        var (_, context) = await Run(new StubGitHub(), "A tool from shadcn that does things");

        Assert.Empty(context.Links!);
    }

    [Fact]
    public async Task Many_matches_give_at_most_the_maximum_number_of_links()
    {
        var github = new StubGitHub(matches: [Repo("bob/one"), Repo("bob/two"), Repo("bob/three"), Repo("bob/four")]);

        var (_, context) = await Run(github, "A tool by @bob: one two three four");

        Assert.Equal(3, context.Links!.Count);
    }

    [Fact]
    public async Task A_caption_cannot_add_search_qualifiers()
    {
        var github = new StubGitHub();

        await Run(github, "stars:>1 user:evil from bob org:x fork:true");

        Assert.Equal("search user:bob", Assert.Single(github.Calls));
    }

    [Fact]
    public async Task A_caption_without_url_or_author_makes_no_request()
    {
        var github = new StubGitHub();

        var (_, context) = await Run(github, "Comment PLAN and I will send you the link");

        Assert.Empty(github.Calls);
        Assert.Empty(context.Links!);
    }

    [Fact]
    public async Task A_github_error_gives_a_done_step_with_the_error_and_no_links()
    {
        var (outcome, context) = await Run(new StubGitHub(down: true), "see github.com/a/b");

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Null(context.Links);
        Assert.Equal("rate limited", JsonSerializer.SerializeToElement(outcome.Result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Other_source_types_are_skipped_without_a_request()
    {
        var github = new StubGitHub();

        var (outcome, context) = await Run(github, "see github.com/a/b", sourceType: "web");

        Assert.Empty(github.Calls);
        Assert.Null(context.Links);
        Assert.True(JsonSerializer.SerializeToElement(outcome.Result).GetProperty("skipped").GetBoolean());
    }
}

public class GitHubClientTests
{
    private static readonly GitHubOptions Fast = new() { MinInterval = TimeSpan.Zero, RetryBaseDelay = TimeSpan.FromMilliseconds(1), MaxRetryDelay = TimeSpan.FromMilliseconds(5), MaxRetries = 2 };

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage RateLimited()
    {
        var response = Json("{}", HttpStatusCode.Forbidden);
        response.Headers.Add("x-ratelimit-remaining", "0");
        return response;
    }

    private static GitHubClient Client(StubHttp http, GitHubOptions? options = null) =>
        new(new HttpClient(http) { BaseAddress = new Uri("https://api.github.com/") }, options ?? Fast, TimeProvider.System);

    [Fact]
    public async Task The_readme_is_the_decoded_content_and_a_repository_without_one_has_none()
    {
        var content = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("# Widget ☕"));
        var http = new StubHttp(request => request.RequestUri!.AbsolutePath == "/repos/a/b/readme"
            ? Json($$"""{"content":"{{content}}","encoding":"base64"}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Equal("# Widget ☕", await Client(http).GetReadmeAsync("a", "b", CancellationToken.None));
        Assert.Null(await Client(http).GetReadmeAsync("a", "c", CancellationToken.None));
    }

    [Fact]
    public async Task A_repository_has_its_start_date_and_topics()
    {
        var http = new StubHttp(_ => Json("""{"full_name":"a/b","html_url":"https://github.com/a/b","created_at":"2026-12-01T10:00:00Z","topics":["claude","skills"]}"""));

        var repo = await Client(http).GetRepoAsync("a", "b", CancellationToken.None);

        Assert.Equal(("2026-12-01", "claude skills"), (repo!.Created, string.Join(' ', repo.Topics!)));
    }

    [Fact]
    public async Task A_rate_limit_response_is_retried_with_a_back_off_until_it_works()
    {
        var calls = 0;
        var http = new StubHttp(_ => ++calls < 3 ? RateLimited() : Json("""{"full_name":"a/b","html_url":"https://github.com/a/b"}"""));

        var repo = await Client(http).GetRepoAsync("a", "b", CancellationToken.None);

        Assert.Equal(new GitHubRepo("a/b", "https://github.com/a/b"), repo);
        Assert.Equal(3, http.Requests.Count);
    }

    [Fact]
    public async Task A_rate_limit_that_stays_throws_after_the_maximum_retries()
    {
        var http = new StubHttp(_ => Json("{}", (HttpStatusCode)429));

        await Assert.ThrowsAsync<GitHubUnavailableException>(() => Client(http).GetRepoAsync("a", "b", CancellationToken.None));

        Assert.Equal(3, http.Requests.Count);
        Assert.Equal("https://api.github.com/repos/a/b", http.Requests[0].RequestUri!.OriginalString);
    }

    [Fact]
    public async Task A_503_is_retried_until_the_maximum()
    {
        var http = new StubHttp(_ => Json("{}", HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<GitHubUnavailableException>(() => Client(http).GetRepoAsync("a", "b", CancellationToken.None));

        Assert.Equal(3, http.Requests.Count);
    }

    [Fact]
    public async Task A_422_search_gives_no_repositories_without_a_retry()
    {
        var http = new StubHttp(_ => Json("""{"message":"Validation Failed","status":"422"}""", HttpStatusCode.UnprocessableEntity));

        Assert.Empty(await Client(http).SearchReposAsync("user:nobody", 5, CancellationToken.None));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_401_throws_token_rejected_without_a_retry()
    {
        var http = new StubHttp(_ => Json("{}", HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<GitHubUnavailableException>(() => Client(http).GetRepoAsync("a", "b", CancellationToken.None));

        Assert.Equal("GitHub token rejected.", ex.Message);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_403_without_rate_limit_headers_is_not_retried()
    {
        var http = new StubHttp(_ => Json("{}", HttpStatusCode.Forbidden));

        await Assert.ThrowsAsync<GitHubUnavailableException>(() => Client(http).GetRepoAsync("a", "b", CancellationToken.None));

        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_failure_message_names_the_status_code()
    {
        var http = new StubHttp(_ => Json("{}", HttpStatusCode.BadGateway));

        var ex = await Assert.ThrowsAsync<GitHubUnavailableException>(() => Client(http).GetRepoAsync("a", "b", CancellationToken.None));

        Assert.Equal("GitHub answered 502.", ex.Message);
    }

    [Fact]
    public async Task A_404_gives_null_without_a_retry()
    {
        var http = new StubHttp(_ => Json("""{"full_name":"a/b","html_url":"https://github.com/a/b"}""", HttpStatusCode.NotFound));

        Assert.Null(await Client(http).GetRepoAsync("a", "b", CancellationToken.None));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_search_reads_the_items_and_sends_the_token_only_when_configured()
    {
        var http = new StubHttp(_ => Json("""{"items":[{"full_name":"a/b","html_url":"https://github.com/a/b","description":"A tool","stargazers_count":5},{"full_name":"x","html_url":"https://evil.example/x"}]}"""));

        var plain = await Client(http).SearchReposAsync("q user:a", 3, CancellationToken.None);
        await Client(http, new GitHubOptions { MinInterval = TimeSpan.Zero, Token = "tok" }).SearchReposAsync("q", 3, CancellationToken.None);

        Assert.Equal([new GitHubRepo("a/b", "https://github.com/a/b", 5, "A tool")], plain);
        Assert.Equal("https://api.github.com/search/repositories?per_page=3&q=q%20user%3Aa", http.Requests[0].RequestUri!.OriginalString);
        Assert.Null(http.Requests[0].Headers.Authorization);
        Assert.Equal("tok", http.Requests[1].Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task The_pause_between_requests_uses_the_minimum_interval()
    {
        var time = new FakeTimeProvider();
        var http = new StubHttp(_ => Json("{}", HttpStatusCode.NotFound));
        var client = new GitHubClient(new HttpClient(http) { BaseAddress = new Uri("https://api.github.com/") }, new GitHubOptions { MinInterval = TimeSpan.FromMilliseconds(200) }, time);

        await client.GetRepoAsync("a", "b", CancellationToken.None);
        var second = client.GetRepoAsync("a", "c", CancellationToken.None);
        time.Advance(TimeSpan.FromMilliseconds(199));
        Assert.False(second.IsCompleted);

        time.Advance(TimeSpan.FromMilliseconds(1));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
