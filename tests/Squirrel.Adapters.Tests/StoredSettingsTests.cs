using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The stored settings as a configuration source (D118, D119), on a real Postgres, and the version watcher (D120).</summary>
public sealed class StoredSettingsTests : IDisposable
{
    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");
    private readonly byte[] key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private readonly WarningLog log = new();

    public StoredSettingsTests() => File.WriteAllBytes(keyFile, key);

    public void Dispose() => keyFolder.Dispose();

    /// <summary>The configuration of the server files, then the stored settings.</summary>
    private async Task<ConfigurationManager> LoadAsync(string connectionString, params (string Key, string Value)[] server)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "Postgres",
            ["Postgres:ConnectionString"] = connectionString,
            ["Settings:KeyFile"] = keyFile,
        });
        config.AddInMemoryCollection(server.ToDictionary(s => s.Key, s => (string?)s.Value));
        await config.AddStoredSettingsAsync(CancellationToken.None);
        config.LogStoredSettingsWarnings(log);
        return config;
    }

    private static async Task<string> DatabaseAsync(byte[] key, params (string Name, string Value)[] settings)
    {
        var connectionString = await TestServers.NewPostgresDatabaseAsync();
        var contexts = TestServers.Contexts(connectionString);
        await using (var db = await contexts.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        var cipher = new SettingsCipher(key);
        await new PostgresSettingsStore(contexts).WriteAsync(
            settings.ToDictionary(s => s.Name, s => (StoredSetting?)new StoredSetting(s.Name, cipher.Protect(s.Name, s.Value), null, DateTimeOffset.UtcNow)),
            CancellationToken.None);
        return connectionString;
    }

    [Fact]
    [Trait("Backend", "Postgres")]
    public async Task A_stored_value_wins_and_without_one_the_server_value_counts()
    {
        var database = await DatabaseAsync(key, ("github.clientId", "stored-id"), ("publicAddress", "https://squirrel.example.com:8443"),
            ("instanceOwner", "github:7"), ("speech.endpoint", "https://speech.example.com"), ("speech.key", "stored-key"));

        var config = await LoadAsync(database, ("Auth:GitHub:ClientId", "server-id"), ("Auth:GitHub:ClientSecret", "server-secret"),
            ("Auth:Owner", "github:1"), ("AllowedHosts", "old.example.com"), ("Media:Transcriber", "whisper"));

        Assert.Equal(
            ["stored-id", "server-secret", "https://squirrel.example.com:8443", "squirrel.example.com;localhost;127.0.0.1", "github:7", "github:7", "stored-key", "azure-speech"],
            new[] { "Auth:GitHub:ClientId", "Auth:GitHub:ClientSecret", "PublicAddress", "AllowedHosts", "Auth:Owner", "Knowledge:Owner", "Media:AzureSpeech:Key", "Media:Transcriber" }
                .Select(k => config[k]));
        Assert.Empty(log.Warnings);
    }

    [Fact]
    [Trait("Backend", "Postgres")]
    public async Task A_value_of_another_key_counts_as_not_stored_and_the_warning_names_the_setting_only()
    {
        var database = await DatabaseAsync(new byte[32], ("github.clientSecret", "stored-secret"));

        var config = await LoadAsync(database, ("Auth:GitHub:ClientSecret", "server-secret"));

        Assert.Equal("server-secret", config["Auth:GitHub:ClientSecret"]);
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("github.clientSecret", warning);
        Assert.DoesNotContain("stored-secret", warning);
    }

    [Theory]
    [Trait("Backend", "Postgres")]
    [InlineData(null, "/opt/squirrel/current/whisper/whisper-cli", "/var/lib/squirrel-models/ggml-small.bin")]
    [InlineData("/srv/model.bin", "/opt/squirrel/current/whisper/whisper-cli", "/srv/model.bin")]
    public async Task A_stored_media_on_gives_the_whisper_paths_that_the_server_files_do_not_have(string? serverModel, string binary, string model)
    {
        var database = await DatabaseAsync(key, ("media.enabled", "true"), ("speech.endpoint", "https://speech.example.com"));

        var config = await LoadAsync(database, serverModel is null ? [] : [("Media:WhisperModelPath", serverModel)]);

        // A speech endpoint without its key counts as nothing, so the transcriber stays whisper.
        Assert.Equal(("true", binary, model, (string?)null, (string?)null),
            (config["Media:Enabled"], config["Media:WhisperPath"], config["Media:WhisperModelPath"], config["Media:Transcriber"], config["Media:AzureSpeech:Endpoint"]));
    }

    [Fact]
    [Trait("Backend", "Postgres")]
    public async Task A_stored_media_on_with_both_speech_values_gives_no_whisper_paths()
    {
        var database = await DatabaseAsync(key, ("media.enabled", "true"), ("speech.endpoint", "https://speech.example.com"), ("speech.key", "stored-key"));

        var config = await LoadAsync(database);

        Assert.Equal(("azure-speech", (string?)null), (config["Media:Transcriber"], config["Media:WhisperModelPath"]));
    }

    [Theory]
    [Trait("Backend", "Postgres")]
    [InlineData(null)]
    [InlineData(16)]
    public async Task Without_a_usable_key_file_the_server_values_count_and_nothing_is_watched(int? length)
    {
        var database = await DatabaseAsync(key, ("github.clientId", "stored-id"));
        if (length is { } bytes)
        {
            File.WriteAllBytes(keyFile, new byte[bytes]);
        }
        else
        {
            File.Delete(keyFile);
        }

        var config = await LoadAsync(database, ("Auth:GitHub:ClientId", "server-id"));
        var services = new ServiceCollection();
        services.AddSettingsWatcher(config, _ => () => Task.CompletedTask);

        Assert.Equal("server-id", config["Auth:GitHub:ClientId"]);
        Assert.Contains(keyFile, Assert.Single(log.Warnings));
        Assert.Empty(services);
    }

    [Fact]
    [Trait("Backend", "Postgres")]
    public async Task Without_the_settings_table_the_server_values_count_with_one_warning_and_the_process_stops_when_it_can_be_read()
    {
        var database = await TestServers.NewPostgresDatabaseAsync();

        var config = await LoadAsync(database, ("Auth:GitHub:ClientId", "server-id"));

        Assert.Equal("server-id", config["Auth:GitHub:ClientId"]);
        Assert.Single(log.Warnings);

        var contexts = TestServers.Contexts(database);
        var app = new Lifetime();
        var services = new ServiceCollection();
        services.AddSingleton<ISettingsStore>(new PostgresSettingsStore(contexts));
        services.AddSingleton<IHostApplicationLifetime>(app);
        services.AddSingleton<ILogger<SettingsWatcher>>(NullLogger<SettingsWatcher>.Instance);
        services.AddSettingsWatcher(config, _ => () => Task.CompletedTask);
        await using var provider = services.BuildServiceProvider();
        using var watcher = Assert.IsType<SettingsWatcher>(Assert.Single(provider.GetServices<IHostedService>()));
        await watcher.StartAsync(CancellationToken.None);

        await using (var db = await contexts.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        await app.Stopped.Task.WaitAsync(TestWait.Hang);
    }

    [Fact]
    public async Task The_process_stops_after_a_change_and_only_when_it_is_idle()
    {
        var store = new InMemorySettingsStore();
        var idle = new TaskCompletionSource();
        var asked = new TaskCompletionSource();
        var app = new Lifetime();
        using var watcher = new SettingsWatcher(store, new SettingsBaseline(0), () =>
        {
            asked.TrySetResult();
            return idle.Task;
        }, app);
        await watcher.StartAsync(CancellationToken.None);

        await store.WriteAsync(new Dictionary<string, StoredSetting?>(), CancellationToken.None);
        await asked.Task.WaitAsync(TestWait.Hang);
        Assert.False(app.Stopped.Task.IsCompleted);
        idle.SetResult();

        await app.Stopped.Task.WaitAsync(TestWait.Hang);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task Only_a_write_that_the_process_applied_itself_counts_as_no_change(bool changedBefore, bool changedDuring, bool differs)
    {
        var store = new InMemorySettingsStore();
        var baseline = new SettingsBaseline(0);
        Task Write() => store.WriteAsync(new Dictionary<string, StoredSetting?>(), CancellationToken.None);
        if (changedBefore)
        {
            await Write();
        }

        var applied = false;
        Assert.True(await baseline.WriteAndApplyAsync(store, async () =>
        {
            await Write();
            if (changedDuring)
            {
                await Write();
            }

            return true;
        }, () => applied = true, CancellationToken.None));

        Assert.Equal(!differs, applied);
        Assert.Equal(differs, await baseline.DiffersAsync(store, CancellationToken.None));
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource Stopped { get; } = new();
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() => Stopped.TrySetResult();
    }

    private sealed class WarningLog : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
