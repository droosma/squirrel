using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>A backfill job with stand-in handlers of the steps: each has the step, the version and the input of the real one.</summary>
internal static class Backfills
{
    public static IHandler Distil => Handler(PipelineSteps.Distil, KnowledgeDistil.CurrentVersion);

    public static IHandler Learnings => Handler(PipelineSteps.Learnings, ItemLearnings.CurrentVersion, i => SourceTypes.HasLearnings(i.SourceType));

    public static IHandler Handler(string step, string version, Func<CaptureItem, bool>? canHandle = null) =>
        new FakeHandler(step, "Fake" + step, _ => StepOutcome.Done([]), version: version, canHandle: canHandle, inputs: [Artifacts.Text]);

    public static PipelineRunner Runner(HandlerRegistry registry, InMemoryCaptureStore store, TimeProvider time) =>
        new(registry, store, store, store, time, NullLogger<PipelineRunner>.Instance);

    public static BackfillJob Job(IReadOnlyList<IHandler> handlers, InMemoryCaptureStore store, IKnowledgeStore knowledge, IProcessingQueue queue,
        KnowledgeOptions options, BackfillBudget budget, TimeProvider time, KnowledgeOwner owner, IReadOnlyDictionary<string, OlderItems>? older = null,
        BackfillProgress? progress = null, IReadOnlyDictionary<string, PromptFile>? prompts = null)
    {
        var registry = new HandlerRegistry(handlers);
        var files = prompts ?? PromptFile.LoadAll();
        var runner = Runner(registry, store, time);
        var counter = progress ?? new BackfillProgress();
        return older is null
            ? new BackfillJob(store, store, knowledge, queue, registry, runner, files, owner, options, budget, counter)
            : new BackfillJob(store, store, knowledge, queue, registry, runner, files, owner, options, budget, counter) { Older = older };
    }
}
