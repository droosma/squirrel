using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Step extracts (docs/pipeline-contract.md "Step `extracts`"): one call and the rows for every kind that has its own prompt file.</summary>
public sealed class ItemExtracts(IClaudeCli cli, IExtractStore extracts, ExtractKinds kinds, IReadOnlyDictionary<string, PromptFile> prompts,
    ClaudeOptions options, ILogger<ItemExtracts> log) : IHandler
{
    private readonly IReadOnlyList<(ExtractKind Kind, PromptFile Prompt)> own = OwnKinds(kinds, prompts);

    /// <summary>The kinds that have a call of their own: those with a file <c>extracts.&lt;kind&gt;.md</c>, in the order of the list.</summary>
    public static IReadOnlyList<(ExtractKind Kind, PromptFile Prompt)> OwnKinds(ExtractKinds kinds, IReadOnlyDictionary<string, PromptFile> prompts) =>
    [
        .. from kind in kinds.All
           from prompt in prompts.Values
           where prompt.Kind == kind.Name
           select (kind, prompt),
    ];

    public string Step => PipelineSteps.Extracts;

    public string Name => "ItemExtracts";

    /// <summary>The sum of the versions of the files, so a new file raises it and older items get the new kind.</summary>
    public string Version => Math.Max(1, own.Sum(k => k.Prompt.Version)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string Configuration =>
        $"model={options.Model}\nmaxTextChars={LearningPrompt.MaxTextChars}"
        + string.Concat(own.Select(k => $"\nkind={k.Kind.Name}\nmax={k.Kind.Max}\nprompt={k.Prompt.SystemText(Limit(k.Kind))}\nschema={k.Prompt.Schema}"))
        + PromptFile.ModelOverrides([.. own.Select(k => k.Prompt)]);

    public IReadOnlyList<string> Inputs => [Artifacts.Text, Artifacts.Title];

    public bool CanHandle(CaptureItem item) => own.Count > 0 && SourceTypes.HasLearnings(item.SourceType);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var item = context.Item;
        var text = context.Text ?? throw new InvalidOperationException("The extracts step needs extracted text.");
        var entries = 0;
        var calls = 0;
        var errors = new List<string>();
        foreach (var (kind, prompt) in own)
        {
            try
            {
                calls++;
                var output = await cli.RunAsync(prompt.Arguments(options.Model, Limit(kind)),
                    LearningPrompt.ExtractInput(context.Title, item.SourceType, text), options.Timeout, cancellationToken);
                var envelope = ClaudeOutput.ParseEnvelope(output);
                switch (envelope.Kind)
                {
                    case ClaudeOutputKind.AuthFailure:
                        return StepOutcome.Stop(StepStatus.BlockedAuth, envelope.Error!);
                    case ClaudeOutputKind.QuotaLimit:
                        return StepOutcome.Stop(StepStatus.BlockedQuota, envelope.Error!);
                    case ClaudeOutputKind.Error:
                        throw new InvalidOperationException(envelope.Error);
                }

                var found = LearningPrompt.KindEntries(output.Stdout, kind.Max, text);
                await context.ConfirmLeaseAsync(cancellationToken);
                if (await extracts.ReplaceAsync(item.Id, kind.Name, found, prompt.Version, cancellationToken))
                {
                    entries += found.Count;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "{ItemId}: the {Kind} entries could not be written.", item.Id, kind.Name);
                errors.Add($"{kind.Name}: {ex.Message}");
            }
        }

        var result = new JsonObject { ["entries"] = entries, ["calls"] = calls };
        if (errors.Count > 0)
        {
            result["error"] = string.Join(" ", errors);
        }

        return StepOutcome.Done(result);
    }

    private static (string, string) Limit(ExtractKind kind) => ("limit", kind.Max.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
