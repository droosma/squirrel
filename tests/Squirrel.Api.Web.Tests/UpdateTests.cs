using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>GET and POST /api/update (capture contract v20, and the steps of v40).</summary>
public sealed class UpdateTests : IDisposable
{
    private const string Admin = "github:42";
    private const string Plain = "github:43";

    private readonly string root = Directory.CreateTempSubdirectory("squirrel-update-").FullName;
    private readonly FakeGitHub gitHub = new();
    private readonly MovingClock clock = new();
    private readonly List<IDisposable> hosts = [];

    private string Requests => Path.Combine(root, "requests");
    private string StateFile => Path.Combine(root, "update-state.json");
    private string Proc => Path.Combine(root, "proc");

    private string Changelog => Path.Combine(root, "CHANGELOG.md");

    public UpdateTests()
    {
        Directory.CreateDirectory(Requests);
        File.WriteAllText(Path.Combine(root, "VERSION"), "0.23.0\n");
    }

    public void Dispose()
    {
        hosts.ForEach(h => h.Dispose());
        Directory.Delete(root, recursive: true);
    }

    private HttpClient Start(string? requests = null)
    {
        var factory = new WebHostFactory("Development", true,
        [
            ("Auth:AllowedUsers", $"{Admin},{Plain}"),
            ("Requests:Folder", requests ?? Requests),
            ("Update:VersionFile", Path.Combine(root, "VERSION")),
            ("Update:StateFile", StateFile),
            ("Update:ProcFolder", Proc),
        ]);
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(UpdateEndpoints.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => gitHub);
            services.AddSingleton<TimeProvider>(clock);
        }));
        hosts.Add(host);
        hosts.Add(factory);
        return host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    private static async Task<(HttpStatusCode Status, string Body)> Send(HttpClient client, HttpMethod method, string? user = Admin, string? origin = null)
    {
        var request = new HttpRequestMessage(method, "/api/update");
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> Get(HttpClient client)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/update");
        request.Headers.Add(WebHostFactory.TestUserHeader, Admin);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private static string? Text(JsonElement view, string name) => view.GetProperty(name).GetString();

    private static async Task AssertError(HttpClient client, HttpStatusCode expected, string code)
    {
        var (status, body) = await Send(client, HttpMethod.Post);
        Assert.Equal(expected, status);
        Assert.Equal(code, Text(JsonDocument.Parse(body).RootElement, "error"));
    }

    private void WriteState(string state, int pid = 100, long start = 5000, string? message = null) =>
        File.WriteAllText(StateFile, JsonSerializer.Serialize(new { state, from = "0.23.0", to = "0.24.0", time = "2026-12-26T12:00:00Z", message, pid, start }));

    private void WriteProcess(int pid, long start)
    {
        Directory.CreateDirectory(Path.Combine(Proc, pid.ToString()));
        File.WriteAllText(Path.Combine(Proc, pid.ToString(), "stat"), $"{pid} (squirrel sh)) S {string.Join(' ', Enumerable.Repeat("1", 18))} {start} 9 9\n");
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Only_an_admin_reaches_the_update_routes(string method)
    {
        var client = Start();

        Assert.Equal((HttpStatusCode.Unauthorized, ""), await Send(client, new HttpMethod(method), null));
        Assert.Equal((HttpStatusCode.Forbidden, ""), await Send(client, new HttpMethod(method), Plain));
        Assert.Empty(gitHub.Asked);
        Assert.Empty(Directory.GetFiles(Requests));
    }

    [Fact]
    public async Task A_cross_site_start_is_refused()
    {
        var client = Start();

        var (status, body) = await Send(client, HttpMethod.Post, origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("forbidden-origin", body);
        Assert.Empty(Directory.GetFiles(Requests));
    }

    [Fact]
    public async Task Github_is_asked_only_when_an_admin_opens_the_page_and_at_most_once_an_hour()
    {
        var client = Start();
        await client.GetAsync("/version.json");
        Assert.Empty(gitHub.Asked);

        await Get(client);
        await Get(client);
        clock.Advance(TimeSpan.FromMinutes(59));
        await Get(client);
        Assert.Equal(["HEAD https://github.com/droosma/squirrel/releases/latest"], gitHub.Asked);

        clock.Advance(TimeSpan.FromMinutes(2));
        await Get(client);
        Assert.Equal(2, gitHub.Asked.Count);
    }

    [Fact]
    public async Task A_newer_release_is_offered()
    {
        var view = await Get(Start());

        Assert.Equal("0.23.0", Text(view, "current"));
        Assert.Equal("0.24.0", Text(view, "latest"));
        Assert.True(view.GetProperty("available").GetBoolean());
        Assert.Equal("https://github.com/droosma/squirrel/releases/tag/v0.24.0", Text(view, "notesUrl"));
        Assert.Equal("idle", Text(view, "state"));
        Assert.Equal(JsonValueKind.Null, view.GetProperty("message").ValueKind);
    }

    [Theory]
    [InlineData("v0.23.0")]
    [InlineData("v0.22.9")]
    [InlineData("v0.9.0")]
    [InlineData("v0.24.0-rc1")]
    [InlineData("nightly")]
    public async Task A_release_that_is_not_newer_is_not_offered(string tag)
    {
        gitHub.Answer = () => FakeGitHub.Release(tag);
        var client = Start();

        Assert.False((await Get(client)).GetProperty("available").GetBoolean());
        await AssertError(client, HttpStatusCode.Conflict, "already-current");
        Assert.Empty(Directory.GetFiles(Requests));
    }

    public static TheoryData<string> Failures => ["403", "429", "500", "timeout", "no-release", "no-version", "pre-release", "no-location", "offline"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task The_page_works_without_github(string failure)
    {
        gitHub.Answer = () => failure switch
        {
            "403" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            "429" => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(5)) } },
            "500" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            "timeout" => throw new TaskCanceledException(),
            "offline" => throw new HttpRequestException(),
            "no-release" => FakeGitHub.Redirect("https://github.com/droosma/squirrel/releases"),
            "no-version" => FakeGitHub.Release("nightly"),
            "pre-release" => FakeGitHub.Release("v0.24.0-rc1"),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        };

        var view = await Get(Start());

        Assert.Equal(JsonValueKind.Null, view.GetProperty("latest").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("notesUrl").ValueKind);
        Assert.False(view.GetProperty("available").GetBoolean());
    }

    [Fact]
    public void The_client_of_the_releases_does_not_follow_the_redirect()
    {
        using var factory = new WebHostFactory("Development", true);
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(UpdateEndpoints.HttpClientName);

        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }

    [Fact]
    public async Task A_start_leaves_one_empty_request_and_a_second_is_refused()
    {
        var client = Start();

        var (status, body) = await Send(client, HttpMethod.Post);

        Assert.Equal(HttpStatusCode.Accepted, status);
        var view = JsonDocument.Parse(body).RootElement;
        Assert.Equal(("running", "0.23.0", "0.24.0"), (Text(view, "state"), Text(view, "from"), Text(view, "to")));
        var file = Assert.Single(Directory.GetFiles(Requests));
        Assert.Equal("update", Path.GetFileName(file));
        Assert.Equal(0, new FileInfo(file).Length);
        Assert.Equal("running", Text(await Get(client), "state"));
        await AssertError(client, HttpStatusCode.Conflict, "update-running");
        Assert.Single(Directory.GetFiles(Requests));
    }

    [Theory]
    [InlineData("done", null)]
    [InlineData("failed", "release 0.24.0 is not healthy")]
    public async Task The_end_of_an_update_is_shown(string state, string? message)
    {
        WriteState(state, message: message);

        var view = await Get(Start());

        Assert.Equal((state, "0.23.0", "0.24.0", message), (Text(view, "state"), Text(view, "from"), Text(view, "to"), Text(view, "message")));
    }

    [Fact]
    public async Task A_running_update_counts_while_its_process_lives()
    {
        WriteState("running");
        WriteProcess(100, 5000);
        var client = Start();

        Assert.Equal("running", Text(await Get(client), "state"));
        await AssertError(client, HttpStatusCode.Conflict, "update-running");
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 6000)]
    public async Task A_running_update_without_its_process_has_failed(bool processExists, long start)
    {
        WriteState("running");
        if (processExists)
        {
            WriteProcess(100, start);
        }

        var client = Start();
        var view = await Get(client);

        Assert.Equal("failed", Text(view, "state"));
        Assert.Equal("The update stopped before its end.", Text(view, "message"));
        Assert.Equal(HttpStatusCode.Accepted, (await Send(client, HttpMethod.Post)).Status);
    }

    [Fact]
    public async Task A_broken_state_file_is_ignored()
    {
        File.WriteAllText(StateFile, "{");

        Assert.Equal("idle", Text(await Get(Start()), "state"));
    }

    [Fact]
    public async Task Without_the_request_folder_no_update_is_offered_or_started()
    {
        var client = Start(Path.Combine(root, "missing"));

        var view = await Get(client);

        Assert.False(view.GetProperty("available").GetBoolean());
        Assert.Empty(gitHub.Asked);
        await AssertError(client, HttpStatusCode.ServiceUnavailable, "not-supported");
    }

    [Fact]
    public async Task Without_a_version_file_no_update_is_started()
    {
        File.Delete(Path.Combine(root, "VERSION"));
        var client = Start();

        Assert.Equal(JsonValueKind.Null, (await Get(client)).GetProperty("current").ValueKind);
        await AssertError(client, HttpStatusCode.ServiceUnavailable, "not-supported");
    }

    [Fact]
    public async Task A_request_that_cannot_be_written_is_not_accepted()
    {
        Directory.CreateDirectory(Path.Combine(Requests, "update"));

        await AssertError(Start(), HttpStatusCode.ServiceUnavailable, "not-supported");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task The_current_version_is_the_VERSION_file_of_the_release_folder(string? configured)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "..", "VERSION");
        File.WriteAllText(file, "9.8.7\n");
        try
        {
            (string, string?)[] settings = [("Requests:Folder", Requests), ("Update:StateFile", StateFile)];
            var factory = new WebHostFactory("Development", true, configured is null ? settings : [.. settings, ("Update:VersionFile", configured)]);
            var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddHttpClient(UpdateEndpoints.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => gitHub)));
            hosts.Add(host);
            hosts.Add(factory);
            var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

            Assert.Equal("9.8.7", Text(await Get(client), "current"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    private void WriteSteps(string state, string step, long? bytes = null, long? size = null) =>
        File.WriteAllText(StateFile, JsonSerializer.Serialize(new
        {
            state,
            from = "0.23.0",
            to = "0.24.0",
            time = "2026-12-30T10:00:09Z",
            message = (string?)null,
            pid = 100,
            start = 5000,
            startedAt = "2026-12-30T10:00:00Z",
            step,
            stepAt = "2026-12-30T10:00:05Z",
            steps = new[] { new { step = "download", at = "2026-12-30T10:00:00Z" }, new { step, at = "2026-12-30T10:00:05Z" } },
            bytes,
            size,
        }));

    private static void AssertNull(JsonElement view, params string[] names) =>
        Assert.All(names, name => Assert.Equal(JsonValueKind.Null, view.GetProperty(name).ValueKind));

    [Theory]
    [InlineData("verify")]
    [InlineData("a-step-of-a-later-release")]
    public async Task The_step_of_a_running_update_is_passed_on(string step)
    {
        WriteSteps("running", step);
        WriteProcess(100, 5000);

        var view = await Get(Start());

        Assert.Equal((step, "2026-12-30T10:00:05Z", "2026-12-30T10:00:00Z"), (Text(view, "step"), Text(view, "stepAt"), Text(view, "startedAt")));
        Assert.Equal(["download", step], view.GetProperty("steps").EnumerateArray().Select(entry => Text(entry, "step")));
        Assert.Equal("2026-12-30T10:00:00Z", Text(view.GetProperty("steps")[0], "at"));
        AssertNull(view, "progress", "size");
    }

    [Theory]
    [InlineData(24L, 96L, 0.25)]
    [InlineData(200L, 96L, 1.0)]
    public async Task The_download_says_how_far_it_is(long bytes, long size, double progress)
    {
        WriteSteps("running", "download", bytes, size);
        WriteProcess(100, 5000);

        var view = await Get(Start());

        Assert.Equal(progress, view.GetProperty("progress").GetDouble());
        Assert.Equal(size, view.GetProperty("size").GetInt64());
    }

    [Theory]
    [InlineData("download", 24L, null)]
    [InlineData("download", 24L, 0L)]
    [InlineData("download", null, 96L)]
    [InlineData("verify", 24L, 96L)]
    public async Task Progress_is_null_when_it_is_not_known(string step, long? bytes, long? size)
    {
        WriteSteps("running", step, bytes, size);
        WriteProcess(100, 5000);

        AssertNull(await Get(Start()), "progress", "size");
    }

    [Fact]
    public async Task A_failed_and_a_stopped_update_keep_their_step()
    {
        WriteSteps("failed", "backup");
        Assert.Equal(("failed", "backup"), (Text(await Get(Start()), "state"), Text(await Get(Start()), "step")));

        WriteSteps("running", "download", 24, 96);
        var stopped = await Get(Start());
        Assert.Equal(("failed", "download"), (Text(stopped, "state"), Text(stopped, "step")));
        AssertNull(stopped, "progress", "size");
    }

    [Fact]
    public async Task A_state_without_steps_from_an_older_script_has_none()
    {
        WriteState("running");
        WriteProcess(100, 5000);

        var view = await Get(Start());

        Assert.Equal("running", Text(view, "state"));
        AssertNull(view, "step", "stepAt", "startedAt", "progress", "size", "steps");
    }

    [Fact]
    public async Task Half_a_state_file_is_ignored()
    {
        WriteSteps("running", "download", 24, 96);
        var whole = File.ReadAllText(StateFile);
        File.WriteAllText(StateFile, whole[..(whole.Length / 2)]);

        var view = await Get(Start());

        Assert.Equal("idle", Text(view, "state"));
        AssertNull(view, "step", "steps");
    }

    [Fact]
    public async Task A_request_that_waits_shows_no_step_of_the_update_before()
    {
        WriteSteps("done", "check");
        var client = Start();

        var (_, body) = await Send(client, HttpMethod.Post);

        AssertNull(JsonDocument.Parse(body).RootElement, "step", "stepAt", "startedAt", "progress", "size", "steps");
        AssertNull(await Get(client), "step", "steps");
    }

    private async Task<List<string>> News(string section)
    {
        File.WriteAllText(Changelog, $"# Changelog\n\n## [Unreleased]\n\nNot out.\n\n## [0.23.0] - 2026-12-30\n\n{section}\n## [0.22.0]\n\nOlder.\n");
        return (await Get(Start())).GetProperty("news").EnumerateArray().Select(line => line.GetString()!).ToList();
    }

    [Theory]
    [InlineData("One sentence.", new[] { "One sentence." })]
    [InlineData("One. Two! Three?", new[] { "One.", "Two!", "Three?" })]
    [InlineData("One. Two. Three. Four. Five.", new[] { "One.", "Two.", "Three." })]
    [InlineData("Version 0.30.0 is out, e.g. Docker and i.e. Proxmox. 2 things are new.", new[] { "Version 0.30.0 is out, e.g. Docker and i.e. Proxmox.", "2 things are new." })]
    [InlineData("It says \"Done.\" (Then it stops.) The end.", new[] { "It says \"Done.\"", "(Then it stops.)", "The end." })]
    [InlineData("Squirrel now [shows](https://example.com) **each** `step` (#1171).\r\nA line that\r\ngoes on ([#2](https://example.com/2)).\r\n\r\nA second paragraph.", new[] { "Squirrel now shows each step.", "A line that goes on." })]
    public async Task The_news_are_the_sentences_of_the_opening_text(string opening, string[] news) =>
        Assert.Equal(news, await News($"{opening}\n\n### Added\n\n- A tool for developers.\n"));

    [Fact]
    public async Task A_long_sentence_stays_whole()
    {
        var sentence = $"A {new string('x', 300)}.";

        Assert.Equal([sentence], await News($"{sentence}\n"));
    }

    [Theory]
    [InlineData("### Added\n\n- You see `how far` it is. More about it.\n- Second.\n\n### Fixed\n\n- A fix that\n  goes on. (#3)\n", new[] { "You see how far it is.", "A fix that goes on." })]
    [InlineData("### Changed\n\n- Other.\n\n### Fixed\n\n- A fix.\n- Second.\n", new[] { "A fix." })]
    [InlineData("- A list at the start.\n\n### Added\n\n- New.\n- Second.\n", new[] { "New." })]
    public async Task Notes_without_an_opening_text_give_the_first_entry_of_added_and_of_fixed(string section, string[] news) =>
        Assert.Equal(news, await News(section));

    [Fact]
    public async Task The_news_of_v0_30_0_are_its_opening_text_only()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Squirrel.slnx")))
        {
            folder = folder.Parent!;
        }

        File.Copy(Path.Combine(folder.FullName, "CHANGELOG.md"), Changelog);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Changelog)!, "VERSION"), "0.30.0\n");

        var news = (await Get(Start())).GetProperty("news").EnumerateArray().Select(line => line.GetString()!).ToList();

        Assert.Equal(["Books and tools stand in the order of the reel, summaries know what is on the screen, and Squirrel keeps a clean version of each article, the base of the speed reader that comes next."], news);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("## [0.22.0]\n\nOlder.\n")]
    [InlineData("## [0.23.0]\n\n### Added\n\n## [0.22.0]\n\nOlder.\n")]
    [InlineData("## [0.23.0]\n\n### Changed\n\n- Only this.\n")]
    public async Task A_release_without_notes_has_no_news(string? changelog)
    {
        if (changelog is not null)
        {
            File.WriteAllText(Changelog, changelog);
        }

        AssertNull(await Get(Start()), "news");
    }

    [Fact]
    public void The_web_host_and_the_root_script_use_the_same_request_and_state_file()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Squirrel.slnx")))
        {
            folder = folder.Parent!;
        }

        var script = File.ReadAllText(Path.Combine(folder.FullName, "deploy", "proxmox", "install", "squirrel.sh"));

        Assert.Contains($"\nUPDATE_STATE={UpdateEndpoints.DefaultStateFile}\n", script);
        Assert.Contains($"\n            {UpdateEndpoints.Request})\n", script);
    }


    private sealed class FakeGitHub : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        public Func<HttpResponseMessage> Answer { get; set; } = () => Release("v0.24.0");

        public static HttpResponseMessage Redirect(string location) =>
            new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

        public static HttpResponseMessage Release(string tag) => Redirect($"https://github.com/droosma/squirrel/releases/tag/{tag}");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
            return Task.FromResult(Answer());
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}

internal sealed class MovingClock : TimeProvider
{
    private TimeSpan offset;

    public void Advance(TimeSpan by) => offset += by;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
}
