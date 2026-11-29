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

public sealed record PipelineResult(RunOutcome Outcome, string? Status = null, string? Error = null);

/// <summary>
/// The in-process pipeline runner (D5): fetch, extract, summarise. Writes each step result with handler name and version (D6)
/// and sets the item status: processing, then summarised, needs-extractor, blocked-auth or failed.
/// Every write goes through UpdatePipelineAsync, so a deleted item is never created again.
/// </summary>
public sealed class PipelineRunner(HandlerRegistry registry, ICaptureStore store, IContentStore content, TimeProvider time, ILogger<PipelineRunner> logger)
{
    private static readonly PipelineResult Gone = new(RunOutcome.ItemGone);

    /// <summary>Runs the steps for the item. <paramref name="fromStep"/> summarise reuses the stored extracted text when there is one.</summary>
    public async Task<PipelineResult> RunAsync(CaptureItem item, string? fromStep, CancellationToken cancellationToken)
    {
        if (await store.UpdatePipelineAsync(item.Id, i => i with { Status = CaptureStatus.Processing }, cancellationToken) is null)
        {
            return Gone;
        }

        var context = new PipelineContext(item);
        var steps = PipelineSteps.InOrder;
        if (fromStep == PipelineSteps.Summarise && await LoadTextAsync(item, context, cancellationToken))
        {
            steps = [PipelineSteps.Summarise];
        }

        foreach (var step in steps)
        {
            var handler = registry.Find(step, item);
            if (handler is null)
            {
                var none = Step(step, "none", "0", StepStatus.NeedsExtractor, Now(), null, $"No {step} handler for source type '{item.SourceType}'.");
                return await FinishAsync(item.Id, none, CaptureStatus.NeedsExtractor, cancellationToken);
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
                var failed = Step(step, handler.Name, handler.Version, StepStatus.Failed, startedAt, null, ex.Message);
                return await store.UpdatePipelineAsync(item.Id, i => i.WithStep(failed), cancellationToken) is null
                    ? Gone
                    : new PipelineResult(RunOutcome.Transient, Error: $"{step}: {ex.Message}");
            }

            logger.LogInformation("{ItemId} {Step} {Handler} v{Version}: {Status} in {Ms} ms{Error}",
                item.Id, step, handler.Name, handler.Version, outcome.Status, clock.ElapsedMilliseconds, outcome.Error is null ? "" : ": " + outcome.Error);

            var result = outcome.Result;
            if (outcome.Content is { } text)
            {
                var name = $"{step}/{handler.Name}/{handler.Version}";
                if (!await content.SaveAsync(item.Id, name, text, cancellationToken))
                {
                    return Gone;
                }

                result ??= [];
                result["contentRef"] = name;
                result["contentLength"] = text.Length;
            }

            var record = Step(step, handler.Name, handler.Version, outcome.Status, startedAt, result, outcome.Error);
            if (outcome.Status != StepStatus.Done)
            {
                return await FinishAsync(item.Id, record, outcome.Status, cancellationToken);
            }

            if (await store.UpdatePipelineAsync(item.Id, i => i.WithStep(record), cancellationToken) is null)
            {
                return Gone;
            }
        }

        if (context.Summary is null)
        {
            var missing = Step(PipelineSteps.Pipeline, "PipelineRunner", "1", StepStatus.Failed, Now(), null, "The summary step gave no summary.");
            return await FinishAsync(item.Id, missing, CaptureStatus.Failed, cancellationToken);
        }

        return await store.UpdatePipelineAsync(item.Id, i => i with { Status = CaptureStatus.Summarised, Summary = context.Summary }, cancellationToken) is null
            ? Gone
            : new PipelineResult(RunOutcome.Finished, CaptureStatus.Summarised);
    }

    /// <summary>Sets status failed with a worker-level step result that says why (D18). False when the item is gone.</summary>
    public async Task<bool> MarkFailedAsync(string itemId, string error, CancellationToken cancellationToken) =>
        (await FinishAsync(itemId, Step(PipelineSteps.Pipeline, "Worker", "1", StepStatus.Failed, Now(), null, error), CaptureStatus.Failed, cancellationToken))
        .Outcome != RunOutcome.ItemGone;

    private async Task<PipelineResult> FinishAsync(string itemId, CaptureStep record, string status, CancellationToken cancellationToken) =>
        await store.UpdatePipelineAsync(itemId, i => i.WithStep(record) with { Status = status }, cancellationToken) is null
            ? Gone
            : new PipelineResult(RunOutcome.Finished, status, record.Error);

    /// <summary>Loads the text of the latest done extract step. False when there is none.</summary>
    private async Task<bool> LoadTextAsync(CaptureItem item, PipelineContext context, CancellationToken cancellationToken)
    {
        var extract = item.Steps.LastOrDefault(s => s.Step == PipelineSteps.Extract && s.Status == StepStatus.Done);
        if (extract?.Result is not { ValueKind: JsonValueKind.Object } result
            || !result.TryGetProperty("contentRef", out var reference) || reference.ValueKind != JsonValueKind.String
            || await content.ReadAsync(item.Id, reference.GetString()!, cancellationToken) is not { } text)
        {
            return false;
        }

        context.Text = text;
        context.Title = result.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : item.Title;
        return true;
    }

    private string Now() => CaptureValidator.FormatTimestamp(time.GetUtcNow());

    private CaptureStep Step(string step, string handler, string version, string status, string startedAt, JsonObject? result, string? error) =>
        new(step, handler, version, status, startedAt, Now(), result is null ? null : JsonSerializer.SerializeToElement(result), error);
}
