using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// GET and PUT /api/settings and POST /api/settings/check (docs/capture-contract.md, v15). The host maps them behind the admin
/// guard (<see cref="RequestGuards.WithApiGuards"/>), so each caller here is an admin. No answer and no log line holds a value
/// of a secret. The setup routes (<see cref="SetupEndpoints"/>) use the same methods.
/// </summary>
public sealed class SettingsEndpoints(ISettingsStore store, IUserStore users, IConfiguration config, ILoginAppCheck loginApps,
    RestartHold restart, OwnAddresses own, IHeartbeatStore heartbeats, TimeProvider time, ILogger<SettingsEndpoints> logger)
{
    private const string PublicAddress = "publicAddress";
    private const string Accounts = "microsoft.accounts";
    private const string MediaEnabled = "media.enabled";
    private const string MediaScreen = "media.screen";
    private const string ClaudeToken = "claude.token";
    private const string SpeechEndpoint = "speech.endpoint";
    private const string SpeechKey = "speech.key";

    /// <summary>Settings that the server files of the worker give, which the web host cannot read; the worker says whether they are set.</summary>
    private static readonly string[] WorkerSettings = [ClaudeToken, MediaEnabled, MediaScreen, SpeechEndpoint, SpeechKey];

    private static readonly string[] Booleans = [MediaEnabled, MediaScreen];

    private static readonly (string Provider, string Entry, string Id, string Secret)[] Logins =
    [
        (SquirrelAuth.MicrosoftProvider, "microsoft", "microsoft.clientId", "microsoft.clientSecret"),
        (SquirrelAuth.GitHubProvider, "github", "github.clientId", "github.clientSecret"),
    ];

    private static readonly IReadOnlyDictionary<string, SettingDefinition> Definitions =
        SettingsCatalogue.All.Where(d => d.Name != SettingsCatalogue.InstanceOwner).ToDictionary(d => d.Name, StringComparer.Ordinal);

    // One save at a time: two saves must not each remove one of the last two logins.
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<EndpointResult> GetAsync(CancellationToken ct) =>
        new(200, new
        {
            settings = await ViewAllAsync(ct),
            proxyChange = ProxyTrial.Read(config, logger),
            backfill = await BackfillAsync(ct),
            oneDriveClientId = config["OneDrive:ClientId"] is { Length: > 0 } oneDrive ? oneDrive : null,
        });

    /// <summary>The older items that wait for a new version of a step, from a fresh worker beat; null when none do.</summary>
    private async Task<object?> BackfillAsync(CancellationToken ct)
    {
        var beat = await heartbeats.LastBeatAsync(WorkerHeartbeat.Pipeline, ct);
        if (beat is not { BackfillLeft: > 0 } || time.GetUtcNow() - beat.At > WorkerHeartbeat.MaxAge)
        {
            return null;
        }

        var wait = beat.BackfillWait is { } w
            ? new Dictionary<string, string?> { ["for"] = w.For, ["until"] = w.Until is { } until ? CaptureValidator.FormatTimestamp(until) : null }
            : null;
        return new { left = beat.BackfillLeft, wait };
    }

    /// <summary>Every setting as <c>GET /api/settings</c> shows it, so no secret.</summary>
    public async Task<IReadOnlyDictionary<string, object>> ViewAllAsync(CancellationToken ct)
    {
        var stored = await ReadStoredAsync(ct);
        // What the worker says of its server files. A stale beat says nothing: the files can have changed since.
        var beat = await heartbeats.LastBeatAsync(WorkerHeartbeat.Pipeline, ct);
        var fresh = beat is not null && time.GetUtcNow() - beat.At <= WorkerHeartbeat.MaxAge ? beat : null;
        return Definitions.Keys.ToDictionary(name => name, name => (object)View(name, stored, fresh));
    }

    /// <summary>The public address that counts: the stored one, else the server value.</summary>
    public async Task<string?> PublicAddressAsync(CancellationToken ct) =>
        Value(PublicAddress, await ReadStoredAsync(ct), new Dictionary<string, string?>());

    /// <summary>True when one login has a client id and a client secret, stored or from the server.</summary>
    public async Task<bool> HasLoginAsync(CancellationToken ct)
    {
        var stored = await ReadStoredAsync(ct);
        var none = new Dictionary<string, string?>();
        return Logins.Any(l => Value(l.Id, stored, none) is { Length: > 0 } && Value(l.Secret, stored, none) is { Length: > 0 });
    }

    /// <summary><c>PUT /api/settings</c>: keeps a working login, and the hosts restart.</summary>
    public Task<EndpointResult> PutAsync(CallerIdentity caller, string body, IPAddress? browser, CancellationToken ct) =>
        SaveAsync(caller, body, browser, ct);

    /// <summary>One setup step (<c>PUT /setup/settings</c>): no login is needed yet, and the web host waits for apply.</summary>
    public Task<EndpointResult> SaveStepAsync(string body, IPAddress? browser, CancellationToken ct) => SaveAsync(null, body, browser, ct);

    /// <summary>A save by <paramref name="caller"/>; null for a setup step.</summary>
    private async Task<EndpointResult> SaveAsync(CallerIdentity? caller, string body, IPAddress? browser, CancellationToken ct)
    {
        var (changes, refused) = Parse(body);
        if (changes is null)
        {
            return refused!;
        }

        var proxy = changes.GetValueOrDefault(SettingsCatalogue.ProxyAddress);
        if (proxy is not null && browser is not null
            && (browser.IsIPv4MappedToIPv6 ? browser.MapToIPv4() : browser).ToString() == proxy)
        {
            return InvalidSetting(SettingsCatalogue.ProxyAddress, "This is the address of your browser. Give the address of nginx.");
        }

        if (proxy is not null)
        {
            IReadOnlyCollection<IPAddress> addresses;
            try
            {
                addresses = own();
            }
            catch (NetworkInformationException)
            {
                return InvalidSetting(SettingsCatalogue.ProxyAddress, "Squirrel cannot read the addresses of this server now. Try again.");
            }

            if (addresses.Any(a => (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString() == proxy))
            {
                return InvalidSetting(SettingsCatalogue.ProxyAddress, "This is the address of this server. Give the address of nginx.");
            }
        }

        await gate.WaitAsync(ct);
        try
        {
            if (await StoredSettings.ReadCipherAsync(config, ct) is not { } cipher)
            {
                return Error(503, "no-settings-key", "The key file for stored settings is missing or not usable.");
            }

            var (_, all) = await store.ReadAsync(ct);
            // Only the rows that the key decrypts count, as in Read.
            var names = all.Where(s => cipher.TryUnprotect(s.Name, s.Data) is not null).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var (name, value) in changes)
            {
                _ = value is null ? names.Remove(name) : names.Add(name);
            }

            if (names.Contains(SpeechEndpoint) != names.Contains(SpeechKey)
                && new[] { SpeechEndpoint, SpeechKey }.FirstOrDefault(changes.ContainsKey) is { } speech)
            {
                return InvalidSetting(speech, "Store speech.endpoint and speech.key both, or neither.");
            }

            if (caller is not null && !await KeepsALoginAsync(caller, Read((0, all), cipher), changes, ct))
            {
                return Error(409, "no-login-left", "The change would leave no working login.");
            }

            // Without a public address no check can pass through the new address, so root would always put the old one back.
            if (caller is not null && proxy is not null && proxy != ServerValue(SettingsCatalogue.ProxyAddress)
                && !IsCheckable(Value(PublicAddress, Read((0, all), cipher), changes)))
            {
                return InvalidSetting(SettingsCatalogue.ProxyAddress, "Save the public address first.");
            }

            // Before the write, so the watcher cannot see the new version and stop the host first.
            if (caller is null)
            {
                restart.Hold();
            }

            var now = time.GetUtcNow();
            await store.WriteAsync(
                changes.ToDictionary(
                    c => c.Key,
                    c => c.Value is null ? null : new StoredSetting(c.Key, cipher.Protect(c.Key, c.Value), Definitions[c.Key].Last4(c.Value), now)),
                ct);
        }
        finally
        {
            gate.Release();
        }

        // Users by id and settings by name only: a value can be a secret.
        var saved = string.Join(", ", changes.Keys);
        var moves = proxy is not null && proxy != ServerValue(SettingsCatalogue.ProxyAddress);
        var asked = moves && RootRequest.Leave(config, caller is null ? "set-proxy" : "try-proxy", logger);
        if (caller is null)
        {
            logger.LogInformation("Setup saved the settings {Names}.", saved);
        }
        else
        {
            restart.Release();
            logger.LogInformation("{Provider}:{UserId} saved the settings {Names}.", caller.Provider, caller.UserId, saved);
        }

        if (moves && !asked)
        {
            return Error(503, "no-proxy-request", "The settings are stored, but the server could not ask for the new nginx address. Try again.");
        }

        return caller is null
            ? new EndpointResult(200, new { restarting = asked })
            : new EndpointResult(202, asked ? new { restarting = true, proxyTrial = true } : new { restarting = true });
    }

    /// <summary>True when the public check can use this public address.</summary>
    public static bool IsCheckable(string? publicAddress) =>
        Uri.TryCreate(publicAddress, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps;

    public async Task<EndpointResult> CheckAsync(string body, CancellationToken ct)
    {
        var (changes, refused) = Parse(body);
        if (changes is null)
        {
            return refused!;
        }

        var stored = await ReadStoredAsync(ct);
        var checks = new Dictionary<string, string>();
        var wrongFields = new Dictionary<string, string>();
        foreach (var login in Logins)
        {
            if ((changes.ContainsKey(login.Id) || changes.ContainsKey(login.Secret)
                    || (login.Provider == SquirrelAuth.MicrosoftProvider && changes.ContainsKey(Accounts)))
                && Value(login.Id, stored, changes) is { Length: > 0 } id && Value(login.Secret, stored, changes) is { Length: > 0 } secret)
            {
                var outcome = await loginApps.CheckAsync(login.Provider, id, secret, PersonalOnly(stored, changes), ct);
                checks[login.Entry] = outcome switch
                {
                    CheckOutcome.WrongAccounts => "wrong-accounts",
                    CheckOutcome.WrongClientId or CheckOutcome.WrongSecret => "wrong",
                    _ => outcome.ToString().ToLowerInvariant(),
                };
                if (outcome is CheckOutcome.WrongClientId or CheckOutcome.WrongSecret)
                {
                    wrongFields[login.Entry] = outcome == CheckOutcome.WrongClientId ? "clientId" : "clientSecret";
                }
            }
        }

        // Only the format, which Parse checked.
        if (changes.GetValueOrDefault(ClaudeToken) is not null)
        {
            checks["claude"] = "valid";
        }

        return new EndpointResult(200, wrongFields.Count == 0 ? new { checks } : new { checks, wrongFields });
    }

    /// <summary>
    /// After the change at least one login works, and the login of the caller still works unless another admin uses one that
    /// does. A login works when it is complete and the provider does not call its pair wrong. The provider is asked for a pair
    /// that the change alters, and for the other pairs only when the change removes or breaks a login that was complete.
    /// </summary>
    private async Task<bool> KeepsALoginAsync(CallerIdentity caller, IReadOnlyDictionary<string, (StoredSetting Setting, string Value)> stored,
        IReadOnlyDictionary<string, string?> changes, CancellationToken ct)
    {
        var none = new Dictionary<string, string?>();
        var personalBefore = PersonalOnly(stored, none);
        var personalAfter = PersonalOnly(stored, changes);
        (string Id, string Secret, bool Personal)? Pair(string provider, string idName, string secretName,
            IReadOnlyDictionary<string, string?> changed) =>
            Value(idName, stored, changed) is { Length: > 0 } id && Value(secretName, stored, changed) is { Length: > 0 } secret
                ? (id, secret, provider == SquirrelAuth.MicrosoftProvider && PersonalOnly(stored, changed))
                : null;

        async Task<bool> Wrong(string provider, (string Id, string Secret, bool Personal) pair) =>
            await loginApps.CheckAsync(provider, pair.Id, pair.Secret, pair.Personal, ct) is CheckOutcome.Wrong or CheckOutcome.WrongClientId or CheckOutcome.WrongSecret or CheckOutcome.WrongAccounts;

        var before = new HashSet<string>();
        var after = new HashSet<string>();
        var unchanged = new List<(string Provider, (string Id, string Secret, bool Personal) Pair)>();
        var lost = false;
        foreach (var login in Logins)
        {
            var old = Pair(login.Provider, login.Id, login.Secret, none);
            if (old is not null)
            {
                before.Add(login.Provider);
            }

            var next = Pair(login.Provider, login.Id, login.Secret, changes);
            if (next is { } same && same == old)
            {
                unchanged.Add((login.Provider, same));
                after.Add(login.Provider);
            }
            else if (next is { } altered && !await Wrong(login.Provider, altered))
            {
                after.Add(login.Provider);
            }
            else
            {
                lost |= old is not null;
            }
        }

        // The answer then depends on the other logins, which can be wrong since an earlier save.
        if (lost)
        {
            foreach (var (provider, pair) in unchanged)
            {
                if (await Wrong(provider, pair))
                {
                    after.Remove(provider);
                }
            }
        }

        if (after.Count == 0)
        {
            return false;
        }

        // With personal accounts only, an account of a work or school tenant cannot sign in.
        static bool Admits(string provider, string userId, bool personalOnly) =>
            provider != SquirrelAuth.MicrosoftProvider || !personalOnly
            || userId.StartsWith(MicrosoftAccounts.PersonalTenant + ":", StringComparison.Ordinal);
        bool Works(string provider, string userId) => after.Contains(provider) && Admits(provider, userId, personalAfter);

        if (Works(caller.Provider, caller.UserId) || !before.Contains(caller.Provider)
            || !Admits(caller.Provider, caller.UserId, personalBefore))
        {
            return true;
        }

        return (await users.ListAsync(ct)).Any(u => u.IsAdmin && (u.Provider, u.UserId) != (caller.Provider, caller.UserId) && Works(u.Provider, u.UserId));
    }

    private bool PersonalOnly(IReadOnlyDictionary<string, (StoredSetting Setting, string Value)> stored,
        IReadOnlyDictionary<string, string?> changes) => Value(Accounts, stored, changes) == MicrosoftAccounts.Personal;

    private async Task<Dictionary<string, (StoredSetting Setting, string Value)>> ReadStoredAsync(CancellationToken ct) =>
        Read(await store.ReadAsync(ct), await StoredSettings.ReadCipherAsync(config, ct));

    /// <summary>The stored values that count: those that the key decrypts (D119), the speech pair only whole.</summary>
    private static Dictionary<string, (StoredSetting Setting, string Value)> Read(
        (long Version, IReadOnlyList<StoredSetting> Settings) read, SettingsCipher? cipher)
    {
        var values = new Dictionary<string, (StoredSetting, string)>(StringComparer.Ordinal);
        foreach (var setting in read.Settings)
        {
            if (Definitions.ContainsKey(setting.Name) && cipher?.TryUnprotect(setting.Name, setting.Data) is { } value)
            {
                values[setting.Name] = (setting, value);
            }
        }

        if (!values.ContainsKey(SpeechEndpoint) || !values.ContainsKey(SpeechKey))
        {
            values.Remove(SpeechEndpoint);
            values.Remove(SpeechKey);
        }

        return values;
    }

    /// <summary>The value that counts after <paramref name="changes"/>: the new one, else the stored one, else the server value.</summary>
    private string? Value(string name, IReadOnlyDictionary<string, (StoredSetting Setting, string Value)> stored, IReadOnlyDictionary<string, string?> changes)
    {
        if (changes.TryGetValue(name, out var changed))
        {
            return changed ?? ServerValue(name);
        }

        return stored.TryGetValue(name, out var kept) ? kept.Value : ServerValue(name);
    }

    /// <summary>The value from the server files, never a stored one, also while the process still runs with a removed one.</summary>
    private string? ServerValue(string name)
    {
        var value = config.ServerValue(name == SettingsCatalogue.ProxyAddress ? "ReverseProxy:KnownProxies:0" : Definitions[name].ConfigurationKey);
        if (name != PublicAddress || !string.IsNullOrEmpty(value))
        {
            return value;
        }

        var host = config.ServerValue("AllowedHosts")?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(h => h is not ("localhost" or "127.0.0.1" or "*"));
        return host is null ? null : "https://" + host;
    }

    private Dictionary<string, object?> View(string name, IReadOnlyDictionary<string, (StoredSetting Setting, string Value)> stored,
        Heartbeat? beat)
    {
        var worker = beat?.Server;
        var secret = Definitions[name].Secret;
        var isStored = stored.TryGetValue(name, out var kept) && name != SettingsCatalogue.ProxyAddress;
        var fromWorker = !isStored && WorkerSettings.Contains(name);
        var value = isStored ? kept.Value : fromWorker ? null : ServerValue(name);
        var view = new Dictionary<string, object?>
        {
            ["source"] = isStored ? "stored" : "server",
            ["isSet"] = fromWorker ? name switch
            {
                ClaudeToken => worker?.ClaudeToken,
                MediaEnabled => worker?.MediaEnabled,
                SpeechEndpoint => worker?.SpeechEndpoint,
                SpeechKey => worker?.SpeechKey,
                _ => null,
            } : !string.IsNullOrEmpty(value),
        };
        if (!secret && !string.IsNullOrEmpty(value))
        {
            view["value"] = Booleans.Contains(name) ? value == "true" : value;
        }

        if (!isStored && name == MediaEnabled && beat?.Media is { } media)
        {
            view["effective"] = media.State != MediaState.Off;
        }

        if (isStored)
        {
            if (secret && kept.Setting.Last4 is { } last4)
            {
                view["last4"] = last4;
            }

            view["updatedAt"] = CaptureValidator.FormatTimestamp(kept.Setting.UpdatedAt);
        }

        return view;
    }

    /// <summary>The changes of a body, by name; a null value removes the stored one. Else the 400 answer, which holds no value.</summary>
    private static (Dictionary<string, string?>? Changes, EndpointResult? Refused) Parse(string body)
    {
        const string shape = "The body must be a JSON object with a non-empty object settings.";
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("settings", out var settings)
                || settings.ValueKind != JsonValueKind.Object || !settings.EnumerateObject().Any())
            {
                return (null, Error(400, "invalid-body", shape));
            }

            var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var property in settings.EnumerateObject())
            {
                if (!Definitions.TryGetValue(property.Name, out var definition))
                {
                    return (null, InvalidSetting(property.Name, "There is no setting with this name."));
                }

                var element = property.Value;
                if (element.ValueKind == JsonValueKind.Null && property.Name != SettingsCatalogue.ProxyAddress)
                {
                    changes[property.Name] = null;
                    continue;
                }

                var text = Booleans.Contains(property.Name)
                    ? element.ValueKind is JsonValueKind.True or JsonValueKind.False ? element.GetRawText() : null
                    : element.ValueKind == JsonValueKind.String ? element.GetString() : null;
                if (text is null)
                {
                    return (null, InvalidSetting(property.Name, Booleans.Contains(property.Name) ? "Use true or false." : "Use a text."));
                }

                if (definition.Check(text) is { } reason)
                {
                    return (null, InvalidSetting(property.Name, reason));
                }

                changes[property.Name] = text;
            }

            return (changes, null);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a lone surrogate in the text.
            return (null, Error(400, "invalid-body", shape));
        }
    }

    private static EndpointResult InvalidSetting(string name, string message) => new(400, new { error = "invalid-setting", name, message });

    private static EndpointResult Error(int status, string code, string message) => new(status, new ErrorResponse(code, message));
}
