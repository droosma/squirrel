using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Adapters.Tests;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>
/// The notes of one user from connecting OneDrive to a moved server: the real web host and the real worker on one Postgres database.
/// Claude Code, the page fetch and Microsoft are fakes. The move is what an export and an import leave: all but the OneDrive connection.
/// </summary>
[Trait("Backend", "Postgres")]
public partial class VaultE2ETests : IAsyncLifetime
{
    private const string Me = "github:42";
    private const string Other = "github:43";
    private const string Settings = "/api/settings/onedrive";
    private const string ArticleUrl = "https://example.com/gates";
    private const string FirstReel = "https://www.instagram.com/reel/first1/";
    private const string SecondReel = "https://www.instagram.com/reel/second2/";
    private const string OtherUrl = "https://example.com/somebody-else";
    private const string GoneLine = "> Squirrel no longer has this";
    private const string Words = "These are my own words.";
    private const string MoreWords = "Words that stay after the link went.";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private readonly DirectoryInfo keys = Directory.CreateTempSubdirectory();
    private readonly FakeMicrosoft microsoft = new() { SignInError = "authorization_pending" };
    private readonly LearningCli learnings = new();
    private readonly Logs logs = new();
    private readonly List<string> answers = [];
    private string connectionString = null!;

    public async Task InitializeAsync()
    {
        connectionString = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connectionString).CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync()
    {
        keys.Delete(true);
        return Task.CompletedTask;
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }

    private sealed class Claude(LearningCli learnings) : IClaudeCli
    {
        public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var schema = arguments[arguments.ToList().IndexOf("--json-schema") + 1];
            if (schema.Contains("\"learnings\"", StringComparison.Ordinal) || schema.Contains("\"pairs\"", StringComparison.Ordinal))
            {
                return learnings.RunAsync(arguments, stdin, timeout, cancellationToken);
            }

