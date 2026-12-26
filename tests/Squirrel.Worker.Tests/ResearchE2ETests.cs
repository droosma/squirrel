using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
/// One research from a saved link to a kept answer: the real web host and the real worker on one Postgres database, with the queue between them.
/// Claude Code and the page fetch are fakes. A worker stops during the run and during the chat turn, and the next worker finishes both.
/// The second test follows a new source from the search to the renewed answer.
/// </summary>
[Trait("Backend", "Postgres")]
public partial class ResearchE2ETests : IAsyncLifetime
{
    private const string Me = "github:42";
    private const string Other = "github:43";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private string connectionString = null!;

    public async Task InitializeAsync()
    {
        connectionString = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connectionString).CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private enum Call { Summary, Distil, Run, Chat, Search, Choice }

    /// <summary>Answers by the schema in the arguments. A held call does not end before the worker stops.</summary>
    private sealed partial class FakeClaude : IClaudeCli
    {
        private TaskCompletionSource? held;

        public Call? Hold { get; set; }

        public Task Held => (held ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public ConcurrentQueue<(Call Call, IReadOnlyList<string> Arguments, string Stdin)> Calls { get; } = new();

        public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            var call = schema.Contains("\"openQuestions\"") ? Call.Run
                : schema.Contains("\"answered\"") ? Call.Chat
                : schema.Contains("\"topics\"") ? Call.Distil
                : schema.Contains("\"searches\"") ? Call.Search
                : schema.Contains("\"choices\"") ? Call.Choice
                : Call.Summary;
            Calls.Enqueue((call, arguments, stdin));
            if (call == Hold)
            {
                Hold = null;
                _ = Held;
                held!.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var ids = SourceId().Matches(stdin).Select(m => m.Groups[1].Value).ToArray();
            var markers = string.Concat(ids.Select((_, i) => $"[{i + 1}]"));
            object output = call switch
            {
                Call.Run => new
                {
                    answer = $"Yes, for small jobs {markers}.",
                    citations = ids,
                    findings = new[] { new { text = "A laptop is enough [1].", citations = ids.Take(1).ToArray(), kind = "one-source" } },
                    openQuestions = new[] { "What does it cost?" },
                    answeredQuestions = Array.Empty<string>(),
                },
                // The second one is the whole question, which may not leave the server.
                Call.Search => new { searches = new[] { SearchWords, "Can I run AI at home?" } },
                Call.Choice => new { choices = ResultUrl().Matches(stdin).Select(m => new { url = m.Groups[1].Value, reason = "It measures the hardware." }).ToArray() },
                Call.Chat => new { answer = "Nothing yet, start on your laptop [1].", citations = ids.Take(1).ToArray(), answered = true, kind = "one-source" },
                Call.Distil => new
                {
                    topics = new[] { new { name = "AI at home", fromNote = false } },
                    entities = Array.Empty<object>(),
                    claims = Array.Empty<object>(),
                    questions = Array.Empty<string>(),
                },
                _ => new { summary = "A small model runs on a laptop.", title = "Small models on a laptop", tags = new[] { "ai" } },
            };
            return new ClaudeCliResult(0, JsonSerializer.Serialize(new { type = "result", is_error = false, result = "", structured_output = output }), "");
        }

        [GeneratedRegex("\\{\"id\":\"([^\"]+)\",\"title\":")]
        private static partial Regex SourceId();

        [GeneratedRegex("\\{\"url\":\"([^\"]+)\",\"title\":")]
        private static partial Regex ResultUrl();
    }

    private async Task<IHost> StartWorkerAsync(FakeClaude claude, IReadOnlyList<ISourceSearch>? places = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "Postgres",
            ["Queue:Provider"] = "Postgres",
            ["Postgres:ConnectionString"] = connectionString,
            ["Worker:PollInterval"] = "00:00:00.050",
            ["Auth:Owner"] = Me,
            ["Knowledge:Owner"] = Me,
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(claude));
        if (places is not null)
        {
            builder.Services.Replace(ServiceDescriptor.Singleton(places));
        }

