using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>
/// Tools and found items (#665) through every worker step, with two made-up reels of the shape of the real ones: one that names four tools, and
/// one that names a tool and links a video whose description names the tool's repository. In-memory stores; Claude Code, GitHub, yt-dlp and the
/// web are fakes.
/// </summary>
public sealed class SharedReelPipelineTests : IDisposable
{
    private const string ToolsReel = "https://www.instagram.com/reel/tools1/";
    private const string VideoReel = "https://www.instagram.com/reel/video2/";
    private const string VideoId = "dQw4w9WgXcQ";
    private const string Video = "https://www.youtube.com/watch?v=" + VideoId;
    private const string ArticleReel = "https://www.instagram.com/reel/article3/";
    private const string Article = "https://claude.dev/blog/rethinking-claude-code-best-practices/";
    private const string MethodRepo = "https://github.com/acme-labs/folder-method";
    private static readonly string[] FourTools = ["Paper Trail", "Ledger Lint", "Quill Box", "Nap Timer"];
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly ItemOwner Mine = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly InMemoryCaptureStore items = new();
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryProcessingQueue queue = new(TimeProvider.System);
    private readonly InMemoryReadingQueueStore readingQueue;
    private readonly FakeClaude claude = new();
    private readonly List<string> requests = [];
    private readonly string temp = Directory.CreateTempSubdirectory("reel-test-").FullName;
    private readonly PublicAddressProxy proxy = new(new SafeConnect((_, _) => Task.FromResult<IPAddress[]>([]), PublicAddress.IsPublic));
    private readonly JobProcessor processor;

