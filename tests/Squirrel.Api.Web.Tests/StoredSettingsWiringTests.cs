using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Testcontainers.PostgreSql;

namespace Squirrel.Tests;

/// <summary>Program.cs reads the stored settings before it registers the login, and stops the host after a change (D118, D120).</summary>
[Trait("Backend", "Postgres")]
public sealed class StoredSettingsWiringTests : IAsyncLifetime, IDisposable
{
    private readonly PostgreSqlContainer server = new PostgreSqlBuilder("postgres:17").Build();
    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");

    public Task InitializeAsync() => server.StartAsync();

    // xUnit calls this also when InitializeAsync fails, and then does not call DisposeAsync (#1283).
    public void Dispose() => keyFolder.Dispose();

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
    }

    [Fact]
    public async Task The_login_uses_the_stored_client_id_and_a_change_stops_the_host()
    {
        var key = new byte[32];
        await File.WriteAllBytesAsync(keyFile, key);
        var options = new DbContextOptionsBuilder<SquirrelDbContext>();
        SquirrelDbContext.Configure(options, server.GetConnectionString());
        await using (var db = new SquirrelDbContext(options.Options))
        {
            await db.Database.MigrateAsync();
        }

        var store = new PostgresSettingsStore(new Microsoft.EntityFrameworkCore.Infrastructure.PooledDbContextFactory<SquirrelDbContext>(options.Options));
        var setting = new StoredSetting("github.clientId", new SettingsCipher(key).Protect("github.clientId", "stored-id"), null, DateTimeOffset.UtcNow);
        await store.WriteAsync(new Dictionary<string, StoredSetting?> { [setting.Name] = setting }, CancellationToken.None);

        using var factory = new WebHostFactory("Development", false,
            ("Store:Provider", "Postgres"),
            ("Queue:Provider", "Postgres"),
            ("Postgres:ConnectionString", server.GetConnectionString()),
            ("Settings:KeyFile", keyFile),
            ("Auth:GitHub:ClientId", "server-id"),
            ("Auth:GitHub:ClientSecret", "server-secret"));
        var response = await factory.Client().GetAsync("/.auth/login/github?post_login_redirect_uri=/index.html");

        Assert.Contains("client_id=stored-id", response.Headers.Location!.Query);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        Assert.Equal("stored-id", configuration["Auth:GitHub:ClientId"]);
        Assert.Equal("server-id", configuration.ServerValue("Auth:GitHub:ClientId"));

        var stopping = new TaskCompletionSource();
        using var registration = factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => stopping.TrySetResult());
        await store.WriteAsync(new Dictionary<string, StoredSetting?> { [setting.Name] = null }, CancellationToken.None);
        await stopping.Task.WaitAsync(TestWait.Hang);
    }
}
