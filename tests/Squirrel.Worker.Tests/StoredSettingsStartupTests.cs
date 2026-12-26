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

    [Fact]
    public void A_listener_that_arrives_while_the_host_capture_is_disposed_does_not_break_it()
    {
        using var listener = new DiagnosticListener("Microsoft.Extensions.Hosting");
        var built = new BuiltHost("no-host");
        var late = new Disposal(() => { });
        built.Keep(new Disposal(() =>
        {
            built.OnNext(listener);
            built.Keep(late);
        }));

        built.Dispose();

        Assert.True(late.Disposed);
        Assert.False(listener.IsEnabled());
    }

    private sealed class Disposal(Action dispose) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            dispose();
        }
    }

    /// <summary>The host that the entry point builds, from the event that the host builder writes. Other tests build hosts too.</summary>
    private sealed class BuiltHost : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly TaskCompletionSource<IHost> host = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<IDisposable> subscriptions = [];
        private readonly Lock gate = new();
        private readonly string connectionString;
        private bool disposed;

        public BuiltHost(string connectionString)
        {
            this.connectionString = connectionString;
            Keep(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public Task<IHost> Host => host.Task;

        /// <summary>Listeners arrive from the threads of other tests, also during and after the disposal.</summary>
        public void Keep(IDisposable subscription)
        {
            lock (gate)
            {
                if (!disposed)
                {
                    subscriptions.Add(subscription);
                    return;
                }
            }

            subscription.Dispose();
        }

        public void Dispose()
        {
            IDisposable[] kept;
            lock (gate)
            {
                disposed = true;
                kept = [.. subscriptions];
            }

            // Outside the lock: the AllListeners subscription takes the runtime's lock, which OnNext already holds.
            foreach (var subscription in kept)
            {
                subscription.Dispose();
            }
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.Extensions.Hosting")
            {
                Keep(listener.Subscribe(this));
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
