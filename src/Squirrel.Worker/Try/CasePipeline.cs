using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

public sealed record CaseSettings(IConfiguration Config, IHostEnvironment Host)
{
    public string Folder { get; init; } = Path.Combine(AppContext.BaseDirectory, "cases");

    public string Cache { get; init; } = Config["SQUIRREL_CASES_DIR"] ?? "/var/lib/squirrel/cases";

    public string Scores { get; init; } = Path.Combine(AppContext.BaseDirectory, "extraction-scores.md");

    public Action<IServiceCollection>? Replace { get; init; }
}

public sealed record CaseText(string Url, string FetchedAt, IReadOnlyDictionary<string, string> Artifacts, JsonElement? Extract);

public sealed record CaseLearning(string Text, string Why, string? How);

public sealed record CaseCost(int Calls, int Characters)
{
    public static CaseCost operator +(CaseCost a, CaseCost b) => new(a.Calls + b.Calls, a.Characters + b.Characters);
}

public sealed record CaseOutcome(IReadOnlyList<CaseLearning> Learnings, IReadOnlyList<string> Tools, IReadOnlyList<string> Repositories,
    IReadOnlyList<string> Articles, IReadOnlyDictionary<string, CaseCost> Costs, IReadOnlyList<string> Errors)
{
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Extracts { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Things { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
}

public sealed class CaseStopped(string message) : Exception(message);

public sealed class CasePipeline(CaseSettings settings, TryEnvironment environment)
{
    private static readonly KnowledgeOwner Owner = new("cases", "cases");

    private static readonly string[] Kept = [Artifacts.Text, Artifacts.Title, Artifacts.VideoJson, Artifacts.EpisodeJson];

    public async Task<(CaseText? Text, string? Error)> FetchAsync(string url, IClaudeCli claude, CancellationToken ct)
    {
        await using var services = Services(claude);
        var item = NewItem(url);
        await services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(item, ct);
        var result = await Runner(services, [PipelineSteps.Fetch, PipelineSteps.Extract], handler => handler)
            .RunAsync(item, null, ct, QueueLanes.Knowledge);
        var content = services.GetRequiredService<IContentStore>();
        var artifacts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Kept)
        {
            if (await content.ReadAsync(item.Id, name, ct) is { } value)
            {
                artifacts[name] = value;
            }
        }

        if (result.Error is { } error)
        {
            return (null, error);
        }

        if (!artifacts.TryGetValue(Artifacts.Text, out var text) || string.IsNullOrWhiteSpace(text))
        {
            return (null, "the page gave no text");
        }

        var extract = (await services.GetRequiredService<IStepStore>().LatestStepsAsync([item.Id], PipelineSteps.Extract, ct)).GetValueOrDefault(item.Id)?.Result;
        if (extract is { ValueKind: JsonValueKind.Object } details && Text(details, "audioError") is { } audio)
        {
            return (null, audio);
        }

        return (new CaseText(url, CaptureValidator.FormatTimestamp(environment.Time.GetUtcNow()), artifacts, extract), null);
    }

    public CaseText? Read(string url) =>
        File.Exists(PathOf(url)) ? JsonSerializer.Deserialize<CaseText>(File.ReadAllText(PathOf(url)), SquirrelJson.Options) : null;

    public async Task KeepAsync(CaseText text)
    {
        Directory.CreateDirectory(settings.Cache);
        await TryCommand.WriteJsonAsync(PathOf(text.Url), text);
    }

    private string PathOf(string url) => Path.Combine(settings.Cache, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16] + ".json");

    public async Task<CaseOutcome> RunAsync(CaseText text, IReadOnlyList<ExtractKind> expected, TryClaude claude, CancellationToken ct)
    {
        await using var services = Services(claude);
        var item = NewItem(text.Url);
        var content = services.GetRequiredService<IContentStore>();
        var steps = services.GetRequiredService<IStepStore>();
        await services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(item, ct);

        var costs = new Dictionary<string, CaseCost>(StringComparer.Ordinal);
        var errors = new List<string>();
        var result = await Runner(services,
            [
                PipelineSteps.Extract, PipelineSteps.Summarise, PipelineSteps.Links, PipelineSteps.Follow, PipelineSteps.Distil, PipelineSteps.Things,
                PipelineSteps.Found, PipelineSteps.Learnings,
            ],
            handler => new CountedStep(handler, claude, costs, errors), new KeptExtract(text)).RunAsync(item, null, ct, QueueLanes.Knowledge);
        if (result.Status is StepStatus.BlockedQuota or StepStatus.BlockedAuth)
        {
            throw new CaseStopped($"{result.Status}: {result.Error}");
        }

        if (result.Error is { } error && !errors.Any(e => e.Contains(error, StringComparison.Ordinal)))
        {
            errors.Add(error);
        }

        var entries = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var kind in expected)
        {
            entries[kind.Name] = await KindAsync(services, item, kind, claude, costs, errors, ct);
        }

        entries[ExtractKinds.Facts] = await EntriesAsync(services, item, ExtractKinds.Facts, ct);

        var learnings = (await services.GetRequiredService<ILearningStore>().ListForItemAsync(Owner, item.Id, ct))
            .Select(l => new CaseLearning(l.Item!.Text, l.Item.Why, l.Item.How)).ToList();
        var thingResults = await ResultAsync(steps, item.Id, PipelineSteps.Things, "things", ct);
        var things = thingResults
            .GroupBy(t => Text(t, "kind") ?? "")
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(t => Text(t, "name")).OfType<string>().ToList(), StringComparer.Ordinal);
        var tools = things.GetValueOrDefault(ThingKind.Tool) ?? [];
        var found = await ResultAsync(steps, item.Id, PipelineSteps.Found, "found", ct);
        return new CaseOutcome(learnings, tools,
            found.Select(f => Text(f, "url")).OfType<string>().Where(u => PageAddress.RepositoryOf(u) is not null).ToList(),
            thingResults.Where(t => Text(t, "kind") == StoredThing.ArticleKind && Text(t, "status") == ToolStatus.Confirmed)
                .Select(t => Text(t, "url")).OfType<string>().ToList(),
            costs, errors)
        { Extracts = entries, Things = things };
    }

    /// <summary>The call of one kind, alone, so that its cost is known.</summary>
    private async Task<IReadOnlyList<string>> KindAsync(IServiceProvider services, CaptureItem item, ExtractKind kind, TryClaude claude,
        Dictionary<string, CaseCost> costs, List<string> errors, CancellationToken ct)
    {
        var store = services.GetRequiredService<IExtractStore>();
        var content = services.GetRequiredService<IContentStore>();
        var context = new PipelineContext((await services.GetRequiredService<ICaptureStore>().GetAsync(item.Id, ct))!)
        {
            Text = await content.ReadAsync(item.Id, Artifacts.Text, ct),
            Title = await content.ReadAsync(item.Id, Artifacts.Title, ct),
        };
        var step = new CountedStep(new ItemExtracts(claude, store, new ExtractKinds(kind), environment.Prompts, environment.Claude,
            services.GetRequiredService<ILogger<ItemExtracts>>()), claude, costs, errors, TrySteps.KindPrefix + kind.Name);
        if (context.Text is not null && step.CanHandle(context.Item))
        {
            var outcome = await step.RunAsync(context, ct);
            if (outcome.Status is StepStatus.BlockedQuota or StepStatus.BlockedAuth)
            {
                throw new CaseStopped($"{outcome.Status}: {outcome.Error}");
            }
        }

        return await EntriesAsync(services, item, kind.Name, ct);
    }

    private static async Task<IReadOnlyList<string>> EntriesAsync(IServiceProvider services, CaptureItem item, string kind, CancellationToken ct) =>
        (await services.GetRequiredService<IExtractStore>().ListAsync(item.Id, ct)).Where(e => e.Kind == kind).Select(e => e.Text).ToList();

    private static async Task<IReadOnlyList<JsonElement>> ResultAsync(IStepStore steps, string itemId, string step, string name, CancellationToken ct) =>
        (await steps.LatestStepsAsync([itemId], step, ct)).GetValueOrDefault(itemId)?.Result is { ValueKind: JsonValueKind.Object } result
        && result.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().ToList()
            : [];

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private CaptureItem NewItem(string url) =>
        AddressItems.New(new ItemOwner(Owner.Provider, Owner.UserId), PageAddress.Of(url), "try", environment.Time.GetUtcNow()) with { Url = url };

    private static PipelineRunner Runner(IServiceProvider services, IReadOnlyList<string> steps, Func<IHandler, IHandler> wrap, params IHandler[] first) =>
        new(new HandlerRegistry(first.Concat(services.GetServices<IHandler>()).Select(wrap), steps), services.GetRequiredService<ICaptureStore>(),
            services.GetRequiredService<IContentStore>(), services.GetRequiredService<IStepStore>(), services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<PipelineRunner>>());

    private ServiceProvider Services(IClaudeCli claude)
    {
        var config = new ConfigurationBuilder().AddConfiguration(settings.Config).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory",
            ["Queue:Provider"] = "InMemory",
            ["Auth:Owner"] = null,
            ["Knowledge:Owner"] = $"{Owner.Provider}:{Owner.UserId}",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(environment.Time);
        services.AddSquirrelStorage(config);
        services.AddSquirrelWorker(config, settings.Host, environment.Web);
        services.AddSingleton(claude);
        settings.Replace?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class KeptExtract(CaseText text) : IHandler
    {
        public string Step => PipelineSteps.Extract;

        public string Name => "KeptExtract";

        public string Version => "1";

        public string Configuration => "";

        public IReadOnlyList<string> Inputs => [];

        public bool CanHandle(CaptureItem item) => true;

        public Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
        {
            foreach (var (name, value) in text.Artifacts)
            {
                context.Set(name, value);
            }

            var result = text.Extract is { ValueKind: JsonValueKind.Object } stored ? JsonObject.Create(stored)! : new JsonObject();
            return Task.FromResult(StepOutcome.Done(result));
        }
    }

    private sealed class CountedStep(IHandler inner, TryClaude claude, Dictionary<string, CaseCost> costs, List<string> errors, string? label = null) : IHandler
    {
        public string Step => inner.Step;

        public string Name => inner.Name;

        public string Version => inner.Version;

        public string Configuration => inner.Configuration;

        public IReadOnlyList<string> Inputs => inner.Inputs;

        public IReadOnlyList<string> Outputs => inner.Outputs;

        public bool CanHandle(CaptureItem item) => inner.CanHandle(item);

        public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
        {
            var (calls, characters) = (claude.Calls, claude.CharsIn + claude.CharsOut);
            try
            {
                var outcome = await inner.RunAsync(context, cancellationToken);
                if ((outcome.Error ?? outcome.Result?["error"]?.GetValue<string>()) is { } error)
                {
                    errors.Add($"{label ?? Step}: {error}");
                }

                return outcome;
            }
            finally
            {
                costs[label ?? Step] = new CaseCost(claude.Calls - calls, claude.CharsIn + claude.CharsOut - characters);
            }
        }
    }
}
