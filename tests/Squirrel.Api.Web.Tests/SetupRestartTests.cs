using System.Net;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Testcontainers.PostgreSql;

namespace Squirrel.Tests;

/// <summary>A setup step does not restart the host; apply does, and the session stays (capture contract v16, D120).</summary>
[Trait("Backend", "Postgres")]
public sealed class SetupRestartTests : IAsyncLifetime, IDisposable
{
    private readonly PostgreSqlContainer server = new PostgreSqlBuilder("postgres:17").Build();
    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");
    private readonly List<IDisposable> disposables = [];

    public async Task InitializeAsync()
    {
        await server.StartAsync();
        await File.WriteAllBytesAsync(keyFile, new byte[32]);
    }

    // xUnit calls this also when InitializeAsync fails, and then does not call DisposeAsync (#1283).
    public void Dispose() => keyFolder.Dispose();

    public async Task DisposeAsync()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }

        await server.DisposeAsync();
    }

    private (IServiceProvider Services, HttpClient Client) Start(params (string Key, string? Value)[] extra) => Start(null, extra);

    private (IServiceProvider Services, HttpClient Client) Start(Action<IServiceCollection>? configure, params (string Key, string? Value)[] extra)
    {
        var factory = new WebHostFactory("Development", false,
        [
            ("Store:Provider", "Postgres"),
            ("Queue:Provider", "Postgres"),
            ("Postgres:ConnectionString", server.GetConnectionString()),
            ("Settings:KeyFile", keyFile),
            ("Auth:AllowedUsers", ""),
            .. extra,
        ]);
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, SetupTests.PeerFilter>();
            services.PostConfigure<GitHubAuthenticationOptions>("github",
                options => options.Backchannel = new HttpClient(new FakeGitHub()));
            configure?.Invoke(services);
        }));
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://127.0.0.1"), HandleCookies = false });
        disposables.AddRange([factory, host, client]);
        return (host.Services, client);
    }

    private static async Task<(HttpStatusCode Status, string Body, string? Cookie)> Send(HttpClient client, string method, string path,
        string? body = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("X-Test-Peer", "192.168.1.20");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);
        var set = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.Single().Split(';')[0] : null;
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), set);
    }

    private async Task MigrateAsync()
    {
        var options = new DbContextOptionsBuilder<SquirrelDbContext>();
        SquirrelDbContext.Configure(options, server.GetConnectionString());
        await using var db = new SquirrelDbContext(options.Options);
        await db.Database.MigrateAsync();
    }

    [Fact]
    public async Task The_first_sign_in_makes_the_instance_owner_without_a_restart()
    {
        await MigrateAsync();
        var (services, client) = Start(("Auth:GitHub:ClientId", "id"), ("Auth:GitHub:ClientSecret", "secret"),
            ("PublicAddress", "https://localhost"));
        var key = await services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var session = (await Send(client, "POST", "/setup/unlock", $$"""{"key":"{{key}}"}""")).Cookie;
        var claim = await Send(client, "POST", "/setup/claim", """{"provider":"github"}""", session);
        var path = new Uri(JsonDocument.Parse(claim.Body).RootElement.GetProperty("url").GetString()!).PathAndQuery;
        var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var owners = services.GetRequiredService<OwnerPolicy>();
        Assert.Null(owners.InstanceOwner);

        // The browser of the sign-in: it keeps the cookies.
        using var browser = disposables.OfType<WebApplicationFactory<Program>>().Last()
            .CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var challenge = await browser.GetAsync(path);
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
        var signedIn = await browser.GetAsync($"/signin-github?code=7&state={Uri.EscapeDataString(state)}");
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);

        Assert.Equal(new ItemOwner("github", "7"), owners.InstanceOwner);
        // Two reads of the watcher later the host still runs, and the user is still signed in.
        await Task.Delay(SettingsWatcher.Interval * 2 + TimeSpan.FromSeconds(1));
        Assert.False(stopping.IsCancellationRequested);
        Assert.Contains("clientPrincipal", await browser.GetStringAsync("/.auth/me"));

        // A later change still restarts the host.
        await services.GetRequiredService<ISettingsStore>().WriteAsync(new Dictionary<string, StoredSetting?>(), default);
        await TestWait.UntilAsync(() => stopping.IsCancellationRequested);

        Assert.True(stopping.IsCancellationRequested);
    }

    [Fact]
    public async Task Apply_restarts_the_host_and_the_session_still_works()
    {
        await MigrateAsync();

        var (services, client) = Start();
        var key = await services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var session = (await Send(client, "POST", "/setup/unlock", $$"""{"key":"{{key}}"}""")).Cookie;
        var stopping = new TaskCompletionSource();
        using var registration = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => stopping.TrySetResult());

        var saved = await Send(client, "PUT", "/setup/settings",
            """{"settings":{"github.clientId":"stored-id","github.clientSecret":"stored-secret-value"}}""", session);
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        // Two reads of the watcher later the host still runs.
        await Task.Delay(SettingsWatcher.Interval * 2);
        Assert.False(stopping.Task.IsCompleted);

        var applied = await Send(client, "POST", "/setup/apply", cookie: session);
        Assert.True(applied.Status == HttpStatusCode.Accepted, $"{applied.Status}: {applied.Body}");
        await stopping.Task.WaitAsync(TestWait.Hang);

        var (_, restarted) = Start();
        var state = await Send(restarted, "GET", "/setup/state", cookie: session);
        Assert.Equal(HttpStatusCode.OK, state.Status);
        Assert.Equal("stored-id", JsonDocument.Parse(state.Body).RootElement.GetProperty("settings").GetProperty("github.clientId").GetProperty("value").GetString());
    }

    [Fact]
    public async Task Apply_answers_before_the_host_stops_also_when_the_answer_is_slow()
    {
        await MigrateAsync();
        var answer = new SlowAnswer();
        var (services, client) = Start(answer.Add);
        var key = await services.GetRequiredService<ISetupStore>().NewKeyAsync(TimeSpan.FromHours(24), default);
        var session = (await Send(client, "POST", "/setup/unlock", $$"""{"key":"{{key}}"}""")).Cookie;
        var saved = await Send(client, "PUT", "/setup/settings",
            """{"settings":{"github.clientId":"stored-id","github.clientSecret":"stored-secret-value"}}""", session);
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        // The watcher has seen the new version and waits for apply.
        await Task.Delay(SettingsWatcher.Interval * 2);
        var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        var applied = await Send(client, "POST", "/setup/apply", cookie: session);

        Assert.True(applied.Status == HttpStatusCode.Accepted, $"{applied.Status}: {applied.Body}");
        Assert.True(answer.Held);
        await TestWait.UntilAsync(() => stopping.IsCancellationRequested);
    }

    /// <summary>
    /// Holds the writing of the answer of <c>POST /setup/apply</c>, which asks for the logger factory, until the host is disposed
    /// or <see cref="Hold"/> is over: the order of a busy server.
    /// </summary>
    private sealed class SlowAnswer : IStartupFilter, IDisposable
    {
        private static readonly TimeSpan Hold = TimeSpan.FromSeconds(3);
        private readonly ManualResetEventSlim disposed = new();

        public bool Held { get; private set; }

        public void Add(IServiceCollection services) => services.AddSingleton<IStartupFilter>(_ => this);

        public void Dispose() => disposed.Set();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                if (context.Request.Path == "/setup/apply")
                {
                    context.RequestServices = new Services(this, context.RequestServices);
                }

                return rest(context);
            });
            next(app);
        };

        private sealed class Services(SlowAnswer answer, IServiceProvider inner) : IServiceProvider
        {
            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(ILoggerFactory))
                {
                    answer.Held = true;
                    answer.disposed.Wait(Hold);
                }

                return inner.GetService(serviceType);
            }
        }
    }
}
