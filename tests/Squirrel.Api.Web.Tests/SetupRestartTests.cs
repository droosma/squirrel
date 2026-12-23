using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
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

    private (IServiceProvider Services, HttpClient Client) Start()
    {
        var factory = new WebHostFactory("Development", false,
            ("Store:Provider", "Postgres"),
            ("Queue:Provider", "Postgres"),
            ("Postgres:ConnectionString", server.GetConnectionString()),
            ("Settings:KeyFile", keyFile),
            ("Auth:AllowedUsers", ""));
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton<IStartupFilter, SetupTests.PeerFilter>()));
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

    [Fact]
    public async Task Apply_restarts_the_host_and_the_session_still_works()
    {
        var options = new DbContextOptionsBuilder<SquirrelDbContext>();
        SquirrelDbContext.Configure(options, server.GetConnectionString());
        await using (var db = new SquirrelDbContext(options.Options))
        {
            await db.Database.MigrateAsync();
        }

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