        // The first handler of a step wins.
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Fetch, "FakeFetch", c =>
        {
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", ReadabilityExtractTests.Article(ReadabilityExtractTests.ArticleText));
            return StepOutcome.Done([]);
        })));
        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, string user = Me)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private static async Task<JsonElement> UntilAsync(HttpClient client, string path, Func<JsonElement, bool> done)
    {
        var end = DateTime.UtcNow + Limit;
        while (true)
        {
            var (status, body) = await SendAsync(client, HttpMethod.Get, path);
            Assert.Equal(HttpStatusCode.OK, status);
            if (done(body))
            {
                return body;
            }

            Assert.True(DateTime.UtcNow < end, $"{path} did not reach the expected state: {body}");
            await Task.Delay(50);
        }
    }

    private static Task SaveAsync(HttpClient client, string url) => SendAsync(client, HttpMethod.Post, "/api/captures",
        new { schemaVersion = 2, id = Guid.NewGuid().ToString(), url, capturedAt = "2026-12-20T10:00:00.000Z", client = "test/1" });

    private static string? Text(JsonElement value, string name) => value.GetProperty(name).GetString();

    private static int Count(JsonElement value, string name) => value.GetProperty(name).GetArrayLength();

    [Fact]
    public async Task A_research_goes_from_a_saved_link_to_a_kept_answer_although_the_worker_stops_on_the_way()
    {
        using var factory = new WebHostFactory("Development", true,
            ("Store:Provider", "Postgres"), ("Queue:Provider", "Postgres"), ("Postgres:ConnectionString", connectionString), ("Auth:AllowedUsers", $"{Me},{Other}"));
        var client = factory.Client();
        var claude = new FakeClaude();
        var worker = await StartWorkerAsync(claude);
        try
        {
            await SaveAsync(client, "https://example.com/small-models");
            var topics = await UntilAsync(client, "/api/topics", b => Count(b, "topics") == 1);
            var topicId = Text(topics.GetProperty("topics")[0], "id");

            claude.Hold = Call.Run;
            var (created, research) = await SendAsync(client, HttpMethod.Post, "/api/research", new { question = "Can I run AI at home?", topicId });
            Assert.Equal(HttpStatusCode.Accepted, created);
            var path = $"/api/research/{Text(research, "id")}";

            await claude.Held.WaitAsync(Limit);
            await worker.StopAsync();
            worker.Dispose();
            Assert.Equal("running", Text((await SendAsync(client, HttpMethod.Get, path)).Body, "status"));
            worker = await StartWorkerAsync(claude);

            var ready = await UntilAsync(client, path, b => Text(b, "status") == "ready");
            Assert.Equal("Yes, for small jobs [1].", Text(ready, "answer"));
            Assert.Equal(1, Count(ready, "sources"));

            await SaveAsync(client, "https://example.com/memory-speed");
            await UntilAsync(client, path, b => Text(b, "status") == "ready" && Text(b, "answer") == "Yes, for small jobs [1][2].");

            claude = new FakeClaude { Hold = Call.Chat };
            await worker.StopAsync();
            worker.Dispose();
            worker = await StartWorkerAsync(claude);
            var (asked, message) = await SendAsync(client, HttpMethod.Post, $"{path}/messages", new { question = "What should I buy first?" });
            Assert.Equal(HttpStatusCode.Accepted, asked);

            await claude.Held.WaitAsync(Limit);
            await worker.StopAsync();
            worker.Dispose();
            var stopped = await SendAsync(client, HttpMethod.Get, $"{path}/messages");
            Assert.Equal("answering", Text(stopped.Body.GetProperty("messages")[0], "status"));
            worker = await StartWorkerAsync(claude);

            await UntilAsync(client, $"{path}/messages", b => Text(b.GetProperty("messages")[0], "status") == "answered");
            var keep = $"{path}/messages/{Text(message, "id")}/keep";
            foreach (var (method, route) in new[] { (HttpMethod.Get, path), (HttpMethod.Get, $"{path}/messages"), (HttpMethod.Post, keep) })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, method, route, user: Other)).Status);
            }

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, keep)).Status);
            var kept = (await SendAsync(client, HttpMethod.Get, path)).Body;
            var finding = Assert.Single(kept.GetProperty("findings").EnumerateArray(), f => Text(f, "origin") == "chat");
            Assert.Equal("Nothing yet, start on your laptop [1].", Text(finding, "text"));
        }
        finally
        {
            await worker.StopAsync();
            worker.Dispose();
        }
    }
}
