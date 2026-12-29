using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squirrel.Core;

/// <summary>
/// The <c>fetch</c> and <c>extract</c> steps of an item with the artifact <c>thing</c> (docs/pipeline-contract.md "Items of things"):
/// they read the artifact and make no request.
/// </summary>
internal sealed class ThingTextHandler(string step, ThingContent thing) : IHandler
{
    public string Step => step;

    public string Name => "ThingText";

    public string Version => "1";

    public IReadOnlyList<string> Outputs => step == PipelineSteps.Extract ? [Artifacts.Text, Artifacts.Title] : [];

    public bool CanHandle(CaptureItem item) => true;

    public Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var result = new JsonObject { ["kind"] = thing.Kind, ["made"] = thing.Made };
        if (step == PipelineSteps.Extract)
        {
            context.Text = thing.Text;
            context.Title = context.Item.Title;
            result["textLength"] = thing.Text.Length;
        }

        return Task.FromResult(StepOutcome.Done(result));
    }

    public static async Task<IReadOnlyList<PlannedStep>> ApplyAsync(IReadOnlyList<PlannedStep> plan, CaptureItem item, IContentStore content,
        CancellationToken cancellationToken)
    {
        if (item.Client != CaptureClients.Found || await content.ReadAsync(item.Id, Artifacts.Thing, cancellationToken) is not { } json
            || JsonSerializer.Deserialize<ThingContent>(json, SquirrelJson.Options) is not { } thing)
        {
            return plan;
        }

        return plan.Select(p => p.Step is PipelineSteps.Fetch or PipelineSteps.Extract ? new PlannedStep(p.Step, new ThingTextHandler(p.Step, thing)) : p).ToList();
    }
}
