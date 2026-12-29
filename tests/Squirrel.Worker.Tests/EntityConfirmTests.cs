using System.Net;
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
    private readonly ConfirmOptions options = new(Me) { MinInterval = TimeSpan.Zero, Backoff = TimeSpan.Zero };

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

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private const string OpenLibraryHit = """{"docs":[{"key":"/works/OL1W","title":"Clean Code","author_name":["Robert C. Martin","Other"]}]}""";
    private const string OpenLibraryNone = """{"docs":[{"key":"/works/OL2W","title":"Dirty Code","author_name":["Someone"]}]}""";
    private const string GoogleHit = """{"items":[{"id":"g1","volumeInfo":{"title":"Clean Code","authors":["Robert C. Martin"],"infoLink":"https://books.google.com/books?id=g1"}}]}""";

    private async Task<(StepOutcome Outcome, KnowledgeEntity Entity, CaptureItem Item)> RunAsync(
        string type, string name, StubHttp http, IGitHubClient? github = null, IReadOnlyList<ItemLink>? links = null, string? entityUrl = null)
    {
        var item = Items.New("a") with { Links = links };
        await items.CreateIfAbsentAsync(item, Ct);
        var entity = await knowledge.UpsertEntityAsync(Me, type, name, [], Ct);
        await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-entity", item.Id, entity.Id, "model", item.Id), Ct);
        var shared = new CatalogueHttp(new HttpClient(http), options);
        var step = new EntityConfirm(knowledge, [new OpenLibraryCatalogue(shared), new GoogleBooksCatalogue(shared, options)], github ?? new StubGitHub(null), options);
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
        var step = new EntityConfirm(knowledge, [], new StubGitHub(null), options);

        var outcome = await step.RunAsync(new PipelineContext(item), Ct);

        Assert.Equal("Pairing", Assert.Single(outcome.Result!["entities"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Equal("unverified", (await knowledge.GetEntityAsync(owner, theirs.Id, Ct))!.Status);
        Assert.Null((await knowledge.GetEntityAsync(other, foreign.Id, Ct))!.Status);
    }

    [Fact]
    public async Task An_open_library_match_on_title_and_first_author_is_confirmed_with_its_url_and_identifies_the_client()
    {
        var http = new StubHttp(_ => Json(OpenLibraryHit));
        var (outcome, entity, _) = await RunAsync("book", "Clean Code by Robert C. Martin", http);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Null(outcome.Result!["error"]);
        Assert.Equal(("confirmed", "https://openlibrary.org/works/OL1W"), (entity.Status, entity.Url));
        Assert.NotNull(entity.CheckedAt);
        Assert.Single(http.Requests);
        Assert.Contains("Squirrel", http.Requests[0].Headers.UserAgent.ToString());
        Assert.Contains("author=Robert%20C.%20Martin", http.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task Google_books_is_asked_when_open_library_has_no_match_and_sends_the_key()
    {
        var withKey = new ConfirmOptions(Me) { MinInterval = TimeSpan.Zero, GoogleBooksApiKey = "k&1" };
        var http = new StubHttp(r => r.RequestUri!.Host == "openlibrary.org" ? Json(OpenLibraryNone) : Json(GoogleHit));
        var catalogue = new GoogleBooksCatalogue(new CatalogueHttp(new HttpClient(http), withKey), withKey);
        var match = await catalogue.FindAsync("Clean Code", "Martin", Ct);

        Assert.Equal("https://books.google.com/books?id=g1", match!.Url);
        Assert.Contains("key=k%261", http.Requests[0].RequestUri!.Query);

        var (_, entity, _) = await RunAsync("book", "Clean Code", http);
        Assert.Equal(("confirmed", "https://books.google.com/books?id=g1"), (entity.Status, entity.Url));
        Assert.Equal(["openlibrary.org", "www.googleapis.com"], http.Requests.Skip(1).Select(r => r.RequestUri!.Host));
    }

    [Fact]
    public async Task No_match_in_either_catalogue_is_unconfirmed_without_a_url()
    {
        var http = new StubHttp(_ => Json("""{"docs":[],"items":[]}"""));
        var (outcome, entity, _) = await RunAsync("book", "Invented Book by Nobody", http);

        Assert.Equal(("unconfirmed", null), (entity.Status, entity.Url));
        Assert.Equal(2, http.Requests.Count);
        Assert.Null(outcome.Result!["error"]);
    }

    [Fact]
    public async Task A_wrong_first_author_is_not_a_match()
    {
        var http = new StubHttp(_ => Json(OpenLibraryHit));
        var (_, entity, _) = await RunAsync("book", "Clean Code by Jane Austen", http);

        Assert.Equal("unconfirmed", entity.Status);
    }

    [Fact]
    public async Task A_429_is_retried_once_then_the_book_is_confirmed()
    {
        var calls = 0;
        var http = new StubHttp(_ => ++calls == 1 ? Json("{}", HttpStatusCode.TooManyRequests) : Json(OpenLibraryHit));
        var (outcome, entity, _) = await RunAsync("book", "Clean Code", http);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal("confirmed", entity.Status);
        Assert.Null(outcome.Result!["error"]);
    }

    [Fact]
    public async Task Three_429_give_a_done_step_with_error_and_leave_the_entity_unchanged()
    {
        var http = new StubHttp(_ => Json("{}", HttpStatusCode.TooManyRequests));
        var (outcome, entity, _) = await RunAsync("book", "Clean Code", http);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Contains("429", outcome.Result!["error"]!.GetValue<string>());
        Assert.Equal(3, http.Requests.Count);
        Assert.Equal((null, null, null), (entity.Status, entity.Url, entity.CheckedAt));
    }

    [Fact]
    public async Task A_404_is_not_retried()
    {
        var http = new StubHttp(_ => Json("{}", HttpStatusCode.NotFound));
        var (outcome, _, _) = await RunAsync("book", "Clean Code", http);

        Assert.Single(http.Requests);
        Assert.NotNull(outcome.Result!["error"]);
    }

    [Fact]
    public async Task A_skill_is_unverified_and_makes_no_request()
    {
        var http = new StubHttp(_ => throw new InvalidOperationException("no request expected"));
        var (outcome, entity, _) = await RunAsync("skill", "Event storming", http);

        Assert.Empty(http.Requests);
        Assert.Equal(("unverified", null), (entity.Status, entity.Url));
        Assert.Null(outcome.Result!["error"]);
    }

    [Fact]
    public async Task A_project_with_a_confirmed_github_link_is_checked_with_the_github_api()
    {
        var github = new StubGitHub(new GitHubRepo("acme/widget", "https://github.com/acme/widget"));
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var (_, entity, _) = await RunAsync("project", "Widget", new StubHttp(_ => throw new InvalidOperationException()), github, [link]);

        Assert.Equal(1, github.Calls);
        Assert.Equal(("confirmed", "https://github.com/acme/widget"), (entity.Status, entity.Url));
    }

    [Fact]
    public async Task An_unknown_github_repo_is_unconfirmed()
    {
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var none = new StubGitHub(null);
        var (_, gone, _) = await RunAsync("project", "Widget", new StubHttp(_ => throw new InvalidOperationException()), none, [link]);
        Assert.Equal(("unconfirmed", null), (gone.Status, gone.Url));
    }

    [Fact]
    public async Task A_project_without_a_github_url_is_not_touched()
    {
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var github = new StubGitHub(null);
        var (_, plain, _) = await RunAsync("project", "Gadget", new StubHttp(_ => throw new InvalidOperationException()), github, [link]);

        Assert.Equal(0, github.Calls);
        Assert.Null(plain.Status);
    }

    [Fact]
    public async Task A_github_outage_is_a_done_step_with_error()
    {
        var link = new ItemLink("https://github.com/acme/widget", LinkStatus.Confirmed, "acme/widget");
        var (outcome, entity, _) = await RunAsync("project", "Widget", new StubHttp(_ => throw new InvalidOperationException()), new StubGitHub(null, down: true), [link]);

        Assert.Equal("rate limited", outcome.Result!["error"]!.GetValue<string>());
        Assert.Null(entity.Status);
    }

    [Fact]
    public async Task An_error_keeps_the_entities_checked_before_it()
    {
        var item = Items.New("a");
        await items.CreateIfAbsentAsync(item, Ct);
        foreach (var (type, name) in new[] { ("skill", "Alpha"), ("book", "Beta") })
        {
            var e = await knowledge.UpsertEntityAsync(Me, type, name, [], Ct);
            await knowledge.AddLinkAsync(Me, new KnowledgeLink("item-entity", item.Id, e.Id, "model", item.Id), Ct);
        }

        var shared = new CatalogueHttp(new HttpClient(new StubHttp(_ => Json("{}", HttpStatusCode.InternalServerError))), options);
        var outcome = await new EntityConfirm(knowledge, [new OpenLibraryCatalogue(shared)], new StubGitHub(null), options).RunAsync(new PipelineContext(item), Ct);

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

    [Theory]
    [InlineData("Clean Code by Robert Martin", "Clean Code", "Robert Martin")]
    [InlineData("Standing by Me", "Standing", "Me")]
    [InlineData("Dune", "Dune", null)]
    [InlineData("Stand by ", "Stand by", null)]
    public void A_book_name_may_carry_the_author(string name, string title, string? author) =>
        Assert.Equal((title, author), EntityConfirm.SplitBook(name));
}
