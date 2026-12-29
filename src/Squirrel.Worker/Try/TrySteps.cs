using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker;

public sealed record TryLine(string Kind, string Key, string Value = "")
{
    public string Text => Value.Length == 0 ? Key : Key == Kind || Value.StartsWith(Key, StringComparison.Ordinal) ? Value : $"{Key}: {Value}";
}

public sealed record TryRun(int Run, IReadOnlyList<TryLine> Lines, JsonElement? Result, int Calls, int CharsIn, int CharsOut, double Seconds,
    IReadOnlyList<string> Errors)
{
    public bool Stops { get; init; }
}

public sealed record TrySources(ICaptureStore Captures, IContentStore Content, IStepStore Steps, IKnowledgeStore Knowledge, ILearningStore Learnings,
    IResearchStore Research, IProcessingQueue Queue,
    IExtractStore Extracts);

public sealed class TrySteps(TrySources sources, TryEnvironment environment, KnowledgeOwner owner, ExtractKinds kinds)
{
    public static readonly IReadOnlyList<string> All = [PipelineSteps.Summarise, PipelineSteps.Distil, PipelineSteps.Things, PipelineSteps.Articles, PipelineSteps.Learnings];

    public const string KindPrefix = PipelineSteps.Extracts + ".";

    public async Task<string?> UnusableAsync(string step, CaptureItem item, CancellationToken ct)
    {
        if (step == PipelineSteps.Learnings && LearningPrompt.Limit(item.SourceType) == 0)
        {
            return $"the step learnings does not run for source type {item.SourceType}";
        }

        if (KindName(step) is not null && !SourceTypes.HasLearnings(item.SourceType))
        {
            return $"the step {step} does not run for source type {item.SourceType}";
        }

        if (step is PipelineSteps.Things or PipelineSteps.Articles && item.SourceType is not (SourceTypes.Instagram or SourceTypes.YouTube))
        {
            return $"the step {step} runs only for instagram and youtube";
        }

        foreach (var artifact in Inputs(step))
        {
            if (await sources.Content.ReadAsync(item.Id, artifact, ct) is null)
            {
                return $"no stored artifact {artifact}";
            }
        }

        return step == PipelineSteps.Distil && item.Summary is null ? "no stored summary" : null;
    }

    public async Task<int> MaxCallsAsync(string step, CaptureItem item, CancellationToken ct) => step switch
    {
        PipelineSteps.Summarise => (await sources.Content.ReadAsync(item.Id, Artifacts.Text, ct))!.Length > environment.Claude.MaxInputChars ? ClaudeCodeHeadless.MaxParts + 1 : 1,
        PipelineSteps.Distil or PipelineSteps.Things => 2,
        PipelineSteps.Articles => 4,
        _ when KindName(step) is not null => 1,
        _ => 3,
    };

    private static string? KindName(string step) => step.StartsWith(KindPrefix, StringComparison.Ordinal) ? step[KindPrefix.Length..] : null;

    private static IReadOnlyList<string> Inputs(string step) => step switch
    {
        PipelineSteps.Articles => [Artifacts.Articles],
        _ => [Artifacts.Text],
    };

