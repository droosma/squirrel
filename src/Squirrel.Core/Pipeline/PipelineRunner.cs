using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

public enum RunOutcome
{
    /// <summary>The run ended with a final item status (Status).</summary>
    Finished,

    /// <summary>The item was deleted. Nothing more was written.</summary>
    ItemGone,

    /// <summary>A handler threw. The worker retries the job later (Error says why).</summary>
    Transient,
}

/// <summary><c>FollowUpStep</c> is set when the run stopped before a step that runs in its own lane (D83): the worker then queues a reprocess job for it.</summary>
public sealed record PipelineResult(RunOutcome Outcome, string? Status = null, string? Error = null, string? FollowUpStep = null, bool StepLimit = false);

/// <summary>
/// The in-process pipeline runner (D5, D51): runs the item's plan in order, passes artifacts through the context and the content store,
/// and writes each step result with run id, handler name, version and config hash (D6) to the step store.
/// Sets the item status: processing, then summarised, processed, needs-extractor, blocked-auth or failed.
/// Every write checks that the item still exists, so a deleted item is never created again.
/// </summary>
public sealed class PipelineRunner(
    HandlerRegistry registry, ICaptureStore store, IContentStore content, IStepStore steps, TimeProvider time, ILogger<PipelineRunner> logger)
{
    private static readonly PipelineResult Gone = new(RunOutcome.ItemGone);

    /// <summary>
    /// Runs the plan for the item. <paramref name="fromStep"/> starts at that step when the content store holds what it needs.
    /// The steps <see cref="PipelineSteps.Follow"/>, <see cref="PipelineSteps.Distil"/>, <see cref="PipelineSteps.Things"/>, <see cref="PipelineSteps.Confirm"/>, <see cref="PipelineSteps.Articles"/>, <see cref="PipelineSteps.Found"/>, <see cref="PipelineSteps.Learnings"/> and <see cref="PipelineSteps.Extracts"/> run only in a job of lane <see cref="QueueLanes.Knowledge"/>: any other run stops before it and returns it as the follow-up step (D83).
    /// With <paramref name="statusWhenBlocked"/>, a limit or a login failure gives the item that status and not the blocked one.
    /// </summary>
    public async Task<PipelineResult> RunAsync(CaptureItem item, string? fromStep, CancellationToken cancellationToken, string? lane = null,
        Func<CancellationToken, Task>? confirmLease = null, string? statusWhenBlocked = null)
    {
        confirmLease ??= _ => Task.CompletedTask;
        await confirmLease(cancellationToken);
        if (await store.UpdatePipelineAsync(item.Id, i => i with { Status = CaptureStatus.Processing }, cancellationToken) is null)
        {
            return Gone;
        }

        var runId = Guid.NewGuid().ToString();
        var plan = await PlanAsync(item, cancellationToken);
        var context = new PipelineContext(item) { LeaseCheck = confirmLease };
        var start = await ResumeIndexAsync(item, plan, fromStep, context, cancellationToken);

        string? followUp = null;
        for (var index = start; index < plan.Count; index++)
        {
            var (step, handler) = plan[index];
            if (PipelineSteps.IsKnowledge(step) && lane != QueueLanes.Knowledge)
            {
                followUp = step;
                break;
            }

            await confirmLease(cancellationToken);
            if (handler is null)
            {
                var none = Record(runId, step, null, StepStatus.NeedsExtractor, Now(), null, $"No {step} handler for source type '{item.SourceType}'.");
                return await FinishAsync(item.Id, none, CaptureStatus.NeedsExtractor, cancellationToken);
            }

            var at = index + 1;
            if (await store.UpdatePipelineAsync(item.Id, i => i with { Status = CaptureStatus.Processing, Progress = new RunProgress(step, at, plan.Count) }, cancellationToken) is null)
            {
                return Gone;
            }

            var startedAt = Now();
            var clock = Stopwatch.StartNew();
            StepOutcome outcome;
            try
            {
                outcome = await handler.RunAsync(context, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("{ItemId} {Step} {Handler} v{Version}: transient failure after {Ms} ms: {Error}",
                    item.Id, step, handler.Name, handler.Version, clock.ElapsedMilliseconds, ex.Message);
                await confirmLease(cancellationToken);
                var failed = Record(runId, step, handler, StepStatus.Failed, startedAt, null, ex.Message);
                return await SaveAsync(item.Id, failed, null, cancellationToken)
                    ? new PipelineResult(RunOutcome.Transient, Error: $"{step}: {ex.Message}")
                    : Gone;
            }

            logger.LogInformation("{ItemId} {Step} {Handler} v{Version}: {Status} in {Ms} ms{Error}",
                item.Id, step, handler.Name, handler.Version, outcome.Status, clock.ElapsedMilliseconds, outcome.Error is null ? "" : ": " + outcome.Error);

            await confirmLease(cancellationToken);
            var written = context.TakeWritten();
            var record = Record(runId, step, handler, outcome.Status, startedAt, outcome.Result, outcome.Error);
            if (outcome.Status != StepStatus.Done)
            {
                if (statusWhenBlocked is not null && outcome.Status is StepStatus.BlockedQuota or StepStatus.BlockedAuth)
                {
                    return await SaveAsync(item.Id, record, statusWhenBlocked, cancellationToken)
                        ? new PipelineResult(RunOutcome.Finished, outcome.Status, record.Error, StepLimit: outcome.StepLimit)
                        : Gone;
                }

                return await FinishAsync(item.Id, record, outcome.Status, cancellationToken);
            }

            foreach (var (name, value) in written)
            {
                if (!await content.SaveAsync(item.Id, name, value, cancellationToken))
                {
                    return Gone;
                }
            }

            if (!await SaveAsync(item.Id, record, null, cancellationToken))
            {
                return Gone;
            }

            if (step == PipelineSteps.Summarise && statusWhenBlocked is not null)
            {
                statusWhenBlocked = CaptureStatus.Summarised;
            }

            // Store the summary now, so a later failing step does not lose it.
            if (step == PipelineSteps.Summarise && context.Summary is { } summary
                && await store.UpdatePipelineAsync(item.Id, i => i with { Summary = summary }, cancellationToken) is null)
            {
                return Gone;
            }
        }

        await confirmLease(cancellationToken);
        if (!plan.Any(p => p.Step == PipelineSteps.Summarise))
        {
            return await SetStatusAsync(item.Id, i => i with { Status = CaptureStatus.Processed }, CaptureStatus.Processed, cancellationToken);
        }

        var result = await FinalStatusAsync(item, plan, start, context, runId, cancellationToken);
        return followUp is null || result.Status != CaptureStatus.Summarised ? result : result with { FollowUpStep = followUp };
    }

    /// <summary>True when a run from <paramref name="step"/> starts at that step and not at the first one.</summary>
    public async Task<bool> CanResumeAsync(CaptureItem item, string step, CancellationToken cancellationToken) =>
        await ResumeIndexAsync(item, await PlanAsync(item, cancellationToken), step, new PipelineContext(item), cancellationToken) > 0;

    private Task<IReadOnlyList<PlannedStep>> PlanAsync(CaptureItem item, CancellationToken cancellationToken) =>
        ThingTextHandler.ApplyAsync(registry.Plan(item), item, content, cancellationToken);

    private async Task<PipelineResult> FinalStatusAsync(CaptureItem item, IReadOnlyList<PlannedStep> plan, int start, PipelineContext context, string runId, CancellationToken cancellationToken)
    {
        // A run that starts after the summarise step (fromStep links) keeps the stored summary.
        var summariseRan = plan.Skip(start).Any(p => p.Step == PipelineSteps.Summarise);
        if (summariseRan && context.Summary is null)
        {
            var missing = Record(runId, PipelineSteps.Pipeline, null, StepStatus.Failed, Now(), null, "The summary step gave no summary.", "PipelineRunner");
            return await FinishAsync(item.Id, missing, CaptureStatus.Failed, cancellationToken);
        }

        return await SetStatusAsync(item.Id, i => i with { Status = CaptureStatus.Summarised, Summary = context.Summary ?? i.Summary, Links = context.Links ?? i.Links, DisplayTitle = DisplayTitleFor(context.Links ?? i.Links, context.Get(Artifacts.SummaryTitle), context.Title) }, CaptureStatus.Summarised, cancellationToken);
    }

    /// <summary>The list heading (D60, D62, D138, D1112): the summary title, else the first confirmed link title, else the extracted title, cut at the end of a word, else null.</summary>
    internal static string? DisplayTitleFor(IReadOnlyList<ItemLink>? links, string? summaryTitle, string? extracted) =>
        Heading(summaryTitle) ?? Heading(links?.FirstOrDefault(l => l.Status == LinkStatus.Confirmed)?.Title) ?? Heading(extracted);

    private static string? Heading(string? title) =>
        title is null || TextCut.AtWord(title.Trim(), CaptureValidator.MaxDisplayTitleLength) is not { Length: > 0 } cut ? null : cut;

    /// <summary>Sets status failed with a worker-level step result that says why (D18). False when the item is gone.</summary>
    public async Task<bool> MarkFailedAsync(string itemId, string error, CancellationToken cancellationToken)
    {
        var record = Record(Guid.NewGuid().ToString(), PipelineSteps.Pipeline, null, StepStatus.Failed, Now(), null, error, "Worker");
        return (await FinishAsync(itemId, record, CaptureStatus.Failed, cancellationToken)).Outcome != RunOutcome.ItemGone;
    }

    /// <summary>
    /// The plan index to start at: the index of <paramref name="fromStep"/> when the content store holds every input that the steps
    /// from there on need and do not write themselves (those inputs go into the context), else 0 (the whole plan).
    /// </summary>
    private async Task<int> ResumeIndexAsync(CaptureItem item, IReadOnlyList<PlannedStep> plan, string? fromStep, PipelineContext context, CancellationToken cancellationToken)
    {
        var index = plan.Select(p => p.Step).ToList().IndexOf(fromStep is PipelineSteps.Repos or PipelineSteps.Articles ? PipelineSteps.Things : fromStep ?? "");
        if (index <= 0)
        {
            return 0;
        }

        if (item.Summary is null && plan.Take(index).Any(p => p.Step == PipelineSteps.Summarise))
        {
            return 0;
        }

        var needed = new List<string>();
        var produced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in plan.Skip(index).Select(p => p.Handler).TakeWhile(h => h is not null))
        {
            needed.AddRange(handler!.Inputs.Where(input => !produced.Contains(input)));
            produced.UnionWith(handler.Outputs);
        }

        foreach (var name in needed.Distinct())
        {
            if (await content.ReadAsync(item.Id, name, cancellationToken) is not { } value)
            {
                logger.LogInformation("{ItemId}: artifact {Artifact} is not stored; the run starts at the first step instead of {Step}.", item.Id, name, fromStep);
                return 0;
            }

            context.Load(name, value);
        }

        // Optional: the summary title of an earlier run (a run from links does not write it again).
        if (plan.Take(index).Any(p => p.Step == PipelineSteps.Summarise) && await content.ReadAsync(item.Id, Artifacts.SummaryTitle, cancellationToken) is { } summaryTitle)
        {
            context.Load(Artifacts.SummaryTitle, summaryTitle);
        }

        return index;
    }

    private async Task<PipelineResult> FinishAsync(string itemId, CaptureStep record, string status, CancellationToken cancellationToken) =>
        await SaveAsync(itemId, record, status, cancellationToken) ? new PipelineResult(RunOutcome.Finished, status, record.Error) : Gone;

    private async Task<PipelineResult> SetStatusAsync(string itemId, Func<CaptureItem, CaptureItem> change, string status, CancellationToken cancellationToken) =>
        await store.UpdatePipelineAsync(itemId, i => change(i) with { Progress = null }, cancellationToken) is null ? Gone : new PipelineResult(RunOutcome.Finished, status);

    /// <summary>
    /// Writes the result to the step store (history) and sets <paramref name="status"/> when it is not null. False when the item is gone.
    /// </summary>
    private async Task<bool> SaveAsync(string itemId, CaptureStep record, string? status, CancellationToken cancellationToken)
    {
        if (!await steps.AddAsync(itemId, record, cancellationToken))
        {
            return false;
        }

        return status is null || await store.UpdatePipelineAsync(itemId, i => i with { Status = status, Progress = null }, cancellationToken) is not null;
    }

    private string Now() => CaptureValidator.FormatTimestamp(time.GetUtcNow());

    /// <summary>A step result. Without a handler: handler <paramref name="name"/> (default "none"), version "0" (or "1" for a named worker result), no config hash.</summary>
    private CaptureStep Record(string runId, string step, IHandler? handler, string status, string startedAt, JsonObject? result, string? error, string? name = null) =>
        new(step, handler?.Name ?? name ?? "none", handler?.Version ?? (name is null ? "0" : "1"), status, startedAt, Now(),
            result is null ? null : JsonSerializer.SerializeToElement(result), error, runId, handler is null ? null : StepConfig.Hash(handler));
}
