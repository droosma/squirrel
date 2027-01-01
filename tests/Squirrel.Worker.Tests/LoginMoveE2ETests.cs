using System.Net;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Adapters.Tests;
using Squirrel.Api.Web;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;
using Xunit.Abstractions;

namespace Squirrel.Tests;

/// <summary>
/// A user moves from GitHub to Microsoft on the real web host and the real worker with Postgres, over an export and an import.
/// GitHub, Microsoft, Claude Code and the page fetch are stand-ins.
/// </summary>
[Trait("Backend", "Postgres")]
public sealed class LoginMoveE2ETests(ITestOutputHelper output) : IAsyncLifetime, IDisposable
{
    private const string ClientId = "11111111-1111-1111-1111-111111111111";
    private const string ObjectId = "00000000-0000-0000-0000-000000000001";
    private const string MicrosoftUser = MicrosoftAccounts.PersonalTenant + ":" + ObjectId;
    private static readonly ItemOwner GitHubOwner = new("github", "42");
    private static readonly ItemOwner MicrosoftOwner = new("aad", MicrosoftUser);
    private static readonly ItemOwner Bystander = new("github", "43");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);

    private readonly TempFolder keys = new("login-move");
    private readonly FakeMicrosoft oneDrive = new();
    private readonly FakeMicrosoftSignIn signIn = new(ClientId, ObjectId);
    private readonly LearningCli learnings = new();
    private string database = null!;

    public async Task InitializeAsync()
    {
        database = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(database).CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await File.WriteAllBytesAsync(KeyFile, new byte[32]);
    }

    // xUnit calls this also when InitializeAsync fails, and then does not call DisposeAsync (#1283).
    public void Dispose() => keys.Dispose();

    public Task DisposeAsync()
    {
        signIn.Dispose();
        return Task.CompletedTask;
    }

    private string KeyFile => Path.Combine(keys.FullName, "settings.key");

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
                : new { summary = "Rules belong in code.", title = "A page", tags = new[] { "ai" } }));
        }
    }

    private sealed class Server(IAsyncDisposable[] web, WebApplicationFactory<Program> host, IHost worker) : IAsyncDisposable
    {
        public HttpClient Browser() =>
            host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

        public async ValueTask DisposeAsync()
        {
            await worker.StopAsync();
            worker.Dispose();
            foreach (var part in web)
            {
                await part.DisposeAsync();
            }
        }
    }

    private async Task<Server> StartAsync()
    {
        (string, string?)[] shared =
        [
            ("Store:Provider", "Postgres"), ("Queue:Provider", "Postgres"), ("Postgres:ConnectionString", database),
            ("OneDrive:ClientId", "client"), ("Settings:KeyFile", KeyFile), ("Auth:Owner", "github:42"), ("Knowledge:Owner", "github:42"),
        ];
        var factory = new WebHostFactory("Development", false,
        [
            .. shared, ("Auth:AllowedUsers", $"github:42,github:43,aad:{MicrosoftUser}"),
            ("Auth:GitHub:ClientId", "id"), ("Auth:GitHub:ClientSecret", "secret"),
            ("Auth:Microsoft:ClientId", ClientId), ("Auth:Microsoft:ClientSecret", "secret"), ("Auth:Microsoft:Accounts", "personal"),
        ]);
        var web = factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.PostConfigure<GitHubAuthenticationOptions>("github", o => o.Backchannel = new HttpClient(new FakeGitHub()));
            services.Configure<OpenIdConnectOptions>("aad", o => o.BackchannelHttpHandler = signIn);
            services.AddKeyedSingleton<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey, oneDrive);
        }));
        _ = web.Server;

        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(shared.Concat([("Worker:PollInterval", "00:00:00.050"), ("Media:Enabled", "false")])
            .ToDictionary(p => p.Item1, p => p.Item2));
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(new Claude(learnings)));
        builder.Services.AddKeyedSingleton<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey, oneDrive);
        ServiceDescriptor Fake(string step) =>
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(step, "Fake" + step, _ => StepOutcome.Done([])));
        var fakes = new[]
        {
            ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Fetch, "FakeFetch", c =>
            {
                var marker = c.Item.Url[(c.Item.Url.LastIndexOf('/') + 1)..];
                c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", ReadabilityExtractTests.Article(marker + " " + ReadabilityExtractTests.ArticleText));
                return StepOutcome.Done([]);
            })),
            Fake(PipelineSteps.Links), Fake(PipelineSteps.Follow), Fake(PipelineSteps.Confirm),
        };
        foreach (var fake in fakes.Reverse())
        {
            builder.Services.Insert(0, fake);
        }

        var worker = builder.Build();
        await worker.StartAsync();
        return new Server([web, factory], web, worker);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient browser, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body ?? new { }), Encoding.UTF8, "application/json");
        }

        using var response = await browser.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> GetAsync(HttpClient browser, string path)
    {
        var (status, body) = await SendAsync(browser, HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    /// <summary>Follows the challenge of a sign-in and comes back from the stand-in of the provider.</summary>
    private static async Task<string> ReturnFromProviderAsync(HttpClient browser, string url)
    {
        var challenge = await browser.GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var to = challenge.Headers.Location!;
        var query = QueryHelpers.ParseQuery(to.Query);
        var state = Uri.EscapeDataString(query["state"].ToString());
        HttpResponseMessage response;
        if (to.Host == "github.com")
        {
            response = await browser.GetAsync($"/signin-github?code=42&state={state}");
        }
        else
        {
            var code = $"{MicrosoftAccounts.PersonalTenant}|{query["nonce"]}";
            response = query["response_mode"] == "query"
                ? await browser.GetAsync($"/signin-oidc?code={Uri.EscapeDataString(code)}&state={state}")
                : await browser.PostAsync("/signin-oidc", new FormUrlEncodedContent(
                    new Dictionary<string, string> { ["code"] = code, ["state"] = query["state"].ToString() }));
        }

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    private static async Task<HttpClient> SignInAsync(Server server, string provider)
    {
        var browser = server.Browser();
        Assert.Equal("/", await ReturnFromProviderAsync(browser, $"/.auth/login/{provider}"));
        return browser;
    }

    private async Task<HttpClient> BystanderAsync(Server server)
    {
        var browser = server.Browser();
        var challenge = await browser.GetAsync("/.auth/login/github");
        var state = Uri.EscapeDataString(QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString());
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync($"/signin-github?code=43&state={state}")).StatusCode);
        return browser;
    }

    private static async Task UntilAsync(Func<Task<bool>> done, string failure)
    {
        var end = DateTime.UtcNow + Limit;
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < end, failure);
            await Task.Delay(200);
        }
    }

    private async Task<string> FillAsync(HttpClient browser, string marker)
    {
        learnings.Page(marker, ($"Keep the rule of {marker} in code", "gates"));
        var id = Guid.NewGuid().ToString();
        var (saved, _) = await SendAsync(browser, HttpMethod.Post, "/api/captures",
            new { schemaVersion = 2, id, url = "https://example.com/" + marker, capturedAt = "2026-12-20T10:00:00.000Z", client = "test/1" });
        Assert.Equal(HttpStatusCode.Created, saved);
        await UntilAsync(async () => (await GetAsync(browser, "/api/learnings")).Contains(marker, StringComparison.Ordinal), marker + " got no learnings.");

        var (research, text) = await SendAsync(browser, HttpMethod.Post, "/api/research", new { question = $"What about {marker}?", web = false });
        Assert.True(research == HttpStatusCode.Accepted, text);
        var (token, tokenText) = await SendAsync(browser, HttpMethod.Post, "/api/tokens", new { name = marker });
        Assert.True(token == HttpStatusCode.Created, tokenText);

        var (connect, _) = await SendAsync(browser, HttpMethod.Post, "/api/settings/onedrive/connect");
        Assert.Equal(HttpStatusCode.OK, connect);
        await UntilAsync(async () => (await GetAsync(browser, "/api/settings/onedrive/connect")).Contains("\"connected\"", StringComparison.Ordinal),
            "The OneDrive sign-in did not finish.");
        await SendAsync(browser, HttpMethod.Post, "/api/settings/onedrive/sync");
        await UntilAsync(async () =>
        {
            using var view = JsonDocument.Parse(await GetAsync(browser, "/api/settings/onedrive"));
            var notes = view.RootElement.GetProperty("notes");
            return notes.GetProperty("waiting").GetInt32() == 0 && notes.GetProperty("written").GetInt32() > 0;
        }, "No notes were written.");
        return id;
    }

    private sealed record Counts(long Links, long Topics, long Learnings, long Researches, long Tokens, long OneDrive);

    private async Task<Counts> CountAsync(string moment, ItemOwner owner)
    {
        await using var db = new NpgsqlConnection(database);
        await db.OpenAsync();
        async Task<long> Of(string table, string prefix)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {table} WHERE {prefix}provider = @p AND {prefix}user_id = @u", db);
            count.Parameters.AddWithValue("p", owner.Provider);
            count.Parameters.AddWithValue("u", owner.UserId);
            return (long)(await count.ExecuteScalarAsync())!;
        }

        var counts = new Counts(await Of("captures", "owner_"), await Of("topics", ""), await Of("learnings", "owner_"),
            await Of("researches", "owner_"), await Of("access_tokens", ""), await Of("onedrive_connections", "owner_"));
        output.WriteLine($"{moment}: {owner.Provider}:{owner.UserId} {counts}");
        return counts;
    }

    private async Task<JsonElement> MeAsync(string moment, HttpClient browser)
    {
        var body = await GetAsync(browser, "/.auth/me");
        output.WriteLine($"{moment}: /.auth/me {body}");
        using var me = JsonDocument.Parse(body);
        return me.RootElement.GetProperty("clientPrincipal").Clone();
    }

    private async Task AssertIsTheMovedUserAsync(string moment, HttpClient browser, params string[] ids)
    {
        var me = await MeAsync(moment, browser);
        Assert.Equal(("github", "42", "aad"),
            (me.GetProperty("identityProvider").GetString(), me.GetProperty("userId").GetString(), me.GetProperty("login").GetProperty("provider").GetString()));
        Assert.Contains("admin", me.GetProperty("userRoles").EnumerateArray().Select(r => r.GetString()));
        var links = await GetAsync(browser, "/api/captures");
        Assert.All(ids, id => Assert.Contains(id, links));
    }

    [Fact]
    public async Task A_user_moves_from_GitHub_to_Microsoft_over_an_export_and_import()
    {
        string mine, theirs, others;
        var server = await StartAsync();
        try
        {
            var gitHub = await SignInAsync(server, "github");
            var microsoft = await SignInAsync(server, "aad");
            var bystander = await BystanderAsync(server);
            mine = await FillAsync(gitHub, "from-github");
            theirs = await FillAsync(microsoft, "from-microsoft");
            others = await FillAsync(bystander, "from-bystander");
            var first = await CountAsync("before the merge", GitHubOwner);
            var second = await CountAsync("before the merge", MicrosoftOwner);
            var untouched = await CountAsync("before the merge", Bystander);
            Assert.Equal(new Counts(1, 2, 1, 1, 1, 1), second);
            await MeAsync("GitHub before the move", gitHub);
            await MeAsync("Microsoft before the move", microsoft);

            var (started, url) = await SendAsync(gitHub, HttpMethod.Post, "/api/logins/aad");
            Assert.Equal(HttpStatusCode.OK, started);
            using var add = JsonDocument.Parse(url);
            Assert.Equal("/settings.html?login=offer#logins", await ReturnFromProviderAsync(gitHub, add.RootElement.GetProperty("url").GetString()!));
            using var offer = JsonDocument.Parse(await GetAsync(gitHub, "/api/logins/merge"));
            Assert.Equal(1, offer.RootElement.GetProperty("items").GetInt32());
            var (merged, mergedBody) = await SendAsync(gitHub, HttpMethod.Post, "/api/logins/merge");
            Assert.Equal((HttpStatusCode.OK, "{\"items\":1}"), (merged, mergedBody));

            var after = await CountAsync("after the merge", GitHubOwner);
            Assert.Equal(new Counts(0, 0, 0, 0, 0, 0), await CountAsync("after the merge", MicrosoftOwner));
            Assert.Equal(first.Topics + second.Topics - 1, after.Topics);
            Assert.Equal((first.Links + second.Links, first.Learnings + second.Learnings, first.Researches + second.Researches, first.Tokens + second.Tokens, 1L),
                (after.Links, after.Learnings, after.Researches, after.Tokens, after.OneDrive));
            Assert.Equal(untouched, await CountAsync("after the merge", Bystander));
            await AssertIsTheMovedUserAsync("the open Microsoft session after the merge", microsoft, mine, theirs);

            var again = await SignInAsync(server, "aad");
            await AssertIsTheMovedUserAsync("a new Microsoft sign-in", again, mine, theirs);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(again, HttpMethod.Delete, "/api/logins/github")).Status);
            var asked = await SignInAsync(server, "aad?again=1");
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(asked, HttpMethod.Delete, "/api/logins/github")).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(gitHub, HttpMethod.Get, "/api/captures")).Status);
            var removed = await SignInAsync(server, "github");
            Assert.True((await MeAsync("GitHub after its removal", removed)).GetProperty("login").GetProperty("removed").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(removed, HttpMethod.Get, "/api/captures")).Status);
            Assert.Contains(others, await GetAsync(bystander, "/api/captures"));
            Assert.DoesNotContain(mine, await GetAsync(bystander, "/api/captures"));
        }
        finally
        {
            await server.DisposeAsync();
        }

        var exported = await CountAsync("before the export", GitHubOwner);
        database = await TestServers.ExportAndImportPostgresDatabaseAsync(database);
        Assert.Equal(exported with { OneDrive = 0 }, await CountAsync("after the import", GitHubOwner));

        server = await StartAsync();
        try
        {
            var microsoft = await SignInAsync(server, "aad");
            await AssertIsTheMovedUserAsync("Microsoft on the imported server", microsoft, mine, theirs);
            Assert.DoesNotContain(others, await GetAsync(microsoft, "/api/captures"));
            var gitHub = await SignInAsync(server, "github");
            await MeAsync("GitHub on the imported server", gitHub);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(gitHub, HttpMethod.Get, "/api/captures")).Status);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }
}