            return Task.FromResult(LearningCli.Success(schema.Contains("\"topics\"", StringComparison.Ordinal)
                ? new
                {
                    topics = new[] { new { name = "gates", fromNote = false } },
                    entities = new[] { new { name = "Claude Code", type = "project" } },
                    claims = Array.Empty<object>(),
                    questions = Array.Empty<string>(),
                }
                : new { summary = "Rules belong in code.", title = Title(stdin), tags = new[] { "ai" } }));
        }
    }

    private static string Title(string stdin) => new[] { "FIRST-REEL", "SECOND-REEL", "ARTICLE-PAGE" }
        .FirstOrDefault(m => stdin.Contains(m, StringComparison.Ordinal))?.ToLowerInvariant() ?? "another page";

    private static FetchedPage Page(CaptureItem item)
    {
        var html = item.Url switch
        {
            FirstReel => Reel("sam_tools", "FIRST-REEL: the article says that important rules should be hard gates in the code of a project."),
            SecondReel => Reel("kim_codes", "SECOND-REEL: never trust a prompt with a rule, let the code of your project enforce it for you."),
            ArticleUrl => ReadabilityExtractTests.Article("ARTICLE-PAGE " + ReadabilityExtractTests.ArticleText),
            _ => ReadabilityExtractTests.Article("OTHER-PAGE " + ReadabilityExtractTests.ArticleText),
        };
        return new FetchedPage(new Uri(item.Url), "text/html", html);
    }

    private static string Reel(string account, string caption) =>
        $"<html><head><meta property=\"og:title\" content=\"{account} on Instagram: &quot;{caption}&quot;\"></head><body></body></html>";

    private sealed class Server(WebApplicationFactory<Program> web, WebHostFactory factory, HttpClient client, IHost worker) : IAsyncDisposable
    {
        public HttpClient Client => client;

        public IHost Worker => worker;

        public async ValueTask DisposeAsync()
        {
            await worker.StopAsync();
            worker.Dispose();
            client.Dispose();
            await web.DisposeAsync();
            await factory.DisposeAsync();
        }
    }

    private async Task<Server> StartAsync(string keyName, byte keyByte)
    {
        var key = Path.Combine(keys.FullName, keyName);
        await File.WriteAllBytesAsync(key, [.. Enumerable.Repeat(keyByte, 32)]);
        (string, string?)[] shared =
        [
            ("Store:Provider", "Postgres"), ("Queue:Provider", "Postgres"), ("Postgres:ConnectionString", connectionString),
            ("OneDrive:ClientId", "client"), ("Settings:KeyFile", key),
        ];

        var factory = new WebHostFactory("Development", true, [.. shared, ("Auth:AllowedUsers", $"{Me},{Other}")]);
        var web = factory.WithWebHostBuilder(host =>
        {
            host.ConfigureServices(s => s.AddLogging(l => l.AddProvider(logs)));
            host.ConfigureTestServices(s => s.AddKeyedSingleton<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey, microsoft));
        });
        var client = web.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(shared.Concat(
        [
            ("Worker:PollInterval", "00:00:00.050"), ("Media:Enabled", "false"), ("Auth:Owner", Me), ("Knowledge:Owner", Me),
        ]).ToDictionary(p => p.Item1, p => p.Item2));
        builder.Logging.AddProvider(logs);
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(new Claude(learnings)));
        builder.Services.AddKeyedSingleton<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey, microsoft);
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
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Articles, "FakeArticles", _ => StepOutcome.Done([]))),
        };
        foreach (var fake in fakes.Reverse())
        {
            builder.Services.Insert(0, fake);
        }

        var worker = builder.Build();
        await worker.StartAsync();
        return new Server(web, factory, client, worker);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(Server server, HttpMethod method, string path, object? body = null, string user = Me)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await server.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        answers.Add(text);
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private static async Task UntilAsync(Func<Task<bool>> done, Func<string> state)
    {
        var end = DateTime.UtcNow + Limit;
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < end, state());
            await Task.Delay(200);
        }
    }

    private async Task<string> SaveAsync(Server server, string url, string user = Me)
    {
        var id = Guid.NewGuid().ToString();
        var (status, _) = await SendAsync(server, HttpMethod.Post, "/api/captures",
            new { schemaVersion = 2, id, url, capturedAt = "2026-12-20T10:00:00.000Z", client = "test/1" }, user);
        Assert.Equal(HttpStatusCode.Created, status);
        await UntilAsync(async () => await LearningsRunsAsync(server, id) > 0, () => $"{url} got no learnings.");
        return id;
    }

    private static async Task<int> LearningsRunsAsync(Server server, string itemId) =>
        (await server.Worker.Services.GetRequiredService<IStepStore>().ListAsync(itemId, CancellationToken.None))
            .Count(s => s.Step == PipelineSteps.Learnings && s.Status == StepStatus.Done);

    private async Task ConnectAsync(Server server)
    {
        microsoft.SignInError = "authorization_pending";
        var (status, body) = await SendAsync(server, HttpMethod.Post, Settings + "/connect");
        Assert.Equal((HttpStatusCode.OK, "signing-in"), (status, body.GetProperty("state").GetString()));
        microsoft.SignInError = null;
        await UntilAsync(async () => (await SendAsync(server, HttpMethod.Get, Settings + "/connect")).Body.GetProperty("state").GetString() == "connected",
            () => "The sign-in did not finish.");
    }

    private Dictionary<string, (string Id, string Text)> Files()
    {
        lock (microsoft.Calls)
        {
            return microsoft.Entries.Where(e => !e.IsFolder)
                .ToDictionary(e => e.Name[..^".md".Length], e => (e.Id, Encoding.UTF8.GetString(e.Content)), StringComparer.OrdinalIgnoreCase);
        }
    }

    private void Write(string name, string words)
    {
        var (id, text) = Files()[name];
        lock (microsoft.Calls)
        {
            microsoft.Edit(id, text + words + "\n");
        }
    }

    private Task SyncUntilAsync(Server server, Func<Dictionary<string, (string Id, string Text)>, bool> done) => UntilAsync(async () =>
    {
        var (status, _) = await SendAsync(server, HttpMethod.Post, Settings + "/sync");
        Assert.Equal(HttpStatusCode.Accepted, status);
        var view = (await SendAsync(server, HttpMethod.Get, Settings)).Body;
        var files = Files();
        return view.GetProperty("notes").GetProperty("waiting").GetInt32() == 0 && view.GetProperty("notes").GetProperty("written").GetInt32() == files.Count
            && Dangling(files).Length == 0 && done(files);
    }, () => "The notes did not reach the expected state: " + string.Join(", ", Files().Keys) + " / " + string.Join(", ", Dangling(Files())) + "\n" + string.Join('\n', logs.Lines.TakeLast(20)));

    private static string LinkNote(Dictionary<string, (string Id, string Text)> files, string itemId) =>
        files.Single(f => f.Value.Text.Contains("squirrel: link\n", StringComparison.Ordinal)
            && f.Value.Text.Contains($"squirrel_id: \"{itemId}\"", StringComparison.Ordinal)).Key;

    private static string[] Dangling(Dictionary<string, (string Id, string Text)> files) =>
    [
        .. files.Where(f => !f.Value.Text.Contains(GoneLine, StringComparison.Ordinal)).SelectMany(f => WikiLink().Matches(f.Value.Text[..f.Value.Text.IndexOf(VaultNote.Line, StringComparison.Ordinal)])
                .Select(m => (Note: f.Key, To: m.Groups[1].Value)))
            .Where(l => !files.ContainsKey(l.To))
            .Select(l => $"{l.Note} -> {l.To}"),
    ];

    [GeneratedRegex(@"\[\[([^\]]+)\]\]")]
    private static partial Regex WikiLink();

    [Fact]
    public async Task A_user_goes_from_connecting_to_a_moved_server_without_losing_own_text()
    {
        learnings.Page("ARTICLE-PAGE", ("Put rules that must never break in code", "gates"));
        learnings.Page("FIRST-REEL", ("Turn important rules into hard gates", "gates"));
        learnings.Page("SECOND-REEL", ("Let code enforce your rules", "gates"));
        learnings.Page("OTHER-PAGE", ("Somebody else keeps a secret recipe", "recipe"));

        var server = await StartAsync("old.key", 1);
        string article, first, second, articleNote, firstNote, secondNote;
        try
        {
            await ConnectAsync(server);
            var theirs = await SaveAsync(server, OtherUrl, Other);
            article = await SaveAsync(server, ArticleUrl);
            first = await SaveAsync(server, FirstReel);
            second = await SaveAsync(server, SecondReel);
            await SyncUntilAsync(server, f => f.Values.Count(v => v.Text.Contains("squirrel: link\n", StringComparison.Ordinal)) == 3
                && f.ContainsKey("gates") && f.ContainsKey("Claude Code"));

            var files = Files();
            articleNote = LinkNote(files, article);
            firstNote = LinkNote(files, first);
            secondNote = LinkNote(files, second);
            Assert.Contains("[[gates]]", files[articleNote].Text);
            Assert.Contains("[[Claude Code]]", files[articleNote].Text);
            Assert.DoesNotContain(files.Values, v => v.Text.Contains(theirs, StringComparison.Ordinal)
                || v.Text.Contains("somebody-else", StringComparison.Ordinal) || v.Text.Contains("secret recipe", StringComparison.Ordinal));

            Write(articleNote, Words);
            Write(secondNote, MoreWords);
            learnings.Page("ARTICLE-PAGE", ("Write the check before the rule", "checks"));
            var (rerun, _) = await SendAsync(server, HttpMethod.Post, $"/api/captures/{article}/reprocess", new { fromStep = PipelineSteps.Learnings });
            Assert.Equal(HttpStatusCode.Accepted, rerun);
            await SyncUntilAsync(server, f => f[articleNote].Text.Contains("[[Write the check before the rule]]", StringComparison.Ordinal));
            Assert.EndsWith(Words + "\n", Files()[articleNote].Text);

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(server, HttpMethod.Delete, $"/api/captures/{first}")).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(server, HttpMethod.Delete, $"/api/captures/{second}")).Status);
            await SyncUntilAsync(server, f => !f.ContainsKey(firstNote)
                && f[secondNote].Text.Contains(GoneLine + " link.", StringComparison.Ordinal));
            Assert.EndsWith(MoreWords + "\n", Files()[secondNote].Text);
        }
        finally
        {
            await server.DisposeAsync();
        }

        await using (var db = new NpgsqlConnection(connectionString))
        {
            await db.OpenAsync();
            await AssertNoSecretInDatabaseAsync(db);
            await using var move = new NpgsqlCommand("DELETE FROM onedrive_connections", db);
            Assert.Equal(1, await move.ExecuteNonQueryAsync());
        }

        var before = Files();
        server = await StartAsync("new.key", 2);
        try
        {
            Assert.Equal("not-connected", (await SendAsync(server, HttpMethod.Get, Settings)).Body.GetProperty("state").GetString());
            await ConnectAsync(server);
            var later = await SaveAsync(server, "https://example.com/after-the-move");
            await SyncUntilAsync(server, f => f.Values.Any(v => v.Text.Contains(later, StringComparison.Ordinal)));

            var after = Files();
            Assert.Equal(before[articleNote].Id, after[articleNote].Id);
            Assert.Equal(before[secondNote].Id, after[secondNote].Id);
            Assert.EndsWith(Words + "\n", after[articleNote].Text);
            Assert.Equal(before[secondNote].Text, after[secondNote].Text);
            Assert.DoesNotContain(after.Keys, name => name.EndsWith(" (2)", StringComparison.Ordinal));
            Assert.Equal(2, after.Values.Count(v => v.Text.Contains("squirrel: link\n", StringComparison.Ordinal) && !v.Text.Contains(GoneLine, StringComparison.Ordinal)));
        }
        finally
        {
            await server.DisposeAsync();
        }

        var everywhere = string.Join('\n', answers.Concat(logs.Lines).Concat(Files().Values.Select(v => v.Text)));
        Assert.NotEmpty(microsoft.Secrets);
        Assert.All(microsoft.Secrets.Where(s => !answers.Any(a => a.Contains($"\"userCode\":\"M.C5_user!{s}\"", StringComparison.Ordinal))),
            secret => Assert.DoesNotContain(secret, everywhere));
    }

    private async Task AssertNoSecretInDatabaseAsync(NpgsqlConnection db)
    {
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname = 'public'", db))
        await using (var reader = await list.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            await using var rows = new NpgsqlCommand($"SELECT coalesce(string_agg(t::text, ' '), '') FROM \"{table}\" t", db);
            var text = (string)(await rows.ExecuteScalarAsync())!;
            Assert.All(microsoft.Secrets, secret =>
            {
                Assert.DoesNotContain(secret, text);
                Assert.DoesNotContain(Convert.ToHexStringLower(Encoding.UTF8.GetBytes(secret)), text);
            });
        }
    }
}
