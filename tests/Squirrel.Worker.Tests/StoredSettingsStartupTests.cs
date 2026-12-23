using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The worker's Program.cs reads the stored settings before it registers its services, and stops after a change (D118, D120).</summary>
[Trait("Backend", "Postgres")]
public sealed class StoredSettingsStartupTests : IDisposable
{
    private readonly string keyFile = Path.GetTempFileName();

    public void Dispose() => File.Delete(keyFile);

    [Fact]
    public async Task The_worker_uses_a_stored_setting_and_stops_after_a_change()
    {
        var key = new byte[32];
        await File.WriteAllBytesAsync(keyFile, key);
        var connectionString = await TestServers.NewPostgresDatabaseAsync();
        var contexts = TestServers.Contexts(connectionString);
        await using (var db = await contexts.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        var store = new PostgresSettingsStore(contexts);
        var setting = new StoredSetting("media.enabled", new SettingsCipher(key).Protect("media.enabled", "true"), null, DateTimeOffset.UtcNow);
        const string token = "sk-ant-oat01-stored-token";
        var claude = new StoredSetting("claude.token", new SettingsCipher(key).Protect("claude.token", token), null, DateTimeOffset.UtcNow);
        await store.WriteAsync(new Dictionary<string, StoredSetting?> { [setting.Name] = setting, [claude.Name] = claude }, CancellationToken.None);
        var tokenFolder = Directory.CreateTempSubdirectory("squirrel-token-");
        var tokenFile = Path.Combine(tokenFolder.FullName, "token");

        using var built = new BuiltHost(connectionString);
        var run = Task.Factory.StartNew(() => typeof(PipelineWorker).Assembly.EntryPoint!.Invoke(null,
        [
            new[]
            {
                "--Store:Provider=Postgres", "--Queue:Provider=Postgres", $"--Postgres:ConnectionString={connectionString}",
                $"--Settings:KeyFile={keyFile}", "--Media:Enabled=false", $"--Claude:TokenFile={tokenFile}",
            },
        ]), TaskCreationOptions.LongRunning);
        var host = await await Task.WhenAny(built.Host, run.ContinueWith<IHost>(
            t => throw new InvalidOperationException("The worker ended before it built its host.", t.Exception))).WaitAsync(TimeSpan.FromSeconds(30));

        // The registrations read this value, so it counts only when the stored settings are added before them.
        Assert.True(host.Services.GetRequiredService<MediaOptions>().Enabled);

        await store.WriteAsync(new Dictionary<string, StoredSetting?> { [setting.Name] = null }, CancellationToken.None);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        // The host started, so the start of every service ran: the real registration wrote the stored token (D122).
        Assert.Equal(token + "\n", await File.ReadAllTextAsync(tokenFile));
        tokenFolder.Delete(recursive: true);
    }

    /// <summary>The host that the entry point builds, from the event that the host builder writes. Other tests build hosts too.</summary>
    private sealed class BuiltHost : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly TaskCompletionSource<IHost> host = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<IDisposable> subscriptions = [];
        private readonly string connectionString;

        public BuiltHost(string connectionString)
        {
            this.connectionString = connectionString;
            subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public Task<IHost> Host => host.Task;

        public void Dispose() => subscriptions.ForEach(s => s.Dispose());

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.Extensions.Hosting")
            {
                subscriptions.Add(listener.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> written)
        {
            if (written.Value is IHost candidate && candidate.Services.GetService<IConfiguration>()?["Postgres:ConnectionString"] == connectionString)
            {
                host.TrySetResult(candidate);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
