using System.Net;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Testcontainers.PostgreSql;

namespace Squirrel.Tests;

/// <summary>A setup step does not restart the host; apply does, and the session stays (capture contract v16, D120).</summary>
[Trait("Backend", "Postgres")]
public sealed class SetupRestartTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer server = new PostgreSqlBuilder("postgres:17").Build();
    private readonly string keyFile = Path.GetTempFileName();
    private readonly List<IDisposable> disposables = [];

    public async Task InitializeAsync()
    {
        await server.StartAsync();
        await File.WriteAllBytesAsync(keyFile, new byte[32]);
    }

    public async Task DisposeAsync()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }

        File.Delete(keyFile);
        await server.DisposeAsync();
    }

    private (IServiceProvider Services, HttpClient Client) Start(params (string Key, string? Value)[] extra)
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
                options => options.Backchannel = new HttpClient(new SetupClaimTests.FakeGitHub()));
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
        var deadline = Task.Delay(TimeSpan.FromSeconds(30));
        while (!stopping.IsCancellationRequested && !deadline.IsCompleted)
        {
            await Task.Delay(100);
        }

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

        Assert.Equal(HttpStatusCode.Accepted, (await Send(client, "POST", "/setup/apply", cookie: session)).Status);
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var (_, restarted) = Start();
        var state = await Send(restarted, "GET", "/setup/state", cookie: session);
        Assert.Equal(HttpStatusCode.OK, state.Status);
        Assert.Equal("stored-id", JsonDocument.Parse(state.Body).RootElement.GetProperty("settings").GetProperty("github.clientId").GetProperty("value").GetString());
    }
}
