using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>The stored settings as a configuration source of the self-hosted hosts (D118 to D120, docs/pipeline-contract.md).</summary>
public static class StoredSettings
{
    private const string DefaultKeyFile = "/etc/squirrel/settings.key";
    private const long Unreadable = -1;
    // As write_env of squirrel-install.sh writes them.
    private const string InstalledWhisperPath = "/opt/squirrel/current/whisper/whisper-cli";
    private const string InstalledWhisperModelPath = "/var/lib/squirrel-models/ggml-small.bin";

    /// <summary>
    /// Adds the stored settings as the last configuration source, so a stored value wins over every other source. Call it before the
    /// services are registered. Only Store:Provider Postgres has stored settings that a host can read at this point. Without a usable
    /// key file (Settings:KeyFile) or settings table it adds no value and keeps one warning for <see cref="LogStoredSettingsWarnings"/>.
    /// </summary>
    public static async Task AddStoredSettingsAsync(this ConfigurationManager config, CancellationToken ct)
    {
        if (config["Store:Provider"] != "Postgres" || config["Postgres:ConnectionString"] is not { Length: > 0 } connectionString)
        {
            return;
        }

        IConfigurationBuilder builder = config;
        var source = await ReadAsync(connectionString, KeyFile(config), ct);
        AddWhisperPaths(source.InitialData, config);
        builder.Add(source);
    }

    /// <summary>The cipher of the key file (Settings:KeyFile, D119), or null when the file is missing or not usable.</summary>
    public static async Task<SettingsCipher?> ReadCipherAsync(IConfiguration config, CancellationToken ct)
    {
        try
        {
            return await CipherAsync(KeyFile(config), ct);
        }
        catch (Exception ex) when (IsUnusableKey(ex))
        {
            return null;
        }
    }

