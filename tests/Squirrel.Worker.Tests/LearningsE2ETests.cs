using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>
/// An article, a reel about it and a reel by somebody else with the same idea, from the capture to the data of the three pages: the real web
/// host and the real worker on one Postgres database. Claude Code, the page fetch and the article find are fakes.
/// </summary>
[Trait("Backend", "Postgres")]
public class LearningsE2ETests : IAsyncLifetime
{
    private const string Me = "github:42";
    private const string Other = "github:43";
    private const string ArticleUrl = "https://example.com/gates";
    private const string ReelAbout = "https://www.instagram.com/reel/about1/";
    private const string ReelElse = "https://www.instagram.com/reel/else2/";
    private const string OtherUrl = "https://example.com/other-gates";
    private const string Hostile = "<img src=x onerror=\"window.pwned=1\">";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private string connectionString = null!;

    public async Task InitializeAsync()
    {
        connectionString = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connectionString).CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class FakeClaude : IClaudeCli
    {
        private readonly LearningCli learnings = new();

        public FakeClaude()
        {
            learnings.Page("ARTICLE-PAGE", ("Put rules that must never break in code", "gates"));
            learnings.Page("ABOUT-REEL", ("Turn important rules into hard gates", "gates"));
            learnings.Page("ELSE-REEL", ("Let code enforce your rules", "gates"), (Hostile, Hostile));
            learnings.Page("OTHER-PAGE", ("Somebody else puts rules in code", "gates"));
        }

        public ConcurrentQueue<string> Stdins { get; } = new();

        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Stdins.Enqueue(stdin);
            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            if (schema.Contains("\"learnings\"", StringComparison.Ordinal) || schema.Contains("\"pairs\"", StringComparison.Ordinal))
            {
                return learnings.RunAsync(arguments, stdin, timeout, cancellationToken);
            }

            return Task.FromResult(LearningCli.Success(schema.Contains("\"topics\"", StringComparison.Ordinal)
                ? new { topics = Array.Empty<object>(), entities = Array.Empty<object>(), claims = Array.Empty<object>(), questions = Array.Empty<string>() }
                : new { summary = "Rules belong in code.", title = "Rules in code", tags = new[] { "ai" } }));
        }
    }

    private static FetchedPage Page(CaptureItem item)
    {
        var html = item.Url switch
        {
            ReelAbout => Reel("sam_tools", "ABOUT-REEL: the article says that important rules should be hard gates in the code of a project."),
            ReelElse => Reel("kim_codes", "ELSE-REEL: never trust a prompt with a rule, let the code of your project enforce it for you."),
            ArticleUrl => ReadabilityExtractTests.Article("ARTICLE-PAGE " + ReadabilityExtractTests.ArticleText),
            _ => ReadabilityExtractTests.Article("OTHER-PAGE " + ReadabilityExtractTests.ArticleText),
        };
        return new FetchedPage(new Uri(item.Url), "text/html", html);
    }

    private static string Reel(string account, string caption) =>
        $"<html><head><meta property=\"og:title\" content=\"{account} on Instagram: &quot;{caption}&quot;\"></head><body></body></html>";

    private async Task<IHost> StartWorkerAsync(FakeClaude claude)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "Postgres",
            ["Queue:Provider"] = "Postgres",
            ["Postgres:ConnectionString"] = connectionString,
            ["Worker:PollInterval"] = "00:00:00.050",
            ["Media:Enabled"] = "false",
            ["Auth:Owner"] = Me,
            ["Knowledge:Owner"] = Me,
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(claude));

        // The first handler of a step wins. These replace the handlers that use the network.
        var fakes = new[]
        {
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Fetch, "FakeFetch", c =>
            {
                c.Page = Page(c.Item);
                return StepOutcome.Done([]);
            })),
            ServiceDescriptor.Singleton<IHandler>(sp => sp.GetRequiredService<InstagramCaptionExtract>()),
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Links, "FakeLinks", _ => StepOutcome.Done([]))),
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Follow, "FakeFollow", _ => StepOutcome.Done([]))),
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Confirm, "FakeConfirm", _ => StepOutcome.Done([]))),
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Things, "FakeThings", c => StepOutcome.Done(new JsonObject
            {
                ["things"] = c.Item.Url == ReelAbout
                    ? new JsonArray(new JsonObject { ["kind"] = "article", ["name"] = "Hard gates", ["url"] = ArticleUrl, ["status"] = ToolStatus.Confirmed })
                    : new JsonArray(),
            }))),
        };
        foreach (var fake in fakes.Reverse())
        {
            builder.Services.Insert(0, fake);
        }

        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body, string? MediaType)> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, string user = Me)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default, response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path, string user = Me)
    {
        var (status, body, mediaType) = await SendAsync(client, HttpMethod.Get, path, user: user);
        Assert.Equal((HttpStatusCode.OK, "application/json"), (status, mediaType));
        return body;
    }

    private static string? Text(JsonElement value, string name) => value.GetProperty(name).GetString();

    private static int Number(JsonElement value, string name) => value.GetProperty(name).GetInt32();

    private static JsonElement[] All(JsonElement value, string name) => [.. value.GetProperty(name).EnumerateArray()];

    private static async Task<int> RunsAsync(IHost worker, string itemId) =>
        (await worker.Services.GetRequiredService<IStepStore>().ListAsync(itemId, CancellationToken.None))
            .Count(s => s.Step == PipelineSteps.Learnings && s.Status == StepStatus.Done);

    private static async Task UntilRunsAsync(IHost worker, string itemId, int runs)
    {
        var end = DateTime.UtcNow + Limit;
        while (await RunsAsync(worker, itemId) < runs)
        {
            Assert.True(DateTime.UtcNow < end, $"{itemId} did not get learnings run {runs}.");
            await Task.Delay(50);
        }
    }

    private static async Task<string> SaveAsync(HttpClient client, IHost worker, string url, string user = Me)
    {
        var id = Guid.NewGuid().ToString();
        var (status, _, _) = await SendAsync(client, HttpMethod.Post, "/api/captures",
            new { schemaVersion = 2, id, url, capturedAt = "2026-12-20T10:00:00.000Z", client = "test/1" }, user);
        Assert.Equal(HttpStatusCode.Created, status);
        await UntilRunsAsync(worker, id, 1);
        return id;
    }

    private static async Task RunAgainAsync(HttpClient client, IHost worker, params string[] itemIds)
    {
        foreach (var id in itemIds)
        {
            var runs = await RunsAsync(worker, id);
            var (status, _, _) = await SendAsync(client, HttpMethod.Post, $"/api/captures/{id}/reprocess", new { fromStep = PipelineSteps.Learnings });
            Assert.Equal(HttpStatusCode.Accepted, status);
            await UntilRunsAsync(worker, id, runs + 1);
        }
    }

    /// <summary>The ids of the links of one learning, with its links, sources and tick, as the pages of the list and of the learning read them.</summary>
    private static async Task<(int Links, int Sources, bool Done, string[] Items)> LearningAsync(HttpClient client, string id)
    {
        var detail = await GetAsync(client, $"/api/learnings/{id}");
        var row = Assert.Single(All(await GetAsync(client, "/api/learnings"), "learnings"), l => Text(l, "id") == id);
        Assert.Equal(Number(detail, "links"), Number(row, "links"));
        return (Number(row, "links"), Number(row, "sources"), detail.GetProperty("done").GetBoolean(), [.. All(detail, "sources").Select(s => Text(s, "itemId")!).Order()]);
    }

    [Fact]
    public async Task An_article_and_two_reels_become_one_shared_learning_that_the_user_can_change()
    {
        using var factory = new WebHostFactory("Development", true,
            ("Store:Provider", "Postgres"), ("Queue:Provider", "Postgres"), ("Postgres:ConnectionString", connectionString), ("Auth:AllowedUsers", $"{Me},{Other}"));
        var client = factory.Client();
        var claude = new FakeClaude();
        using var worker = await StartWorkerAsync(claude);
        try
        {
            var article = await SaveAsync(client, worker, ArticleUrl);
            var theirs = await SaveAsync(client, worker, OtherUrl, Other);
            var about = await SaveAsync(client, worker, ReelAbout);
            var other = await SaveAsync(client, worker, ReelElse);

            var list = await GetAsync(client, "/api/learnings");
            Assert.Equal((2, 0), (Number(list, "total"), Number(list, "done")));
            var shared = Text(All(list, "learnings")[0], "id")!;
            string[] three = [.. new[] { article, about, other }.Order()];
            var seen = await LearningAsync(client, shared);
            Assert.Equal((3, 2, false), (seen.Links, seen.Sources, seen.Done));
            Assert.Equal(three, seen.Items);

            var detail = await GetAsync(client, $"/api/learnings/{shared}");
            Assert.Equal("Put rules that must never break in code", Text(detail, "text"));
            var original = All(detail, "sources")[0];
            Assert.Equal((article, true), (Text(original, "itemId"), original.GetProperty("original").GetBoolean()));
            var reel = Assert.Single(All(detail, "sources"), s => Text(s, "itemId") == about);
            Assert.Equal((article, "sam_tools"), (Text(reel, "about"), Text(reel, "creator")));

            var page = await GetAsync(client, $"/api/captures/{other}");
            Assert.Equal(1, Number(page, "knownLearnings"));
            Assert.Equal([(Hostile, true), ("Put rules that must never break in code", false)],
                All(page, "learnings").Select(l => (Text(l, "text"), l.GetProperty("isNew").GetBoolean())));
            Assert.Equal("kim_codes", Text(page.GetProperty("creator"), "name"));
            Assert.DoesNotContain(claude.Stdins, s => s.StartsWith("<<<NEW-", StringComparison.Ordinal) && s.Contains("Somebody else", StringComparison.Ordinal));

            var theirList = await GetAsync(client, "/api/learnings", Other);
            var theirId = Text(Assert.Single(All(theirList, "learnings")), "id")!;
            Assert.Equal((1, 1), (Number(theirList, "total"), Number(All(theirList, "learnings")[0], "links")));
            foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
            {
                (HttpMethod.Get, $"/api/learnings/{shared}", null),
                (HttpMethod.Patch, $"/api/learnings/{shared}", new { done = true }),
                (HttpMethod.Post, $"/api/learnings/{shared}/split", new { itemId = other }),
                (HttpMethod.Post, $"/api/learnings/{theirId}/answer", new { otherId = shared, same = true }),
                (HttpMethod.Get, $"/api/captures/{article}", null),
            })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, method, path, body, Other)).Status);
            }

            var split = await SendAsync(client, HttpMethod.Post, $"/api/learnings/{shared}/split", new { itemId = other });
            Assert.Equal(HttpStatusCode.OK, split.Status);
            var apart = Text(split.Body, "id")!;
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, $"/api/learnings/{shared}", new { done = true })).Status);
            await RunAgainAsync(client, worker, article, about, other);
            seen = await LearningAsync(client, shared);
            Assert.Equal((2, 1, true), (seen.Links, seen.Sources, seen.Done));
            Assert.Equal([other], (await LearningAsync(client, apart)).Items);

            var joined = await SendAsync(client, HttpMethod.Post, $"/api/learnings/{shared}/answer", new { otherId = apart, same = true });
            Assert.Equal((HttpStatusCode.OK, shared), (joined.Status, Text(joined.Body, "id")));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, $"/api/learnings/{shared}", new { done = true })).Status);
            await RunAgainAsync(client, worker, article, about, other);
            seen = await LearningAsync(client, shared);
            Assert.Equal((3, 2, true), (seen.Links, seen.Sources, seen.Done));
            Assert.Equal(three, seen.Items);
            list = await GetAsync(client, "/api/learnings");
            Assert.Equal((2, 1), (Number(list, "total"), Number(list, "done")));

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Delete, $"/api/captures/{article}")).Status);
            seen = await LearningAsync(client, shared);
            Assert.Equal((2, 2, true), (seen.Links, seen.Sources, seen.Done));
            detail = await GetAsync(client, $"/api/learnings/{shared}");
            Assert.Equal("Turn important rules into hard gates", Text(detail, "text"));
            Assert.All(All(detail, "sources"), s => Assert.Equal(JsonValueKind.Null, s.GetProperty("about").ValueKind));
            Assert.Equal(1, Number(await GetAsync(client, "/api/learnings", Other), "total"));
            Assert.DoesNotContain(claude.Stdins, s => s.StartsWith("<<<NEW-", StringComparison.Ordinal) && s.Contains("Somebody else", StringComparison.Ordinal));
        }
        finally
        {
            await worker.StopAsync();
        }
    }
}
