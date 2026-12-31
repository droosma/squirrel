using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Step learnings (D928; docs/pipeline-contract.md "Step `learnings`").</summary>
public sealed class ItemLearnings(IClaudeCli cli, ILearningStore learnings, IKnowledgeStore knowledge, IContentStore content, IStepStore steps,
    FallbackOwner instanceOwner, ClaudeOptions options, IExtractStore extracts, ExtractKinds kinds, ILogger<ItemLearnings> log) : IHandler
{
    public static readonly string CurrentVersion = PromptFile.HandlerVersion(LearningPrompt.Extract, LearningPrompt.Compare, LearningPrompt.Confirm);

    public const int MaxCreatorLength = 200;

    private const string PersonType = "person";

    private readonly ConcurrentDictionary<KnowledgeOwner, SemaphoreSlim> turns = new();

    private readonly int maxFacts = kinds.Find(ExtractKinds.Facts)?.Max ?? 0;

    public string Step => PipelineSteps.Learnings;

    public string Name => "ItemLearnings";

    public string Version => CurrentVersion;

    public string Configuration =>
        $"model={options.Model}\nmaxTextChars={LearningPrompt.MaxTextChars}\nmaxKnown={LearningPrompt.MaxKnown}\n"
        + $"extractPrompt={LearningPrompt.ExtractSystemPrompt(SourceTypes.Web, maxFacts)}\nextractSchema={LearningPrompt.Extract.Schema}\n"
        + $"comparePrompt={LearningPrompt.Compare.SystemText()}\ncompareSchema={LearningPrompt.Compare.Schema}\n"
        + $"confirmPrompt={LearningPrompt.Confirm.SystemText()}\nconfirmSchema={LearningPrompt.Confirm.Schema}"
        + PromptFile.ModelOverrides(LearningPrompt.Extract, LearningPrompt.Compare, LearningPrompt.Confirm);

    public IReadOnlyList<string> Inputs => [Artifacts.Text, Artifacts.Title];

    public bool CanHandle(CaptureItem item) => LearningPrompt.Limit(item.SourceType) > 0;

    private sealed class Tally
    {
        public int Learnings;
        public int Joined;
        public int Asked;
        public int Calls;
        public int CharsIn;
        public int CharsOut;

        public JsonObject Result() => new()
        {
            ["learnings"] = Learnings,
            ["joined"] = Joined,
            ["asked"] = Asked,
            ["calls"] = Calls,
            ["charsIn"] = CharsIn,
            ["charsOut"] = CharsOut,
        };
    }

    private sealed class Stopped(StepOutcome outcome) : Exception
    {
        public StepOutcome Outcome { get; } = outcome;
    }

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var owner = instanceOwner.Current.For(context.Item);
        var turn = turns.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken);
        var tally = new Tally();
        try
        {
            await LearnAsync(owner, context, tally, cancellationToken);
            return StepOutcome.Done(tally.Result());
        }
        catch (Stopped stopped)
        {
            return stopped.Outcome;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            log.LogWarning(ex, "{ItemId}: the learnings could not be written.", context.Item.Id);
            var result = tally.Result();
            result["error"] = ex.Message;
            return StepOutcome.Done(result);
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task LearnAsync(KnowledgeOwner owner, PipelineContext context, Tally tally, CancellationToken cancellationToken)
    {
        var item = context.Item;
        var text = context.Text ?? throw new InvalidOperationException("The learnings step needs extracted text.");
        var output = await CallAsync(LearningPrompt.Extract.Arguments(options.Model,
                LearningPrompt.ExtractLimit(item.SourceType), LearningPrompt.FactLimit(item.SourceType, maxFacts)),
            LearningPrompt.ExtractInput(context.Title, item.SourceType, text), tally, cancellationToken);
        var extracted = LearningPrompt.Learnings(output, item.SourceType, text);
        var facts = LearningPrompt.Facts(output, item.SourceType, maxFacts, text);
        var entries = await CompareAsync(owner, item.Id, extracted, tally, cancellationToken);
        var creator = await CreatorAsync(item, cancellationToken);

        await using var hold = await knowledge.HoldItemAsync(item.Id, cancellationToken);
        if (hold is null)
        {
            return;
        }

        // A merge of users can have moved the item: write for the owner that it has now.
        owner = await instanceOwner.HeldAsync(hold.Owner, cancellationToken);

        await context.ConfirmLeaseAsync(cancellationToken);
        var ids = (await learnings.ReplaceForItemAsync(owner, item.Id, entries, cancellationToken)).Ids;
        await extracts.ReplaceAsync(item.Id, ExtractKinds.Facts, facts, LearningPrompt.Extract.Version, cancellationToken);
        tally.Learnings = ids.Count;
        var stored = await learnings.ListForItemAsync(owner, item.Id, cancellationToken);
        tally.Joined = stored.Count(l => l.Links > 1);
        foreach (var (entry, id) in entries.Zip(ids))
        {
            if (entry.AskId is not null && (await learnings.GetAsync(owner, id, cancellationToken))?.Asks.Any(a => a.Id == entry.AskId) == true)
            {
                tally.Asked++;
            }
        }

        if (creator is not null)
        {
            var person = await knowledge.UpsertEntityAsync(owner, PersonType, creator, [], cancellationToken);
            await knowledge.RemoveLinksAsync(owner, KnowledgeModel.CreatedBy, item.Id, person.Id, cancellationToken);
            await knowledge.AddLinkAsync(owner, new KnowledgeLink(KnowledgeModel.CreatedBy, item.Id, person.Id, "model", item.Id), cancellationToken);
        }
    }

    private async Task<IReadOnlyList<LearningEntry>> CompareAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<ExtractedLearning> extracted, Tally tally,
        CancellationToken cancellationToken)
    {
        if (extracted.Count == 0)
        {
            return [];
        }

        var fresh = extracted.Select((l, i) => new ComparedLearning($"n{i + 1}", l.Text, l.Why, l.How)).ToList();
        var known = (await learnings.CandidatesAsync(owner, itemId, fresh.Select(f => $"{f.Text} {f.Why} {f.How}").ToList(), LearningPrompt.MaxKnown, cancellationToken))
            .Select(l => new ComparedLearning(l.Id, l.Text, l.Why, l.How)).ToList();
        IReadOnlyList<LearningDecision> decisions = fresh.Select(f => new LearningDecision(f.Id, LearningAction.New, null)).ToList();
        if (known.Count > 0)
        {
            decisions = LearningPrompt.Decisions(await CallAsync(LearningPrompt.Compare.Arguments(options.Model),
                LearningPrompt.CompareInput(fresh, known), tally, cancellationToken), fresh, known);
            if (LearningPrompt.ConfirmInput(decisions, fresh, known) is { } doubtful)
            {
                decisions = LearningPrompt.Confirmed(await CallAsync(LearningPrompt.Confirm.Arguments(options.Model),
                    doubtful, tally, cancellationToken), decisions);
            }
        }

        return extracted.Zip(decisions, (l, d) => (Learning: l, Decision: d))
            .Select((x, position) => new LearningEntry(x.Learning.Text, x.Learning.Why, x.Learning.How, x.Learning.Quote, position,
                x.Decision.Action == LearningAction.Join ? x.Decision.KnownId : null,
                x.Decision.Action == LearningAction.Ask ? x.Decision.KnownId : null,
                x.Decision.Reason))
            .ToList();
    }

    private async Task<string> CallAsync(IReadOnlyList<string> arguments, string stdin, Tally tally, CancellationToken cancellationToken)
    {
        tally.Calls++;
        tally.CharsIn += arguments.Sum(a => a.Length) + stdin.Length;
        var output = await cli.RunAsync(arguments, stdin, options.Timeout, cancellationToken);
        tally.CharsOut += output.Stdout.Length;
        var envelope = ClaudeOutput.ParseEnvelope(output);
        return envelope.Kind switch
        {
            ClaudeOutputKind.AuthFailure => throw new Stopped(StepOutcome.Stop(StepStatus.BlockedAuth, envelope.Error!)),
            ClaudeOutputKind.QuotaLimit => throw new Stopped(StepOutcome.Stop(StepStatus.BlockedQuota, envelope.Error!)),
            ClaudeOutputKind.Error => throw new InvalidOperationException(envelope.Error),
            _ => output.Stdout,
        };
    }

    private async Task<string?> CreatorAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        var name = item.SourceType switch
        {
            SourceTypes.Instagram => await ExtractAuthorAsync(item.Id, cancellationToken),
            SourceTypes.YouTube => Field(await content.ReadAsync(item.Id, Artifacts.VideoJson, cancellationToken), "uploader"),
            SourceTypes.Podcast => Field(await content.ReadAsync(item.Id, Artifacts.EpisodeJson, cancellationToken), "show"),
            _ => null,
        };
        var clean = CaptureValidator.Truncate(SummaryPrompt.WithoutControlCharacters(name ?? "").Trim(), MaxCreatorLength)!.Trim();
        return clean.Length == 0 ? null : clean;
    }

    private async Task<string?> ExtractAuthorAsync(string itemId, CancellationToken cancellationToken) =>
        (await steps.LatestStepsAsync([itemId], PipelineSteps.Extract, cancellationToken)).GetValueOrDefault(itemId)?.Result is { ValueKind: JsonValueKind.Object } result
        && result.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.String
            ? author.GetString()
            : null;

    private static string? Field(string? json, string name) =>
        json is not null && JsonNode.Parse(json) is JsonObject o && o[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
