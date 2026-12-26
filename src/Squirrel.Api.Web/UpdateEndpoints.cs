using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Api.Web;

public sealed record UpdateView(string? Current, string? Latest, bool Available, string? NotesUrl, string State, string? From, string? To, string? Message);

/// <summary>GET and POST /api/update (docs/capture-contract.md, v20; D878). The host maps them behind the admin guard.</summary>
public sealed partial class UpdateEndpoints(IHttpClientFactory clients, IConfiguration config, TimeProvider time, ILogger<UpdateEndpoints> logger)
{
    public const string HttpClientName = "releases";
    public const string Request = "update";
    public const string DefaultStateFile = "/var/lib/squirrel/update-state.json";
    private static readonly TimeSpan CacheTime = TimeSpan.FromHours(1);

    private readonly string? current = ReadCurrentVersion(config);
    private readonly SemaphoreSlim releaseGate = new(1, 1);
    private readonly SemaphoreSlim requestGate = new(1, 1);
    private (DateTimeOffset At, string? Version)? release;

    private string Repository => config["SQUIRREL_REPO"] is { Length: > 0 } repo ? repo : "droosma/squirrel";

    public async Task<EndpointResult> GetAsync() => new(200, await ViewAsync());

    public async Task<EndpointResult> PostAsync(CallerIdentity caller)
    {
        await requestGate.WaitAsync();
        try
        {
            if (!Supported)
            {
                return NotSupported();
            }

            var view = await ViewAsync();
            if (view.State == "running")
            {
                return Error(409, "update-running", "An update already runs.");
            }

            if (!view.Available)
            {
                return Error(409, "already-current", "No newer release is known.");
            }

            if (!RootRequest.Leave(config, Request, logger))
            {
                return NotSupported();
            }

            logger.LogInformation("{Provider}:{UserId} asked for an update to {Version}.", caller.Provider, caller.UserId, view.Latest);
            return new EndpointResult(202, view with { State = "running", From = view.Current, To = view.Latest, Message = null });
        }
        finally
        {
            requestGate.Release();
        }
    }

    private bool Supported => current is not null && Directory.Exists(RootRequest.Folder(config));

    private async Task<UpdateView> ViewAsync()
    {
        var latest = Supported ? await LatestAsync() : null;
        var available = latest is not null && Parse(latest) is { } newest && Parse(current!) is { } running && newest > running;
        var notes = latest is null ? null : $"https://github.com/{Repository}/releases/tag/v{latest}";
        var view = new UpdateView(current, latest, available, notes, "idle", null, null, null);
        if (File.Exists(Path.Combine(RootRequest.Folder(config), Request)))
        {
            return view with { State = "running", From = current, To = latest };
        }

        return ReadState() is { } state
            ? view with { State = state.State, From = state.From, To = state.To, Message = state.Message }
            : view;
    }

    private async Task<string?> LatestAsync()
    {
        await releaseGate.WaitAsync();
        try
        {
            if (release is { } cached && time.GetUtcNow() - cached.At < CacheTime)
            {
                return cached.Version;
            }

            var version = await FetchAsync();
            release = (time.GetUtcNow(), version);
            return version;
        }
        finally
        {
            releaseGate.Release();
        }
    }

    private async Task<string?> FetchAsync()
    {
        try
        {
            using var http = clients.CreateClient(HttpClientName);
            using var response = await http.GetAsync($"repos/{Repository}/releases/latest");
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var tag = document.RootElement.GetProperty("tag_name").GetString();
            var version = tag is ['v', .. var rest] ? rest : null;
            return version is not null && Parse(version) is not null ? version : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            logger.LogWarning(e, "Cannot read the newest release from GitHub.");
            return null;
        }
    }

    private sealed record UpdateState(string State, string? From, string? To, string? Message, int Pid, long Start);

    private UpdateState? ReadState()
    {
        var file = config["Update:StateFile"] is { Length: > 0 } path ? path : DefaultStateFile;
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            var state = JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(file), SquirrelJson.Options);
            return state?.State switch
            {
                "done" or "failed" => state,
                "running" => IsAlive(state) ? state : state with { State = "failed", Message = "The update stopped before its end." },
                _ => null,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(e, "Cannot read the update state file {File}.", file);
            return null;
        }
    }

    private bool IsAlive(UpdateState state)
    {
        var proc = config["Update:ProcFolder"] is { Length: > 0 } path ? path : "/proc";
        try
        {
            var stat = File.ReadAllText(Path.Combine(proc, state.Pid.ToString(CultureInfo.InvariantCulture), "stat"));
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 19 && fields[19] == state.Start.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReadCurrentVersion(IConfiguration config)
    {
        var file = config["Update:VersionFile"] is { Length: > 0 } path ? path : Path.Combine(AppContext.BaseDirectory, "..", "VERSION");
        try
        {
            return File.ReadAllText(file).Trim() is { Length: > 0 } version ? version : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")]
    private static partial Regex VersionPattern();

    private static Version? Parse(string version) => VersionPattern().IsMatch(version) ? Version.Parse(version) : null;

    private static EndpointResult NotSupported() => Error(503, "not-supported", "This server cannot update itself from the app.");

    private static EndpointResult Error(int status, string code, string message) => new(status, new ErrorResponse(code, message));
}