    public async Task<TryRun> RunAsync(string step, CaptureItem item, int run, TryClaude claude, CancellationToken ct)
    {
        var context = new PipelineContext(item) { Summary = step == PipelineSteps.Distil ? item.Summary : null };
        foreach (var name in new[] { Artifacts.Text, Artifacts.Title, Artifacts.Followed, Artifacts.Articles })
        {
            if (await sources.Content.ReadAsync(item.Id, name, ct) is { } value)
            {
                context.Set(name, value);
            }
        }

        var (calls, charsIn, charsOut, time) = (claude.Calls, claude.CharsIn, claude.CharsOut, claude.Time);
        var recorded = new List<TryLine>();
        var errors = new List<string>();
        StepOutcome? outcome = null;
        try
        {
            outcome = await (await HandlerAsync(step, item, claude, recorded, ct)).RunAsync(context, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            errors.Add(ex.Message);
        }

        if (outcome?.Error is { } error)
        {
            errors.Add($"{outcome.Status}: {error}");
        }

        if (outcome?.Result?["error"] is { } inResult)
        {
            errors.Add(inResult.GetValue<string>());
        }

        JsonElement? result = outcome?.Result is null ? null : JsonSerializer.SerializeToElement(outcome.Result);
        IReadOnlyList<TryLine> lines = errors.Count > 0 ? [] : step switch
        {
            PipelineSteps.Summarise => SummaryLines(context.Summary, result),
            PipelineSteps.Distil => [.. DistilLines(result), .. recorded],
            PipelineSteps.Things => ThingLines(result),
            PipelineSteps.Articles => ArticleLines(result),
            _ => recorded,
        };
        return new TryRun(run, lines, result, claude.Calls - calls, claude.CharsIn - charsIn, claude.CharsOut - charsOut,
            Math.Round((claude.Time - time).TotalSeconds, 1), errors)
        {
            Stops = outcome?.Status is StepStatus.BlockedQuota or StepStatus.BlockedAuth,
        };
    }

    public async Task<IReadOnlyList<TryLine>> StoredAsync(string step, CaptureItem item, CancellationToken ct)
    {
        var last = (await sources.Steps.LatestStepsAsync([item.Id], step, ct)).GetValueOrDefault(item.Id)?.Result;
        switch (step)
        {
            case PipelineSteps.Summarise:
                return SummaryLines(item.Summary, last);
            case PipelineSteps.Distil:
                var claims = (await sources.Knowledge.ListClaimsAsync(owner.For(item), item.Id, ct)).Select(c => new TryLine("claim", c.Text));
                return [.. DistilLines(last), .. claims];
            case PipelineSteps.Things:
                return ThingLines(last);
            case PipelineSteps.Articles:
                return ArticleLines(last);
            case var _ when KindName(step) is { } kind:
                return (await sources.Extracts.ListAsync(item.Id, ct)).Where(e => e.Kind == kind)
                    .Select(e => EntryLine(kind, e.Text, e.Detail, e.Quote)).ToList();
            default:
                var facts = (await sources.Extracts.ListAsync(item.Id, ct)).Where(f => f.Kind == ExtractKinds.Facts)
                    .Select(f => FactLine(f.Text, f.Detail, f.Quote));
                return [.. await StoredLearningsAsync(owner.For(item), item.Id, ct), .. facts];
        }
    }

    private async Task<IReadOnlyList<TryLine>> StoredLearningsAsync(KnowledgeOwner itemOwner, string itemId, CancellationToken ct)
    {
        var lines = new List<TryLine>();
        foreach (var learning in await sources.Learnings.ListForItemAsync(itemOwner, itemId, ct))
        {
            var mine = learning.Item!;
            lines.Add(LearningLine(mine.Text, mine.Why, mine.How, mine.Quote));
            if (learning.Links > 1)
            {
                lines.Add(new TryLine("same as", mine.Text, learning.Text));
            }

            foreach (var ask in (await sources.Learnings.GetAsync(itemOwner, learning.Id, ct))?.Asks ?? [])
            {
                lines.Add(new TryLine("asks if same", mine.Text, ask.Text));
            }
        }

        return lines;
    }

    private static TryLine LearningLine(string text, string why, string? how, string? quote) =>
        new("learning", string.IsNullOrEmpty(quote) ? text : quote,
            string.Join(" | ", new[] { text, why, how }.Where(part => !string.IsNullOrEmpty(part))));

    private static TryLine FactLine(string text, string? detail, string? quote) => EntryLine("fact", text, detail, quote);

    private static TryLine EntryLine(string kind, string text, string? detail, string? quote) =>
        new(kind, string.IsNullOrEmpty(quote) ? text : quote, string.Join(" | ", new[] { text, detail }.Where(part => !string.IsNullOrEmpty(part))));

    private async Task<IHandler> HandlerAsync(string step, CaptureItem item, TryClaude claude, List<TryLine> recorded, CancellationToken ct)
    {
        var captures = ReadOnlyStore.Over(sources.Captures);
        var content = ReadOnlyStore.Over(sources.Content);
        switch (step)
        {
            case PipelineSteps.Summarise:
                return new ClaudeCodeHeadless(claude, captures, environment.Owners, environment.Claude);
            case PipelineSteps.Things:
                var repositories = WorkerSetup.CreateGitHubClient(environment.Web?.Invoke(), environment.GitHub, environment.Time);
                return WorkerSetup.CreateThings(claude, repositories,
                    WorkerSetup.CreateBookFinder(environment.Web?.Invoke(), environment.GoogleBooksApiKey), WorkerSetup.LoadThingKinds(), Knowledge([], item.Owner),
                    ReadOnlyStore.Over(sources.Steps, (nameof(IStepStore.AddAsync), _ => Task.FromResult(true))), content, owner, environment.Claude, environment.Time);
            case PipelineSteps.Articles:
                var web = environment.Web ?? (() => GenericHttpFetch.CreateHttpHandler(environment.Fetch));
                return WorkerSetup.CreateArticleFind(claude, new GenericHttpFetch(
                    new HttpClient(web()) { Timeout = environment.Fetch.Timeout }, environment.Fetch, environment.Time),
                    web, environment.Fetch, content, environment.Claude, environment.Time, NullLoggerFactory.Instance);
            case PipelineSteps.Distil:
                return new KnowledgeDistil(claude, Knowledge(recorded, item.Owner), owner, environment.Claude,
                    ReadOnlyStore.Over(sources.Research, (nameof(IResearchStore.RequestRunAsync), _ => Task.FromResult(false))),
                    ReadOnlyStore.Over(sources.Queue), NullLogger<KnowledgeDistil>.Instance);
            case var _ when KindName(step) is { } name:
                return new ItemExtracts(claude, Extracts(recorded, (text, detail, quote) => EntryLine(name, text, detail, quote)),
                    new ExtractKinds(kinds.Find(name)!), environment.Prompts, environment.Claude, NullLogger<ItemExtracts>.Instance);
            default:
                return new ItemLearnings(claude, await LearningsAsync(item, recorded, ct), Knowledge([], item.Owner), content,
                    ReadOnlyStore.Over(sources.Steps), owner, environment.Claude, Extracts(recorded, FactLine), kinds, NullLogger<ItemLearnings>.Instance);
        }
    }

    private IExtractStore Extracts(List<TryLine> recorded, Func<string, string?, string?, TryLine> line) => ReadOnlyStore.Over(sources.Extracts,
        (nameof(IExtractStore.ReplaceAsync), a =>
        {
            recorded.AddRange(((IReadOnlyList<ExtractEntry>)a[2]!).Select(f => line(f.Text, f.Detail, f.Quote)));
            return Task.FromResult(true);
        }));

    private IKnowledgeStore Knowledge(List<TryLine> recorded, ItemOwner? stored) => ReadOnlyStore.Over(sources.Knowledge,
        (nameof(IKnowledgeStore.HoldItemAsync), _ => Task.FromResult<IItemHold?>(new NoHold(stored))),
        (nameof(IKnowledgeStore.CreateTopicAsync), a => Task.FromResult<KnowledgeTopic?>(
            new KnowledgeTopic(NewId(), (string)a[1]!, (string)a[2]!, (string)a[3]!, null, null, null, "", ""))),
        (nameof(IKnowledgeStore.UpsertEntityAsync), a => Task.FromResult(new KnowledgeEntity(NewId(), (string)a[1]!, (string)a[2]!, []))),
        (nameof(IKnowledgeStore.AddLinkAsync), _ => Task.FromResult(true)),
        (nameof(IKnowledgeStore.SetEntityCheckAsync), _ => Task.FromResult(true)),
        (nameof(IKnowledgeStore.RemoveLinksAsync), _ => Task.CompletedTask),
        (nameof(IKnowledgeStore.ListClaimsAsync), _ => Task.FromResult<IReadOnlyList<KnowledgeClaim>>([])),
        (nameof(IKnowledgeStore.AddClaimAsync), a =>
        {
            recorded.Add(new TryLine("claim", (string)a[2]!));
            return Task.FromResult<KnowledgeClaim?>(new KnowledgeClaim(NewId(), (string)a[1]!, (string)a[2]!, (string?)a[3], (string?)a[4]));
        }));

    private async Task<ILearningStore> LearningsAsync(CaptureItem item, List<TryLine> recorded, CancellationToken ct)
    {
        var own = (await sources.Learnings.ListForItemAsync(owner.For(item), item.Id, ct)).ToDictionary(l => l.Id);
        var known = new Dictionary<string, Learning>();
        return ReadOnlyStore.Over(sources.Learnings,
            (nameof(ILearningStore.CandidatesAsync), a => Candidates(a)),
            (nameof(ILearningStore.ListForItemAsync), _ => Task.FromResult<IReadOnlyList<Learning>>([])),
            (nameof(ILearningStore.GetAsync), _ => Task.FromResult<LearningDetail?>(null)),
            (nameof(ILearningStore.ReplaceForItemAsync), a =>
            {
                var entries = (IReadOnlyList<LearningEntry>)a[2]!;
                foreach (var entry in entries)
                {
                    recorded.Add(LearningLine(entry.Text, entry.Why, entry.How, entry.Quote));
                    if (entry.JoinId is { } join && known.TryGetValue(join, out var other) && (!own.ContainsKey(join) || other.Links > 1))
                    {
                        recorded.Add(new TryLine("same as", entry.Text, other.Text));
                    }

                    if (entry.AskId is { } ask && known.TryGetValue(ask, out var asked))
                    {
                        recorded.Add(new TryLine("asks if same", entry.Text, asked.Text));
                    }
                }

                return Task.FromResult(new ReplaceResult(entries.Select(_ => NewId()).ToList()));
            }));

        async Task<IReadOnlyList<Learning>> Candidates(object?[] a)
        {
            var found = await sources.Learnings.CandidatesAsync((KnowledgeOwner)a[0]!, (string)a[1]!, (IReadOnlyList<string>)a[2]!, (int)a[3]!, (CancellationToken)a[4]!);
            foreach (var learning in found)
            {
                known[learning.Id] = learning;
            }

            return found;
        }
    }

    private static string NewId() => Guid.NewGuid().ToString();

    private sealed class NoHold(ItemOwner? owner) : IItemHold
    {
        public ItemOwner? Owner => owner;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static IEnumerable<JsonElement> Elements(JsonElement? root, string name) =>
        root is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
            : [];

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static IReadOnlyList<TryLine> SummaryLines(string? summary, JsonElement? result)
    {
        var lines = new List<TryLine>();
        if (summary is not null)
        {
            lines.Add(new TryLine("summary", "summary", summary));
        }

        if (result is { } r && Text(r, "title") is { Length: > 0 } title)
        {
            lines.Add(new TryLine("title", "title", title));
        }

        lines.AddRange(Elements(result, "suggestedTags").Select(t => new TryLine("tag", Text(t, "tag"))));
        return lines;
    }

    private static IReadOnlyList<TryLine> DistilLines(JsonElement? result) =>
    [
        .. Elements(result, "topics").Select(t => new TryLine("topic", Text(t, "name"))),
        .. Elements(result, "entities").Select(e => new TryLine("entity", Text(e, "name"), Text(e, "type"))),
        .. Elements(result, "questions").Where(q => q.ValueKind == JsonValueKind.String).Select(q => new TryLine("question", q.GetString()!)),
    ];

    private static IReadOnlyList<TryLine> ThingLines(JsonElement? result) =>
        Elements(result, "things")
            .Select(t => new TryLine(Text(t, "kind"), Text(t, "name"),
                string.Join(' ', new[] { Text(t, "name"), Text(t, "status"), Text(t, "url") }.Where(p => p.Length > 0))))
            .ToList();

    private static IReadOnlyList<TryLine> ArticleLines(JsonElement? result) =>
        Elements(result, "articles")
            .Select(a => new TryLine("article", Text(a, "about"), string.Join(' ', new[] { Text(a, "status"), Text(a, "url"), Text(a, "reason") }.Where(p => p.Length > 0))))
            .ToList();
}
