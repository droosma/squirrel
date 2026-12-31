using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>
/// One saved Instagram reel (tests/fixtures/instagram) through the worker steps and the digest job, against Postgres and fake web hosts (#388).
/// Claude Code, GitHub and the book catalogue are fakes. The result is read the way the topic page reads it (<see cref="TopicEndpoints"/>).
/// </summary>
[Trait("Backend", "Postgres")]
public class InstagramDigestE2ETests : IAsyncLifetime
{
    private const string ReelUrl = "https://www.instagram.com/reel/Cx9TestReel1/";
    private const string RepoUrl = "https://github.com/acme-labs/nutcracker";
    private const string BookTitle = "The Acorn Handbook";
    private const string BookName = "The Acorn Handbook by Jane Birchwood";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly CallerIdentity Caller = new("github", "1", null);

    private IDbContextFactory<SquirrelDbContext> contexts = null!;

    public async Task InitializeAsync()
    {
        contexts = TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync());
        await using var db = await contexts.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class FakeGitHub : IGitHubClient
    {
        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<GitHubRepo?> GetRepoAsync(string owner, string name, CancellationToken cancellationToken) =>
            Task.FromResult<GitHubRepo?>($"{owner}/{name}" == "acme-labs/nutcracker" ? new GitHubRepo("acme-labs/nutcracker", RepoUrl, 7) : null);

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<GitHubRepo>>([]);
    }

    /// <summary>Answers the Claude Code calls by the schema in the arguments: summary, distil, recognise and digest.</summary>
    private sealed class FakeClaude : IClaudeCli
    {
        public int DigestCalls { get; private set; }

        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            object output;
            if (schema.Contains("\"digest\""))
            {
                DigestCalls++;
                output = new { digest = "Bird feeders that keep squirrels out." };
            }
            else if (schema.Contains("\"things\""))
            {
                output = new { things = new[] { new { kind = "book", name = BookTitle, maker = "Jane Birchwood", said = "", rating = "", seen = new[] { "caption" } } } };
            }
            else if (schema.Contains("\"topics\""))
            {
                output = new
                {
                    topics = new[] { new { name = "Bird Feeders", fromNote = false } },
                    entities = new[] { new { name = "nutcracker", type = "project" }, new { name = BookName, type = "book" } },
                    claims = Array.Empty<object>(),
                    questions = Array.Empty<string>(),
                };
            }
            else
            {
                output = new { summary = "A reel about a squirrel-proof bird feeder.", title = "Squirrel-proof feeder", tags = new[] { "birds" } };
            }