    /// <summary>The value of <paramref name="key"/> without the stored settings: what the server files and the environment give.</summary>
    public static string? ServerValue(this IConfiguration config, string key)
    {
        foreach (var provider in ((IConfigurationRoot)config).Providers.Reverse())
        {
            if (provider is not StoredProvider && provider.TryGet(key, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static string KeyFile(IConfiguration config) => config["Settings:KeyFile"] is { Length: > 0 } path ? path : DefaultKeyFile;

    private static async Task<SettingsCipher> CipherAsync(string keyFile, CancellationToken ct) => new(await File.ReadAllBytesAsync(keyFile, ct));

    private static bool IsUnusableKey(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException;

    /// <summary>D129: a stored "media on" without Azure Speech runs whisper, with the paths of the installer where the files have none.</summary>
    private static void AddWhisperPaths(Dictionary<string, string?> values, IConfiguration server)
    {
        if (values.GetValueOrDefault("Media:Enabled") != "true" || values.ContainsKey("Media:AzureSpeech:Key"))
        {
            return;
        }

        foreach (var (name, installed) in new[] { ("WhisperPath", InstalledWhisperPath), ("WhisperModelPath", InstalledWhisperModelPath) })
        {
            // The old YouTube:* name counts too (D84).
            if (string.IsNullOrEmpty(server["Media:" + name]) && string.IsNullOrEmpty(server["YouTube:" + name]))
            {
                values["Media:" + name] = installed;
            }
        }
    }

    /// <summary>
    /// The stored value of <paramref name="key"/>, never a value of another source; null when none is stored.
    /// False when the stored settings cannot be read, so it is not known whether one is stored.
    /// </summary>
    public static bool TryGetStoredValue(this IConfiguration config, string key, out string? value)
    {
        var source = (config as IConfigurationBuilder)?.Sources.OfType<Source>().LastOrDefault();
        value = source?.InitialData.GetValueOrDefault(key);
        return source?.Version != Unreadable;
    }

    /// <summary>Logs what <see cref="AddStoredSettingsAsync"/> could not use. A warning names a setting, never a value.</summary>
    public static void LogStoredSettingsWarnings(this IConfigurationBuilder config, ILogger logger)
    {
        foreach (var warning in config.Sources.OfType<Source>().SelectMany(s => s.Warnings))
        {
            logger.LogWarning("{Warning}", warning);
        }
    }

    /// <summary>
    /// Adds the <see cref="SettingsWatcher"/> of this process. Without a usable key file there is nothing to watch: no save is possible.
    /// </summary>
    public static void AddSettingsWatcher(this IServiceCollection services, IConfigurationBuilder config, Func<IServiceProvider, Func<Task>> whenIdle)
    {
        if (config.Sources.OfType<Source>().LastOrDefault()?.Version is not { } version)
        {
            return;
        }

        services.AddSingleton(new SettingsBaseline(version));
        services.AddHostedService(sp => new SettingsWatcher(sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<SettingsBaseline>(), whenIdle(sp),
            sp.GetRequiredService<IHostApplicationLifetime>(), sp.GetRequiredService<ILogger<SettingsWatcher>>()));
    }

    private static async Task<Source> ReadAsync(string connectionString, string keyFile, CancellationToken ct)
    {
        SettingsCipher cipher;
        try
        {
            cipher = await CipherAsync(keyFile, ct);
        }
        catch (Exception ex) when (IsUnusableKey(ex))
        {
            return new Source(null, [$"Stored settings are not used: the key file {keyFile} is not usable ({ex.Message}). The configuration counts."]);
        }

        var options = new DbContextOptionsBuilder<SquirrelDbContext>();
        SquirrelDbContext.Configure(options, connectionString);
        long version;
        IReadOnlyList<StoredSetting> settings;
        try
        {
            (version, settings) = await new PostgresSettingsStore(new PooledDbContextFactory<SquirrelDbContext>(options.Options)).ReadAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // This version is never stored: once the store can be read, the watcher restarts the process and the settings count.
            return new Source(Unreadable, [$"Stored settings are not used: they cannot be read ({ex.Message}). The configuration counts."]);
        }

        var warnings = new List<string>();
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in settings)
        {
            // A name of a newer release is not known here.
            if (SettingsCatalogue.All.FirstOrDefault(d => d.Name == setting.Name) is not { } definition)
            {
                continue;
            }

            if (cipher.TryUnprotect(setting.Name, setting.Data) is not { } value)
            {
                warnings.Add($"The stored setting {setting.Name} cannot be decrypted (other key or damaged); it counts as not stored.");
                continue;
            }

            values[definition.ConfigurationKey] = value;
            if (setting.Name == SettingsCatalogue.InstanceOwner)
            {
                values["Knowledge:Owner"] = value;
            }
            else if (setting.Name == "publicAddress" && Uri.TryCreate(value, UriKind.Absolute, out var address))
            {
                values["AllowedHosts"] = $"{address.Host};localhost;127.0.0.1";
            }
        }

        // The speech pair counts only whole: one value alone must not mix with the other from the files.
        if (values.ContainsKey("Media:AzureSpeech:Endpoint") && values.ContainsKey("Media:AzureSpeech:Key"))
        {
            values["Media:Transcriber"] = "azure-speech";
        }
        else
        {
            values.Remove("Media:AzureSpeech:Endpoint");
            values.Remove("Media:AzureSpeech:Key");
        }

        return new Source(version, warnings) { InitialData = values };
    }

    /// <summary>The values, with the store version they are from (null: do not watch) and the warnings.</summary>
    private sealed class Source(long? version, IReadOnlyList<string> warnings) : IConfigurationSource
    {
        public long? Version { get; } = version;
        public IReadOnlyList<string> Warnings { get; } = warnings;
        public Dictionary<string, string?> InitialData { get; init; } = [];

        public IConfigurationProvider Build(IConfigurationBuilder builder) =>
            new StoredProvider(new MemoryConfigurationSource { InitialData = InitialData });
    }

    /// <summary>Its own type, so <see cref="ServerValue"/> can leave it out.</summary>
    private sealed class StoredProvider(MemoryConfigurationSource source) : MemoryConfigurationProvider(source);
}

/// <summary>
/// The version of the stored settings that this process runs with: the one it read at start, and each later write that it applied
/// itself. The <see cref="SettingsWatcher"/> restarts the process for every other version.
/// </summary>
public sealed class SettingsBaseline(long startedWith)
{
    // A read of the watcher waits for a write that this process applies: it never sees the version before it is counted.
    private readonly SemaphoreSlim gate = new(1, 1);
    private long applied = startedWith;

    public async Task<bool> DiffersAsync(ISettingsStore store, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            return (await store.ReadAsync(ct)).Version != applied;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="write"/>. When it was the one change since the version of this process, <paramref name="apply"/> takes
    /// its value over and the process does not restart for it. In every other case the watcher restarts the process as usual.
    /// Returns the answer of <paramref name="write"/>.
    /// </summary>
    public async Task<bool> WriteAndApplyAsync(ISettingsStore store, Func<Task<bool>> write, Action apply, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var before = (await store.ReadAsync(ct)).Version;
            if (!await write())
            {
                return false;
            }

            try
            {
                // Committed: a browser that is gone must not stop the rest.
                if (before == applied && (await store.ReadAsync(CancellationToken.None)).Version == before + 1)
                {
                    apply();
                    applied = before + 1;
                }
            }
            catch (Exception)
            {
                // The version is not known: the watcher restarts the process, which reads the value.
            }

            return true;
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>
/// Reads the version of the stored settings every <see cref="Interval"/> (D120). When it differs from the version of
/// <see cref="SettingsBaseline"/>, it waits for <c>whenIdle</c> and stops the process; systemd starts it again. A failed read is tried again.
/// </summary>
public sealed class SettingsWatcher(ISettingsStore store, SettingsBaseline baseline, Func<Task> whenIdle, IHostApplicationLifetime app,
    ILogger<SettingsWatcher>? logger = null) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!await baseline.DiffersAsync(store, stoppingToken))
                {
                    continue;
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger?.LogDebug(ex, "The version of the stored settings cannot be read; trying again.");
                continue;
            }

            logger?.LogInformation("The stored settings changed. This process restarts when it is idle.");
            await whenIdle().WaitAsync(stoppingToken);
            logger?.LogInformation("Stopping to read the new settings.");
            app.StopApplication();
            return;
        }
    }
}
