using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>Export and import through the app (capture contract v21, D882).</summary>
public sealed class TransferTests : IDisposable
{
    private const string Admin = "github:42";
    private const string Plain = "github:43";
    private const string Password = "correct-horse-882";

    private readonly TempFolder rootFolder = new("transfer");
    private string root => rootFolder.FullName;
    private readonly MovingClock clock = new();
    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");
    private readonly LogLines log = new();
    private readonly FixedDisk disk = new();
    private readonly BodySize bodySize = new();
    private readonly List<IDisposable> disposables = [];

    private string Requests => Path.Combine(root, "requests");
    private string Folder => Path.Combine(root, "transfer");
    private string States => Path.Combine(root, "state");
    private string Proc => Path.Combine(root, "proc");
    private string ExportFile => Path.Combine(Folder, "export.squirrel");
    private string ImportFile => Path.Combine(Folder, "import.squirrel");

    public TransferTests()
    {
        foreach (var folder in new[] { Requests, Folder, States })
        {
            Directory.CreateDirectory(folder);
        }

        File.WriteAllBytes(keyFile, new byte[32]);
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow());
    }

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }

        keyFolder.Dispose();
        rootFolder.Dispose();
    }

    private WebApplicationFactory<Program> Host(bool withUsers = true, string? requests = null, long maxUpload = 100)
    {
        var factory = new WebHostFactory("Development", true,
            ("Auth:AllowedUsers", withUsers ? $"{Admin},{Plain}" : ""), ("Settings:KeyFile", keyFile),
            ("Requests:Folder", requests ?? Requests), ("Transfer:Folder", Folder), ("Transfer:StateFolder", States),
            ("Transfer:MaxUploadBytes", maxUpload.ToString()), ("Update:ProcFolder", Proc));
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(bodySize);
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<TransferDisk>(disk);
            services.AddSingleton<ILoggerProvider>(log);
        }));
        disposables.Add(factory);
        disposables.Add(host);
        return host;
    }

    private HttpClient Client(WebApplicationFactory<Program> host, string baseAddress = "https://localhost")
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(baseAddress),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        disposables.Add(client);
        return client;
    }

    private static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Send(
        HttpClient client, HttpMethod method, string path, string? user = null, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static StringContent PasswordBody(string password = Password) => Json(JsonSerializer.Serialize(new { password }));

    private static ByteArrayContent File_(int length)
    {
        var content = new ByteArrayContent(new byte[length]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private static JsonElement Parse(string body) => JsonDocument.Parse(body).RootElement;

    private static void AssertError(HttpStatusCode status, string code, (HttpStatusCode Status, string Body, HttpResponseMessage Response) answer)
    {
        Assert.Equal(status, answer.Status);
        Assert.Equal(code, Parse(answer.Body).GetProperty("error").GetString());
    }

    private void WriteState(string kind, string state, string? message = null, int? items = null, int? users = null, int pid = 100, long start = 5000) =>
        File.WriteAllText(Path.Combine(States, $"{kind}-state.json"),
            JsonSerializer.Serialize(new { state, message, items, users, time = "2026-12-26T12:00:00Z", pid, start }));

    private void WriteProcess(int pid, long start)
    {
        Directory.CreateDirectory(Path.Combine(Proc, pid.ToString()));
        File.WriteAllText(Path.Combine(Proc, pid.ToString(), "stat"), $"{pid} (bash) S {string.Join(' ', Enumerable.Repeat("1", 18))} {start} 9\n");
    }

    /// <summary>What root does: it takes the password and the request and writes the state.</summary>
    private void RootTakes(string kind, string state, string? message = null, int? items = null, int? users = null)
    {
        File.Delete(Path.Combine(Folder, $"{kind}-password"));
        File.Delete(Path.Combine(Requests, kind));
        WriteState(kind, state, message, items, users);
    }

    private static Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> StartExport(HttpClient client, string password = Password) =>
        Send(client, HttpMethod.Post, "/api/export", Admin, PasswordBody(password));

    [Theory]
    [InlineData("GET", "/api/export")]
    [InlineData("POST", "/api/export")]
    [InlineData("GET", "/api/export/file")]
    public async Task Only_an_admin_reaches_the_export_routes(string method, string path)
    {
        var client = Client(Host());
        System.IO.File.WriteAllText(ExportFile, "secret");

        var anonymous = await Send(client, new HttpMethod(method), path, null, method == "POST" ? PasswordBody() : null);
        var plain = await Send(client, new HttpMethod(method), path, Plain, method == "POST" ? PasswordBody() : null);

        Assert.Equal((HttpStatusCode.Unauthorized, ""), (anonymous.Status, anonymous.Body));
        Assert.Equal((HttpStatusCode.Forbidden, ""), (plain.Status, plain.Body));
        Assert.Empty(Directory.GetFiles(Requests));
        Assert.True(System.IO.File.Exists(ExportFile));
    }

    [Fact]
    public async Task Another_site_cannot_start_or_download_an_export()
    {
        var client = Client(Host());
        System.IO.File.WriteAllText(Path.Combine(Folder, "export-id"), "a");
        System.IO.File.WriteAllText(ExportFile, "secret");
        WriteState("export", "ready");

        AssertError(HttpStatusCode.Forbidden, "forbidden-origin",
            await Send(client, HttpMethod.Post, "/api/export", Admin, PasswordBody(), ("Origin", "https://evil.example")));
        AssertError(HttpStatusCode.Forbidden, "forbidden-origin",
            await Send(client, HttpMethod.Get, "/api/export/file", Admin, null, ("Sec-Fetch-Site", "cross-site")));
        Assert.Empty(Directory.GetFiles(Requests));
        Assert.True(System.IO.File.Exists(ExportFile));
    }

    [Theory]
    [InlineData("""{"password":"elevenchars"}""", "invalid-password")]
    [InlineData("""{"password":"ééééééééééé"}""", "invalid-password")]
    [InlineData("""{"password":"two lines\nof password"}""", "invalid-password")]
    [InlineData("""{"secret":"correct-horse-882"}""", "invalid-body")]
    public async Task A_bad_password_starts_nothing(string body, string code)
    {
        var client = Client(Host());

        AssertError(HttpStatusCode.BadRequest, code, await Send(client, HttpMethod.Post, "/api/export", Admin, Json(body)));
        Assert.Empty(Directory.GetFiles(Requests));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task An_export_leaves_the_password_for_root_only()
    {
        var client = Client(Host());

        var (status, body, _) = await StartExport(client);

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("running", Parse(body).GetProperty("state").GetString());
        var passwordFile = Path.Combine(Folder, "export-password");
        Assert.Equal(Password + "\n", System.IO.File.ReadAllText(passwordFile));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(passwordFile));
        }

        Assert.Equal(0, new FileInfo(Path.Combine(Requests, "export")).Length);
        Assert.DoesNotContain(Password, body);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Password));
        Assert.Contains(log.Lines, line => line.Contains("asked for an export"));
        var id = Parse(body).GetProperty("id").GetString();
        var view = await Send(client, HttpMethod.Get, "/api/export", Admin);
        Assert.Equal($$"""{"id":"{{id}}","state":"running","size":null,"message":null}""", view.Body);
        Assert.True(view.Response.Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task Two_exports_at_the_same_time_are_409()
    {
        var client = Client(Host());

        var answers = await Task.WhenAll(StartExport(client), StartExport(client));

        Assert.Equal([HttpStatusCode.Accepted, HttpStatusCode.Conflict], answers.Select(a => a.Status).Order());
        RootTakes("export", "running");
        WriteProcess(100, 5000);
        AssertError(HttpStatusCode.Conflict, "export-running", await StartExport(client));
    }

    [Fact]
    public async Task A_server_without_the_folders_cannot_export()
    {
        var client = Client(Host(requests: Path.Combine(root, "no-such")));

        AssertError(HttpStatusCode.ServiceUnavailable, "not-supported", await StartExport(client));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task A_request_that_cannot_be_left_keeps_no_password()
    {
        Directory.CreateDirectory(Path.Combine(Requests, "export"));
        var client = Client(Host());

        AssertError(HttpStatusCode.ServiceUnavailable, "not-supported", await StartExport(client));
        Assert.False(System.IO.File.Exists(Path.Combine(Folder, "export-password")));
    }

    [Fact]
    public async Task A_ready_export_is_downloaded_once()
    {
        var client = Client(Host());
        await StartExport(client);
        System.IO.File.WriteAllText(ExportFile, "the export");
        RootTakes("export", "ready");

        var view = Parse((await Send(client, HttpMethod.Get, "/api/export", Admin)).Body);
        var first = await Send(client, HttpMethod.Get, "/api/export/file", Admin);
        var second = await Send(client, HttpMethod.Get, "/api/export/file", Admin);

        Assert.Equal("ready", view.GetProperty("state").GetString());
        Assert.Equal(10, view.GetProperty("size").GetInt64());
        Assert.Equal((HttpStatusCode.OK, "the export"), (first.Status, first.Body));
        Assert.Equal("attachment", first.Response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.EndsWith(".squirrel", first.Response.Content.Headers.ContentDisposition.FileName);
        Assert.True(first.Response.Headers.CacheControl!.NoStore);
        Assert.Equal(["no"], first.Response.Headers.GetValues("X-Accel-Buffering"));
        AssertError(HttpStatusCode.NotFound, "no-export", second);
        AssertError(HttpStatusCode.NotFound, "no-export", await Send(client, HttpMethod.Get, "/api/export", Admin));
        Assert.False(System.IO.File.Exists(ExportFile));
    }

    private async Task<(HttpClient Client, WebApplicationFactory<Program> Host)> ReadyExport()
    {
        var host = Host();
        var client = Client(host);
        await StartExport(client);
        System.IO.File.WriteAllText(ExportFile, "the export");
        RootTakes("export", "ready");
        return (client, host);
    }

    private static Task Download(WebApplicationFactory<Program> host, Stream body, CancellationToken aborted = default)
    {
        var context = new DefaultHttpContext { RequestServices = host.Services, RequestAborted = aborted };
        context.Response.Body = body;
        return host.Services.GetRequiredService<ExportEndpoints>().DownloadAsync(context);
    }

    [Fact]
    public async Task A_download_that_breaks_keeps_the_export()
    {
        var (client, host) = await ReadyExport();
        using var aborted = new CancellationTokenSource();

        await Assert.ThrowsAsync<IOException>(() => Download(host, new During(() => throw new IOException("the connection broke"))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Download(host, new During(aborted.Cancel), aborted.Token));

        Assert.True(System.IO.File.Exists(ExportFile));
        Assert.Equal("ready", Parse((await Send(client, HttpMethod.Get, "/api/export", Admin)).Body).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_download_does_not_delete_an_export_that_started_during_it()
    {
        var (client, host) = await ReadyExport();

        await Download(host, new During(async () =>
        {
            Assert.Equal(HttpStatusCode.Accepted, (await StartExport(client)).Status);
            System.IO.File.WriteAllText(ExportFile, "the new export");
            RootTakes("export", "ready");
        }));

        Assert.Equal("the new export", System.IO.File.ReadAllText(ExportFile));
        Assert.Equal("ready", Parse((await Send(client, HttpMethod.Get, "/api/export", Admin)).Body).GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("/api/export")]
    [InlineData("/api/export/file")]
    public async Task After_one_hour_the_export_is_gone(string path)
    {
        var client = Client(Host());
        await StartExport(client);
        System.IO.File.WriteAllText(ExportFile, "the export");
        RootTakes("export", "ready");
        clock.Advance(TimeSpan.FromMinutes(61));

        AssertError(HttpStatusCode.NotFound, "no-export", await Send(client, HttpMethod.Get, path, Admin));
        Assert.False(System.IO.File.Exists(ExportFile));
    }

    [Fact]
    public async Task A_failed_or_stopped_export_says_why()
    {
        var client = Client(Host());
        await StartExport(client);
        RootTakes("export", "failed", "the database dump failed");
        Assert.Equal("the database dump failed", Parse((await Send(client, HttpMethod.Get, "/api/export", Admin)).Body).GetProperty("message").GetString());

        WriteState("export", "running");

        var view = Parse((await Send(client, HttpMethod.Get, "/api/export", Admin)).Body);
        Assert.Equal("failed", view.GetProperty("state").GetString());
        Assert.Equal("The export stopped before its end.", view.GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_web_host_sweeps_old_files_and_parts()
    {
        var part = Path.Combine(Folder, "import-x.part");
        var password = Path.Combine(Folder, "import-password");
        foreach (var file in new[] { part, password, ExportFile, ImportFile })
        {
            System.IO.File.WriteAllText(file, "x");
        }

        // Before the host starts: its own sweep can run at any later moment, also after the clock moved.
        WriteState("import", "running");
        WriteProcess(100, 5000);
        var host = Host();
        _ = Client(host);
        await TestWait.UntilAsync(() => !System.IO.File.Exists(part));

        Assert.False(System.IO.File.Exists(part));
        var transfer = host.Services.GetRequiredService<Transfer>();
        transfer.Sweep();
        Assert.True(System.IO.File.Exists(password) && System.IO.File.Exists(ExportFile) && System.IO.File.Exists(ImportFile));

        clock.Advance(TimeSpan.FromMinutes(6));
        transfer.Sweep();
        Assert.False(System.IO.File.Exists(password));
        Assert.True(System.IO.File.Exists(ExportFile));

        clock.Advance(TimeSpan.FromHours(1));
        transfer.Sweep();
        Assert.False(System.IO.File.Exists(ExportFile));
        Assert.True(System.IO.File.Exists(ImportFile));

        clock.Advance(TimeSpan.FromHours(24));
        transfer.Sweep();
        Assert.True(System.IO.File.Exists(ImportFile));
        WriteState("import", "failed");
        transfer.Sweep();
        Assert.False(System.IO.File.Exists(ImportFile));
    }

    [Fact]
    public void An_upload_that_no_import_reads_stays_for_a_day()
    {
        System.IO.File.WriteAllText(ImportFile, "x");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Requests:Folder"] = Requests,
            ["Transfer:Folder"] = Folder,
            ["Transfer:StateFolder"] = States,
        }).Build();
        var transfer = new Transfer(config, clock, NullLogger<Transfer>.Instance);

        clock.Advance(TimeSpan.FromHours(23));
        transfer.Sweep();
        Assert.True(System.IO.File.Exists(ImportFile));

        clock.Advance(TimeSpan.FromHours(1));
        transfer.Sweep();
        Assert.False(System.IO.File.Exists(ImportFile));
    }

    private async Task<(HttpClient Client, string Cookie)> SetupSession(WebApplicationFactory<Program> host)
    {
        var client = Client(host, "http://127.0.0.1");
        var key = await host.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var unlock = await Send(client, HttpMethod.Post, "/setup/unlock", null, Json($$"""{"key":"{{key}}"}"""));
        Assert.Equal(HttpStatusCode.OK, unlock.Status);
        return (client, unlock.Response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }

    private static Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Upload(HttpClient client, string cookie, HttpContent content) =>
        Send(client, HttpMethod.Put, "/setup/import/file", null, content, ("Cookie", cookie));

    private static Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> StartImport(HttpClient client, string cookie, string password = Password) =>
        Send(client, HttpMethod.Post, "/setup/import", null, PasswordBody(password), ("Cookie", cookie));

    private static readonly (string Method, string Path)[] ImportRoutes = [("PUT", "/setup/import/file"), ("POST", "/setup/import"), ("GET", "/setup/import")];

    [Fact]
    public async Task Without_a_setup_session_the_import_routes_are_401()
    {
        var host = Host(withUsers: false);
        var (client, _) = await SetupSession(host);

        foreach (var (method, path) in ImportRoutes)
        {
            var (status, body, _) = await Send(client, new HttpMethod(method), path);
            Assert.Equal((HttpStatusCode.Unauthorized, ""), (status, body));
        }
    }

    [Fact]
    public async Task A_server_with_an_admin_has_no_import_also_when_setup_is_open_again()
    {
        var host = Host(withUsers: false);
        var (client, cookie) = await SetupSession(host);
        await host.Services.GetRequiredService<IUserStore>()
            .AddAsync(new AppUser("github", "42", null, null, UserRole.Admin, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
        var key = await host.Services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var unlock = await Send(client, HttpMethod.Post, "/setup/unlock", null, Json($$"""{"key":"{{key}}"}"""));
        cookie = unlock.Response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        Assert.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Get, "/setup/state", null, null, ("Cookie", cookie))).Status);

        foreach (var (method, path) in ImportRoutes)
        {
            var (status, body, _) = await Send(client, new HttpMethod(method), path, null, method == "PUT" ? File_(3) : null, ("Cookie", cookie));
            Assert.Equal((HttpStatusCode.NotFound, ""), (status, body));
        }

        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task The_write_checks_apply_to_the_upload_and_the_start()
    {
        var (client, cookie) = await SetupSession(Host(withUsers: false));

        AssertError(HttpStatusCode.Forbidden, "forbidden-origin",
            await Send(client, HttpMethod.Put, "/setup/import/file", null, File_(3), ("Cookie", cookie), ("Origin", "https://evil.example")));
        AssertError(HttpStatusCode.UnsupportedMediaType, "unsupported-media-type", await Upload(client, cookie, Json("{}")));
        AssertError(HttpStatusCode.Forbidden, "forbidden-origin",
            await Send(client, HttpMethod.Post, "/setup/import", null, PasswordBody(), ("Cookie", cookie), ("Origin", "https://evil.example")));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task An_upload_is_stored_without_the_body_limit_of_the_server()
    {
        var (client, cookie) = await SetupSession(Host(withUsers: false));

        var (status, _, _) = await Upload(client, cookie, File_(100));

        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Equal(100, new FileInfo(ImportFile).Length);
        Assert.Null(bodySize.Feature.MaxRequestBodySize);
        Assert.Equal([ImportFile], Directory.GetFiles(Folder));
    }

    [Theory]
    [InlineData(101, long.MaxValue)]
    [InlineData(50, 49)]
    public async Task An_upload_above_the_limit_leaves_no_file(int length, long free)
    {
        var (client, cookie) = await SetupSession(Host(withUsers: false));
        disk.Free = free;

        AssertError(HttpStatusCode.RequestEntityTooLarge, "body-too-large", await Upload(client, cookie, File_(length)));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task An_upload_without_a_length_stops_at_the_limit()
    {
        var (client, cookie) = await SetupSession(Host(withUsers: false));
        var content = new StreamContent(new UnknownLength(new byte[101]));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        AssertError(HttpStatusCode.RequestEntityTooLarge, "body-too-large", await Upload(client, cookie, content));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task A_broken_upload_leaves_no_file()
    {
        var host = Host(withUsers: false);
        var (_, cookie) = await SetupSession(host);
        var endpoints = host.Services.GetRequiredService<ImportEndpoints>();
        var context = new DefaultHttpContext { RequestServices = host.Services };
        context.Request.Method = "PUT";
        context.Request.ContentType = "application/octet-stream";
        context.Request.Body = new Breaks();

        await Assert.ThrowsAsync<IOException>(() => endpoints.UploadAsync(context));

        Assert.NotEmpty(cookie);
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task An_empty_upload_is_refused()
    {
        var (client, cookie) = await SetupSession(Host(withUsers: false));

        AssertError(HttpStatusCode.BadRequest, "empty-file", await Upload(client, cookie, File_(0)));
        Assert.Empty(Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task An_upload_that_ends_after_the_import_started_does_not_replace_the_file()
    {
        var host = Host(withUsers: false);
        await SetupSession(host);
        System.IO.File.WriteAllText(ImportFile, "the first upload");
        var context = new DefaultHttpContext { RequestServices = host.Services };
        context.Request.Method = "PUT";
        context.Request.ContentType = "application/octet-stream";
        context.Request.Body = new EndsAfter(() =>
        {
            WriteState("import", "running");
            WriteProcess(100, 5000);
        });
        context.Response.Body = new MemoryStream();

        var result = await host.Services.GetRequiredService<ImportEndpoints>().UploadAsync(context);
        await result.ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        Assert.Equal("the first upload", System.IO.File.ReadAllText(ImportFile));
        Assert.Equal([ImportFile], Directory.GetFiles(Folder));
    }

    [Fact]
    public async Task An_import_runs_and_a_wrong_password_can_be_tried_again()
    {
        var (client, cookie) = await SetupSession(Host(withUsers: false));
        AssertError(HttpStatusCode.NotFound, "no-import", await Send(client, HttpMethod.Get, "/setup/import", null, null, ("Cookie", cookie)));
        AssertError(HttpStatusCode.Conflict, "no-file", await StartImport(client, cookie));
        AssertError(HttpStatusCode.BadRequest, "invalid-password", await StartImport(client, cookie, ""));
        await Upload(client, cookie, File_(3));

        var started = await StartImport(client, cookie);

        Assert.Equal((HttpStatusCode.Accepted, """{"state":"running"}"""), (started.Status, started.Body));
        Assert.Equal(Password + "\n", System.IO.File.ReadAllText(Path.Combine(Folder, "import-password")));
        Assert.True(System.IO.File.Exists(Path.Combine(Requests, "import")));
        AssertError(HttpStatusCode.Conflict, "import-running", await StartImport(client, cookie));
        AssertError(HttpStatusCode.Conflict, "import-running", await Upload(client, cookie, File_(3)));

        RootTakes("import", "failed", "the password is wrong or the file is damaged");
        var failed = Parse((await Send(client, HttpMethod.Get, "/setup/import", null, null, ("Cookie", cookie))).Body);
        Assert.Equal("failed", failed.GetProperty("state").GetString());
        Assert.Equal("the password is wrong or the file is damaged", failed.GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.Accepted, (await StartImport(client, cookie, "another")).Status);
        Assert.DoesNotContain(log.Lines, line => line.Contains(Password));
    }

    [Fact]
    public async Task The_state_is_there_after_the_restart_when_setup_is_over()
    {
        var before = Host(withUsers: false);
        var (client, cookie) = await SetupSession(before);
        await Upload(client, cookie, File_(3));
        var import = (await StartImport(client, cookie)).Response.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("path=/setup/import", import);
        Assert.Contains("samesite=strict", import);
        Assert.Contains("httponly", import);
        RootTakes("import", "done", items: 2, users: 1);

        var after = Host(withUsers: false);
        await after.Services.GetRequiredService<IUserStore>()
            .AddAsync(new AppUser("github", "42", null, null, UserRole.Admin, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
        var again = Client(after, "http://127.0.0.1");

        var state = await Send(again, HttpMethod.Get, "/setup/import", null, null, ("Cookie", import.Split(';')[0]));

        Assert.Equal((HttpStatusCode.OK, """{"state":"done","items":2,"users":1,"message":null}"""), (state.Status, state.Body));
        Assert.True(state.Response.Headers.CacheControl!.NoStore);
        Assert.True(System.IO.File.Exists(Path.Combine(Requests, "close-setup")));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(again, HttpMethod.Get, "/setup/import", null, null, ("Cookie", "squirrel.import=other"))).Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Send(again, HttpMethod.Get, "/setup/import", null, null, ("Cookie", import.Split(';')[0]), ("X-Forwarded-For", "192.168.1.2"))).Status);
    }

    private sealed class FixedDisk : TransferDisk
    {
        public long Free { get; set; } = long.MaxValue;

        public override long FreeBytes(string folder) => Free;
    }

    /// <summary>A peer on the local network, and the body size limit that Kestrel has and the test server does not.</summary>
    private sealed class BodySize : IStartupFilter
    {
        public Limit Feature { get; } = new();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.20");
                context.Features.Set<IHttpMaxRequestBodySizeFeature>(Feature);
                return following(context);
            });
            next(app);
        };

        public sealed class Limit : IHttpMaxRequestBodySizeFeature
        {
            public bool IsReadOnly => false;

            public long? MaxRequestBodySize { get; set; } = 30_000_000;
        }
    }

    private sealed class UnknownLength(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class Breaks : MemoryStream
    {
        private bool sent;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent)
            {
                throw new IOException("the connection broke");
            }

            sent = true;
            return ValueTask.FromResult(3);
        }
    }

    /// <summary>A response body that does something when the first bytes arrive.</summary>
    private sealed class During(Func<Task> first) : MemoryStream
    {
        private bool done;

        public During(Action first)
            : this(() =>
            {
                first();
                return Task.CompletedTask;
            })
        {
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!done)
            {
                done = true;
                await first();
            }

            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    /// <summary>A request body of 3 bytes that does something before it ends.</summary>
    private sealed class EndsAfter(Action beforeEnd) : MemoryStream
    {
        private bool sent;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent)
            {
                beforeEnd();
                return ValueTask.FromResult(0);
            }

            sent = true;
            return ValueTask.FromResult(3);
        }
    }

    private sealed class LogLines : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();

        public IEnumerable<string> Lines => lines;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
