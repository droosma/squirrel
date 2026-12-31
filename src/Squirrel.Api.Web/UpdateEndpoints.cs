using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Api.Web;

public sealed record UpdateStep(string Step, string At);

public sealed record UpdateView(string? Current, string? Latest, bool Available, string? NotesUrl, string State, string? From, string? To, string? Message)
{
    public string? Step { get; init; }

    public string? StepAt { get; init; }

    public string? StartedAt { get; init; }

    public double? Progress { get; init; }

    public long? Size { get; init; }

    public IReadOnlyList<UpdateStep>? Steps { get; init; }

    public IReadOnlyList<string>? News { get; init; }
}

/// <summary>GET and POST /api/update (docs/capture-contract.md, v20; D878). The host maps them behind the admin guard.</summary>
public sealed partial class UpdateEndpoints(IHttpClientFactory clients, IConfiguration config, TimeProvider time, ILogger<UpdateEndpoints> logger)
{
    public const string HttpClientName = "releases";
    public const string Request = "update";
    public const string DefaultStateFile = "/var/lib/squirrel/update-state.json";
    private static readonly TimeSpan CacheTime = TimeSpan.FromHours(1);

    public static void Configure(HttpClient http)
    {
        http.BaseAddress = new Uri("https://github.com/");
        http.Timeout = TimeSpan.FromSeconds(10);
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Squirrel", null));
    }

    public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { AllowAutoRedirect = false };

    private readonly string? current = ReadCurrentVersion(config);
    private readonly SemaphoreSlim releaseGate = new(1, 1);
    private readonly SemaphoreSlim requestGate = new(1, 1);
    private readonly IReadOnlyList<string>? news = ReadNews(config);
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
            return new EndpointResult(202, Waiting(view));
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
        var view = new UpdateView(current, latest, available, notes, "idle", null, null, null) { News = Supported ? news : null };
        if (File.Exists(Path.Combine(RootRequest.Folder(config), Request)))
        {
            return Waiting(view);
        }

        return ReadState() is { } state ? WithState(view, state) : view;
    }

    /// <summary>An update that was asked for and has not written its first state.</summary>
    private static UpdateView Waiting(UpdateView view) => view with
    {
        State = "running", From = view.Current, To = view.Latest, Message = null,
        Step = null, StepAt = null, StartedAt = null, Progress = null, Size = null, Steps = null,
    };

    private static UpdateView WithState(UpdateView view, UpdateState state)
    {
        var known = !string.IsNullOrEmpty(state.Step);
        var downloading = state is { State: "running", Step: "download", Bytes: >= 0, Size: > 0 };
        return view with
        {
            State = state.State,
            From = state.From,
            To = state.To,
            Message = state.Message,
            Step = known ? state.Step : null,
            StepAt = known ? state.StepAt : null,
            StartedAt = state.StartedAt,
            Progress = downloading ? Math.Min(1, (double)state.Bytes!.Value / state.Size!.Value) : null,
            Size = downloading ? state.Size : null,
            Steps = known ? state.Steps : null,
        };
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
            using var request = new HttpRequestMessage(HttpMethod.Head, $"{Repository}/releases/latest");
            using var response = await http.SendAsync(request);
            var tag = ReleasePage().Match(response.Headers.Location?.OriginalString ?? "");
            if (tag.Success)
            {
                return tag.Groups[1].Value;
            }

            logger.LogWarning("Cannot read the newest release from GitHub: it answered {Status} without a release.", (int)response.StatusCode);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(e, "Cannot read the newest release from GitHub.");
            return null;
        }
    }

    /// <summary>What is new in the installed version, from its section of the CHANGELOG.md of the release folder.</summary>
    private static List<string>? ReadNews(IConfiguration config)
    {
        if (ReadCurrentVersion(config) is not { } version)
        {
            return null;
        }

        var file = Path.Combine(Path.GetDirectoryName(VersionFile(config))!, "CHANGELOG.md");
        try
        {
            var section = File.ReadLines(file)
                .SkipWhile(line => !line.StartsWith($"## [{version}]", StringComparison.Ordinal))
                .Skip(1)
                .TakeWhile(line => !line.StartsWith("## ", StringComparison.Ordinal))
                .Select(line => line.Trim())
                .ToList();
            var opening = Block(section.TakeWhile(line => !line.StartsWith("###", StringComparison.Ordinal)));
            var news = opening.Length > 0 && !ListMark().IsMatch(opening)
                ? Sentences(opening).Take(3).ToList()
                : new[] { "### Added", "### Fixed" }.SelectMany(heading => FirstEntry(section, heading)).ToList();
            return news.Count > 0 ? news : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The first paragraph or list item of these lines, as one line.</summary>
    private static string Block(IEnumerable<string> lines) => string.Join(' ', lines
        .SkipWhile(line => line.Length == 0)
        .TakeWhile((line, index) => line.Length > 0 && line[0] != '#' && (index == 0 || !ListMark().IsMatch(line))));

    private static IEnumerable<string> FirstEntry(List<string> section, string heading) =>
        Sentences(Block(section.SkipWhile(line => line != heading).Skip(1))).Take(1);

    private static IEnumerable<string> Sentences(string block) =>
        SentenceEnd().Split(Markup().Replace(block, "$1").Trim()).Where(sentence => sentence.Length > 0);

    private sealed record UpdateState(
        string State, string? From, string? To, string? Message, int Pid, long Start,
        string? StartedAt = null, string? Step = null, string? StepAt = null, List<UpdateStep>? Steps = null, long? Bytes = null, long? Size = null);

    private UpdateState? ReadState()
    {
        var file = config["Update:StateFile"] is { Length: > 0 } path ? path : DefaultStateFile;
        var state = RootState.Read<UpdateState>(file, logger);
        return state?.State switch
        {
            "done" or "failed" => state,
            "running" => RootState.IsAlive(config, state.Pid, state.Start)
                ? state
                : state with { State = "failed", Message = "The update stopped before its end." },
            _ => null,
        };
    }

    private static string VersionFile(IConfiguration config) =>
        config["Update:VersionFile"] is { Length: > 0 } path ? path : Path.Combine(AppContext.BaseDirectory, "..", "VERSION");

    private static string? ReadCurrentVersion(IConfiguration config)
    {
        var file = VersionFile(config);
        try
        {
            return File.ReadAllText(file).Trim() is { Length: > 0 } version ? version : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"/releases/tag/v([0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9})\z")]
    private static partial Regex ReleasePage();

    [GeneratedRegex(@"\A[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")]
    private static partial Regex VersionPattern();

    /// <summary>A list mark at the start, an issue number in brackets, the address of a link, bold and code marks.</summary>
    [GeneratedRegex(@"^[-*+]\s+|\s*\(\[#\d+\]\([^)]*\)\)|\s*\(#\d+\)|\*\*|`|\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Markup();

    [GeneratedRegex(@"^[-*+]\s")]
    private static partial Regex ListMark();

    /// <summary>The white space between two sentences (docs/capture-contract.md, `news`).</summary>
    [GeneratedRegex(@"(?<=[.!?][""')\]\u201D\u2019]*)(?<!\b(?:e\.g|i\.e|vs|approx)\.)\s+(?=[""'(\[\u201C\u2018]*[\p{Lu}\p{Nd}])")]
    private static partial Regex SentenceEnd();

    private static Version? Parse(string version) => VersionPattern().IsMatch(version) ? Version.Parse(version) : null;

    private static EndpointResult NotSupported() => Error(503, "not-supported", "This server cannot update itself from the app.");

    private static EndpointResult Error(int status, string code, string message) => new(status, new ErrorResponse(code, message));
}
