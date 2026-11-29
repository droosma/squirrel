using System.Text.Json.Nodes;

namespace Squirrel.Core;

/// <summary>
/// One pipeline handler (D5): it does one step for the items it can handle. Name and version go into the step result (D6).
/// A handler is idempotent. It throws for a transient failure (the worker retries the job later, D18)
/// and returns a non-done outcome for a final one.
/// </summary>
public interface IHandler
{
    /// <summary>The step this handler does: one of <see cref="PipelineSteps.InOrder"/>.</summary>
    string Step { get; }

    string Name { get; }

    string Version { get; }

    /// <summary>True when this handler can do its step for the item (by sourceType or URL).</summary>
    bool CanHandle(CaptureItem item);

    Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken);
}

/// <summary>What one run of the pipeline passes from step to step. Handlers read the output of earlier steps and set their own.</summary>
public sealed class PipelineContext(CaptureItem item)
{
    public CaptureItem Item { get; } = item;

    /// <summary>Set by the fetch step.</summary>
    public FetchedPage? Page { get; set; }

    /// <summary>The main text. Set by the extract step, or loaded from the content store for a reprocess from the summary step.</summary>
    public string? Text { get; set; }

    /// <summary>The page title. Set by the extract step.</summary>
    public string? Title { get; set; }

    /// <summary>Set by the summary step. The runner stores it as the item summary.</summary>
    public string? Summary { get; set; }
}

/// <summary>A fetched HTML page. Html is held in memory only: it is not stored.</summary>
public sealed record FetchedPage(Uri FinalUrl, string ContentType, string Html);

/// <summary>
/// The result of one step. Status is a <see cref="StepStatus"/> value. Result goes into the step result.
/// Content is large text: the runner keeps it in the content store and puts contentRef and contentLength into Result.
/// </summary>
public sealed record StepOutcome(string Status, JsonObject? Result, string? Error, string? Content = null)
{
    public static StepOutcome Done(JsonObject result, string? content = null) => new(StepStatus.Done, result, null, content);

    /// <summary>A final outcome that stops the run: needs-extractor, blocked-auth or failed.</summary>
    public static StepOutcome Stop(string status, string error, JsonObject? result = null) => new(status, result, error);
}

/// <summary>Picks the handler for a step. The first registered handler that can handle the item wins, so register specific handlers before generic ones.</summary>
public sealed class HandlerRegistry(IEnumerable<IHandler> handlers)
{
    private readonly IReadOnlyList<IHandler> handlers = handlers.ToList();

    public IHandler? Find(string step, CaptureItem item) => handlers.FirstOrDefault(h => h.Step == step && h.CanHandle(item));
}