    public SharedReelPipelineTests()
    {
        knowledge = new InMemoryKnowledgeStore(items);
        readingQueue = new InMemoryReadingQueueStore(items, knowledge, TimeProvider.System);
        var web = new HttpClient(new StubHttp(request => Record(request.RequestUri!) switch
        {
            "claude.dev" when request.RequestUri!.AbsoluteUri == Article => StubHttp.Html(Fixture("page.html")),
            "claude.dev" when request.RequestUri!.AbsolutePath == "/sitemap.xml" => StubHttp.Html(Fixture("sitemap.xml"), "application/xml"),
            "www.instagram.com" when request.RequestUri!.AbsolutePath.Contains("article3", StringComparison.Ordinal) => Reel("day 146. A 38 minute article says your setup is outdated; auto mode caught 89% of dangerous commands."),
            "hn.algolia.com" => StubHttp.Html("""{"hits":[]}""", "application/json"),
            "www.instagram.com" => Reel(request.RequestUri!.AbsolutePath.Contains("tools1", StringComparison.Ordinal)
                ? File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "instagram-tools-caption.txt"))
                : $"Organise an agent with the Folder Method. The full walkthrough: {Video}"),
            "github.com" => StubHttp.Html($"<html><head><title>{request.RequestUri!.AbsolutePath[1..]}</title></head><body><p>{string.Join(' ', Enumerable.Repeat("A small tool that does one thing well.", 20))}</p></body></html>"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));
        var fetch = new GenericHttpFetch(web, new FetchOptions { MinInterval = TimeSpan.Zero }, TimeProvider.System);
        var claudeOptions = new ClaudeOptions();
        var media = new MediaOptions { TempRoot = temp };
        var github = new FakeGitHub();
        var confirm = new ConfirmOptions(Me);
        var ytDlp = new FakeYtDlp(YtDlp);
        var registry = new HandlerRegistry(
        [
            new YouTubeMetadata(ytDlp, proxy, media),
            new YouTubeTranscript(ytDlp, proxy, new FakeConverter(), new FakeTranscriber(_ => ""), media, new YouTubeOptions()),
            fetch,
            new InstagramCaptionExtract(new ExtractOptions()),
            new ReadabilityExtract(new ExtractOptions()),
            new ClaudeCodeHeadless(claude, items, new OwnerPolicy(Mine), claudeOptions, items),
            new GitHubLinks(github),
            new KnowledgeDistil(claude, knowledge, Me, claudeOptions, new InMemoryResearchStore(TimeProvider.System), queue, NullLogger<KnowledgeDistil>.Instance),
            new ThingsStep(claude, [new CaptionReader(items), new CommentsReader(items), new SpeechReader(items)], ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]),
                [
                    new GitHubFinder(github),
                    new ArticleFind(claude, fetch, new PodcastHttp(web, new FetchOptions()),
                        new HackerNewsSearch(web, TimeProvider.System, NullLogger<HackerNewsSearch>.Instance, newestFirst: true),
                        items, claudeOptions, TimeProvider.System, NullLogger<ArticleFind>.Instance),
                ], knowledge, items, items, Me, claudeOptions, TimeProvider.System),
            new EntityConfirm(knowledge, github, confirm),
            new FoundItems(items, items, items, queue, knowledge, Me, new FoundOptions(), TimeProvider.System, NullLogger<FoundItems>.Instance, TestKinds.All),
        ]);
        var runner = new PipelineRunner(registry, items, items, items, TimeProvider.System, NullLogger<PipelineRunner>.Instance);
        processor = new JobProcessor(queue, items, items, runner, new WorkerOptions(), TimeProvider.System, NullLogger<JobProcessor>.Instance, []);
    }

    public void Dispose()
    {
        proxy.Dispose();
        Directory.Delete(temp, recursive: true);
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "articles", name));

    private string Record(Uri url)
    {
        requests.Add(url.Host);
        return url.Host;
    }

    private static HttpResponseMessage Reel(string caption) =>
        StubHttp.Html($"<html><head><meta property=\"og:title\" content=\"sam_tools on Instagram: &quot;{WebUtility.HtmlEncode(caption)}&quot;\"></head><body></body></html>");

    /// <summary>Metadata of the video, or its manual captions.</summary>
    private static YtDlpResult YtDlp(IReadOnlyList<string> arguments)
    {
        if (arguments.Contains("--dump-single-json"))
        {
            return new(0, JsonSerializer.Serialize(new
            {
                id = VideoId, title = "The Folder Method", uploader = "Sam", duration = 600, is_live = false, live_status = "not_live",
                subtitles = new { en = Array.Empty<object>() }, automatic_captions = new { }, description = $"Code: {MethodRepo}",
            }), "");
        }

        var folder = Path.GetDirectoryName(arguments[arguments.ToList().IndexOf("-o") + 1])!;
        File.WriteAllText(Path.Combine(folder, "media.en.vtt"), "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nFolders give an agent its context.\n");
        return new(0, "", "");
    }

    private static string Slug(string tool) => tool.ToLowerInvariant().Replace(' ', '-');

    /// <summary>Every searched name is a repository of acme-labs.</summary>
    private sealed class FakeGitHub : IGitHubClient
    {
        public Task<string?> GetReadmeAsync(string owner, string repo, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        private static GitHubRepo Repo(string name) => new($"acme-labs/{name}", $"https://github.com/acme-labs/{name}", 100);

        public Task<GitHubRepo?> GetRepoAsync(string owner, string repo, CancellationToken cancellationToken) =>
            Task.FromResult<GitHubRepo?>(owner == "acme-labs" ? Repo(repo) : null);

        public Task<IReadOnlyList<GitHubRepo>> SearchReposAsync(string query, int max, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GitHubRepo>>(query.EndsWith(" in:name", StringComparison.Ordinal) ? [Repo(query[..^" in:name".Length])] : []);
    }

    /// <summary>Answers each call by its schema; the recognise answer names the tools that its input names.</summary>
    private sealed class FakeClaude : IClaudeCli
    {
        public int Summaries { get; private set; }

        public int Distils { get; private set; }

        public int RepoChoices { get; private set; }

        public int ArticleCalls { get; private set; }

        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            object output;
            if (stdin.StartsWith("<<<CANDIDATES-", StringComparison.Ordinal))
            {
                ArticleCalls++;
                output = new { choices = new[] { new { article = 0, candidates = new[] { "c1" } } } };
            }
            else if (stdin.StartsWith("<<<PAGES-", StringComparison.Ordinal))
            {
                ArticleCalls++;
                output = new { verdicts = new[] { new { article = 0, candidate = "c1", verdict = "confirmed", confidence = 0.95 } } };
            }
            else if (stdin.StartsWith("<<<THINGS-", StringComparison.Ordinal))
            {
                RepoChoices++;
                var asked = JsonDocument.Parse(stdin.Split('\n')[1]).RootElement.GetProperty("things").EnumerateArray();
                output = new
                {
                    choices = asked.Select(t => new
                    {
                        id = t.GetProperty("id").GetInt32(),
                        candidate = $"https://github.com/acme-labs/{Slug(t.GetProperty("name").GetString()!)}",
                        confidence = 0.9,
                    }).ToList(),
                };
            }
            else if (schema.Contains("\"things\"", StringComparison.Ordinal))
            {
                string[] names = [.. FourTools, .. stdin.Contains("Organise an agent", StringComparison.Ordinal) ? new[] { "Folder Method" } : []];
                var things = names.Where(t => stdin.Contains(t, StringComparison.Ordinal))
                    .Select(t => (object)new { kind = "tool", name = t, maker = "", said = "", rating = "", seen = new[] { "caption" }, clues = Array.Empty<object>() }).ToList();
                if (stdin.Contains("38 minute article", StringComparison.Ordinal))
                {
                    things.Add(new
                    {
                        kind = "article", name = "Outdated setups", maker = "Anthropic", said = "", rating = "", seen = new[] { "caption" },
                        clues = new[] { new { key = "site", value = "claude.dev" }, new { key = "fact", value = "38 minute article" }, new { key = "fact", value = "89% of dangerous commands" } },
                    });
                }

                output = new { things };
            }
            else if (schema.Contains("\"resolutions\"", StringComparison.Ordinal))
            {
                output = new { resolutions = Array.Empty<object>() };
            }
            else if (schema.Contains("\"topics\"", StringComparison.Ordinal))
            {
                Distils++;
                output = new
                {
                    topics = Array.Empty<object>(),
                    entities = Array.Empty<object>(),
                    claims = Array.Empty<object>(),
                    questions = Array.Empty<string>(),
                };
            }
            else
            {
                Summaries++;
                output = new { summary = "About agent tools.", title = "Agent tools", tags = new[] { "ai-skills", "development" } };
            }

            return Task.FromResult(new ClaudeCliResult(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = output }), ""));
        }
    }

    private async Task ShareAsync(string id, string url)
    {
        await items.CreateIfAbsentAsync(Items.New(id, url: url) with { Owner = Mine }, Ct);
        await RunAsync(id, ProcessingReason.Captured);
    }

    private async Task RunAsync(string id, string reason)
    {
        await queue.EnqueueAsync(new ProcessingMessage(id, reason), Ct);
        while (await processor.ProcessNextAsync(Ct))
        {
        }
    }

    private async Task<List<CaptureItem>> ItemsAsync()
    {
        var list = await items.ListAsync(new CaptureQuery([], [], null, CaptureQuery.MaxPageSize), Ct);
        var all = new List<CaptureItem>();
        foreach (var row in list.Items)
        {
            all.Add((await items.GetAsync(row.Id, Ct))!);
        }

        return all;
    }

    private async Task<List<(string From, string To)>> EdgesAsync()
    {
        var all = await ItemsAsync();
        var urls = all.ToDictionary(i => i.Id, i => i.Url);
        return (await knowledge.ListItemEdgesAsync(Me, urls.Keys.ToList(), Ct)).Select(e => (urls[e.FromId], urls[e.ToId])).Order().ToList();
    }

    [Fact]
    public async Task A_reel_with_four_tools_gets_their_repositories_tags_and_items()
    {
        await ShareAsync("reel-1", ToolsReel);

        var repos = (await ((IStepStore)items).LatestStepsAsync(["reel-1"], PipelineSteps.Repos, Ct))["reel-1"];
        var expected = FourTools.Select(t => (t, ToolStatus.Confirmed, (string?)$"https://github.com/acme-labs/{Slug(t)}")).ToList();
        Assert.Equal(expected, ToolInfo.FromResult(repos.Result)!.Select(t => (t.Name, t.Status, t.Url)));
        var all = await ItemsAsync();
        Assert.Equal([.. FourTools.Select(Slug), "ai-skills", "development"], all.Single(i => i.Id == "reel-1").Tags);
        var found = all.Where(i => i.Id != "reel-1").ToList();
        Assert.Equal(expected.Select(e => e.Item3).Order(), found.Select(i => i.Url).Order());
        foreach (var item in found)
        {
            Assert.Equal((CaptureClients.Found, CaptureStatus.Summarised), (item.Client, item.Status));
            Assert.Equal([item.Url.Split('/')[^1], "ai-skills", "development"], item.Tags);
            Assert.False(await readingQueue.MarkDoneAsync(Mine, item.Id, Ct));
        }

        Assert.Equal((5, 5, 1), (claude.Summaries, claude.Distils, claude.RepoChoices));
    }

    [Fact]
    public async Task A_reel_with_a_video_links_the_reel_the_video_and_the_repository_and_a_second_run_adds_nothing()
    {
        await ShareAsync("reel-2", VideoReel);

        var all = await ItemsAsync();
        Assert.Equal(new[] { VideoReel, Video, MethodRepo }.Order(), all.Select(i => i.Url).Order());
        Assert.All(all, i => Assert.Equal(CaptureStatus.Summarised, i.Status));
        var edges = new[] { (VideoReel, Video), (VideoReel, MethodRepo), (Video, MethodRepo) }.Order().ToList();
        Assert.Equal(edges, await EdgesAsync());
        Assert.Equal(["ai-skills", "development"], all.Single(i => i.Url == Video).Tags);
        Assert.Equal((3, 3, 1), (claude.Summaries, claude.Distils, claude.RepoChoices));

        await RunAsync("reel-2", ProcessingReason.Reprocess);

        Assert.Equal(3, (await ItemsAsync()).Count);
        Assert.Equal(edges, await EdgesAsync());
    }

    [Fact]
    public async Task A_reel_that_talks_about_an_article_gets_the_article_as_a_found_item_with_its_own_summary_and_tags()
    {
        await ShareAsync("reel-3", ArticleReel);

        var all = await ItemsAsync();
        var article = Assert.Single(all, i => i.Id != "reel-3");
        Assert.Equal((Article, CaptureClients.Found, CaptureStatus.Summarised, "About agent tools."), (article.Url, article.Client, article.Status, article.Summary));
        Assert.Equal(["ai-skills", "development"], article.Tags);
        Assert.Equal([(ArticleReel, Article)], await EdgesAsync());
        Assert.Equal(2, claude.ArticleCalls);
        Assert.DoesNotContain(all.Single(i => i.Id == "reel-3").Tags, t => t.Contains("outdated", StringComparison.Ordinal));
        var full = (await new CaptureService(items, queue, TimeProvider.System, NullLogger<CaptureService>.Instance, steps: items, knowledge: knowledge, thingLabels: ThingKind.Labels())
            .GetAsync(new OwnerScope(Mine, IncludeUnowned: true), "reel-3", Ct))!;
        var related = Assert.Single(full.Related!);
        Assert.Equal((Article, 2), (related.Url, related.ConfirmedFacts));
        var thing = Assert.Single(full.Things!);
        Assert.Equal(("article", "Articles", "Outdated setups", "Anthropic", ToolStatus.Confirmed, article.Id),
            (thing.Kind, thing.Label, thing.Name, thing.Maker, thing.Status, thing.ItemId));
    }

    [Fact]
    public async Task A_reel_that_presents_no_article_costs_no_request_and_no_call_for_one()
    {
        await ShareAsync("reel-2", VideoReel);

        Assert.Equal(0, claude.ArticleCalls);
        Assert.DoesNotContain(requests, h => h is "hn.algolia.com" or "claude.dev");
    }
}