            return Task.FromResult(new ClaudeCliResult(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = output }), ""));
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "instagram", name));

    /// <summary>The worker with real Postgres stores and fake web hosts. The catalogue knows the book only when <paramref name="catalogueKnowsBook"/>.</summary>
    private sealed class Rig
    {
        public required JobProcessor Processor { get; init; }

        public required PostgresKnowledgeStore Knowledge { get; init; }

        public required PostgresCaptureStore Items { get; init; }

        public required PostgresProcessingQueue Queue { get; init; }

        public required TopicEndpoints Topics { get; init; }

        public required FakeClaude Claude { get; init; }
    }

    private Rig NewRig(bool catalogueKnowsBook)
    {
        var items = new PostgresCaptureStore(contexts);
        var steps = new PostgresStepStore(contexts);
        var content = new PostgresContentStore(contexts);
        var knowledge = new PostgresKnowledgeStore(contexts);
        var queue = new PostgresProcessingQueue(contexts);
        var claude = new FakeClaude();
        var fetchOptions = new FetchOptions { MinInterval = TimeSpan.Zero };
        var web = new HttpClient(new StubHttp(request => request.RequestUri!.Host switch
        {
            "www.instagram.com" => StubHttp.Html(Fixture("reel-nutcracker.html")),
            "github.com" => StubHttp.Html("<html><head><title>acme-labs/nutcracker</title></head><body><p>A squirrel-proof feeder lock.</p></body></html>"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));
        var fetch = new GenericHttpFetch(web, fetchOptions, TimeProvider.System);
        var extractOptions = new ExtractOptions();
        var claudeOptions = new ClaudeOptions();
        var bookOptions = new BookOptions { MinInterval = TimeSpan.Zero, Backoff = TimeSpan.Zero };
        var books = new HttpClient(new StubHttp(request => Json(
            request.RequestUri!.AbsolutePath != "/search.json" ? """{"entries":[]}"""
            : !catalogueKnowsBook ? """{"docs":[]}"""
            : """{"docs":[{"key":"/works/OL9W","title":"The Acorn Handbook","author_name":["Jane Birchwood"],"editions":{"docs":[{"isbn":["9781402894626"],"language":["eng"]}]}}]}""")));
        var github = new FakeGitHub();
        var registry = new HandlerRegistry(
        [
            fetch,
            new InstagramCaptionExtract(extractOptions),
            new ClaudeCodeHeadless(claude, items, new OwnerPolicy(new ItemOwner("github", "42")), claudeOptions, content),
            new GitHubLinks(github),
            new LinkFollow(fetch, new FollowOptions()),
            new KnowledgeDistil(claude, knowledge, Me, claudeOptions, new PostgresResearchStore(contexts, TimeProvider.System), queue, NullLogger<KnowledgeDistil>.Instance),
            new ThingsStep(claude, [new CaptionReader(content)], ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]),
                [new BookFinder(new CatalogueHttp(books, bookOptions), bookOptions)], knowledge, steps, content, Me, claudeOptions, TimeProvider.System),
            new EntityConfirm(knowledge, github, new ConfirmOptions(Me)),
        ]);
        var runner = new PipelineRunner(registry, items, content, steps, TimeProvider.System, NullLogger<PipelineRunner>.Instance);
        var processor = new JobProcessor(queue, items, steps, runner, new WorkerOptions(), TimeProvider.System, NullLogger<JobProcessor>.Instance,
            [new TopicDigestJob(knowledge, claude, new OwnerPolicy(new ItemOwner("github", "1")), claudeOptions, new PostgresResearchStore(contexts, TimeProvider.System))]);
        return new Rig
        {
            Processor = processor,
            Knowledge = knowledge,
            Items = items,
            Queue = queue,
            Topics = new TopicEndpoints(knowledge, AllowList.Parse("github:1"), NullLogger<TopicEndpoints>.Instance),
            Claude = claude,
        };
    }

    private static async Task DrainAsync(Rig rig)
    {
        while (await rig.Processor.ProcessNextAsync(Ct))
        {
        }
    }

    private static async Task SaveReelAsync(Rig rig)
    {
        var item = Items.New("reel-1", url: ReelUrl);
        await rig.Items.CreateIfAbsentAsync(item, Ct);
        await rig.Queue.EnqueueAsync(new ProcessingMessage(item.Id, ProcessingReason.Captured), Ct);
        await DrainAsync(rig);
    }

    private static async Task DigestAsync(Rig rig)
    {
        var (run, _) = await rig.Knowledge.RequestDigestRunAsync(Me, Ct);
        await rig.Queue.EnqueueAsync(new ProcessingMessage(run.Id, ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest, Lane: QueueLanes.Knowledge), Ct);
        await DrainAsync(rig);
        Assert.Equal(DigestRunStatus.Done, (await rig.Knowledge.GetDigestRunAsync(Me, run.Id, Ct))!.Status);
    }

    private static async Task<TopicDetail> TopicPageAsync(Rig rig)
    {
        var list = (TopicListView)(await rig.Topics.ListAsync(Caller, null, Ct)).Body!;
        var topic = Assert.Single(list.Topics);
        return (TopicDetail)(await rig.Topics.GetAsync(Caller, topic.Id, Ct)).Body!;
    }

    [Fact]
    public async Task InstagramDigestE2E_the_topic_page_has_the_confirmed_repo_and_book_and_links_back_to_the_item()
    {
        var rig = NewRig(catalogueKnowsBook: true);

        await SaveReelAsync(rig);
        await DigestAsync(rig);

        var item = (await rig.Items.GetAsync("reel-1", Ct))!;
        Assert.Equal(CaptureStatus.Summarised, item.Status);
        Assert.Equal(RepoUrl, Assert.Single(item.Links!).Url);
        var page = await TopicPageAsync(rig);
        Assert.Equal("Bird Feeders".ToLowerInvariant().Replace(' ', '-'), page.Name);
        Assert.Equal("Bird feeders that keep squirrels out.", page.Digest);
        Assert.Equal("reel-1", Assert.Single(page.Items).Id);
        var repo = Assert.Single(page.Entities["project"]);
        Assert.Equal(("nutcracker", RepoUrl, EntityStatus.Confirmed), (repo.Name, repo.Url, repo.Status));
        Assert.Equal(["reel-1"], repo.ItemIds);
        var book = Assert.Single(page.Entities["book"]);
        Assert.Equal((BookName, "https://www.goodreads.com/book/isbn/9781402894626", EntityStatus.Confirmed), (book.Name, book.Url, book.Status));
        Assert.Equal(["reel-1"], book.ItemIds);
    }

    [Fact]
    public async Task InstagramDigestE2E_the_book_has_no_address_when_the_catalogue_does_not_know_it()
    {
        var rig = NewRig(catalogueKnowsBook: false);

        await SaveReelAsync(rig);
        await DigestAsync(rig);

        var page = await TopicPageAsync(rig);
        var book = Assert.Single(page.Entities["book"]);
        Assert.Equal((null, null), (book.Url, book.Status));
        Assert.Equal(EntityStatus.Confirmed, Assert.Single(page.Entities["project"]).Status);
    }

    [Fact]
    public async Task InstagramDigestE2E_a_second_digest_run_gives_the_same_sections_and_no_new_call()
    {
        var rig = NewRig(catalogueKnowsBook: true);
        await SaveReelAsync(rig);
        await DigestAsync(rig);
        var first = JsonSerializer.Serialize(await TopicPageAsync(rig));

        await DigestAsync(rig);

        Assert.Equal(first, JsonSerializer.Serialize(await TopicPageAsync(rig)));
        Assert.Equal(1, rig.Claude.DigestCalls);
    }
}
