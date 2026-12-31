using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squirrel.Core;

/// <summary>
/// One pipeline handler (D5): it does one step for the items it can handle. Name, version and config hash go into the step result (D6, D51).
/// A handler is idempotent. It throws for a transient failure (the worker retries the job later, D18)
/// and returns a non-done outcome for a final one. It reads its inputs from the context and writes its outputs there (artifacts).
/// </summary>
public interface IHandler
{
    /// <summary>The step this handler does: one of <see cref="PipelineSteps.InOrder"/>.</summary>
    string Step { get; }

    string Name { get; }

    string Version { get; }

    /// <summary>Everything besides name and version that changes the output: prompt text, model, relevant options. Goes into the config hash.</summary>
    string Configuration => "";

    /// <summary>The artifacts this handler reads (<see cref="Artifacts"/>). A resume needs them in the content store.</summary>
    IReadOnlyList<string> Inputs => [];

    /// <summary>The artifacts this handler writes. The runner stores them when the step is done.</summary>
    IReadOnlyList<string> Outputs => [];

    /// <summary>True when this handler can do its step for the item (by sourceType or URL).</summary>
    bool CanHandle(CaptureItem item);

    Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken);
}

/// <summary>
/// What one run passes from step to step: a keyed bag of artifacts (D51). The runner fills it from the content store on a resume
/// and stores what a done step wrote. The typed properties are views on the bag.
/// </summary>
public sealed class PipelineContext(CaptureItem item)
{
    private readonly Dictionary<string, string> artifacts = new(StringComparer.Ordinal);
    private readonly HashSet<string> written = new(StringComparer.Ordinal);

    public CaptureItem Item { get; } = item;

    /// <summary>Set by the summary step. The runner stores it as the item summary.</summary>
    public string? Summary { get; set; }

    /// <summary>Set by the links step (D59). The runner stores it as the item links.</summary>
    public IReadOnlyList<ItemLink>? Links { get; set; }

    /// <summary>The worker's renewal of the lease of the run. Absent without a worker.</summary>
    public Func<CancellationToken, Task>? LeaseCheck { private get; init; }

    /// <summary>
    /// A handler calls this before it writes into its own store (docs/pipeline-contract.md "Worker rules").
    /// Throws <see cref="OperationCanceledException"/> when the lease is lost.
    /// </summary>
    public Task ConfirmLeaseAsync(CancellationToken cancellationToken) => LeaseCheck?.Invoke(cancellationToken) ?? Task.CompletedTask;

    /// <summary>The fetched page (artifacts page.html and page.json).</summary>
    public FetchedPage? Page
    {
        get => Get(Artifacts.Html) is { } html && Get(Artifacts.Page) is { } json && JsonSerializer.Deserialize<PageInfo>(json, SquirrelJson.Options) is { } info
            ? new FetchedPage(new Uri(info.FinalUrl), info.ContentType, html)
            : null;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Set(Artifacts.Html, value.Html);
            Set(Artifacts.Page, JsonSerializer.Serialize(new PageInfo(value.FinalUrl.AbsoluteUri, value.ContentType), SquirrelJson.Options));
        }
    }

    /// <summary>The main text (artifact text). Set by the extract step.</summary>
    public string? Text
    {
        get => Get(Artifacts.Text);
        set => Set(Artifacts.Text, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>The page title (artifact title; empty is stored for none). Set by the extract step.</summary>
    public string? Title
    {
        get => Get(Artifacts.Title) is { Length: > 0 } title ? title : null;
        set => Set(Artifacts.Title, value ?? "");
    }

    public string? Get(string name) => artifacts.GetValueOrDefault(name);

    public void Set(string name, string value)
    {
        artifacts[name] = value;
        written.Add(name);
    }

    /// <summary>Puts a stored artifact into the bag without marking it as written in this run.</summary>
    internal void Load(string name, string value) => artifacts[name] = value;

    /// <summary>The artifacts written since the last call, with their values. Clears the list.</summary>
    internal IReadOnlyList<KeyValuePair<string, string>> TakeWritten()
    {
        var result = written.Select(name => KeyValuePair.Create(name, artifacts[name])).ToList();
        written.Clear();
        return result;
    }

    private sealed record PageInfo(string FinalUrl, string ContentType);
}

/// <summary>A fetched HTML page.</summary>
public sealed record FetchedPage(Uri FinalUrl, string ContentType, string Html);

/// <summary>The result of one step. Status is a <see cref="StepStatus"/> value. Result goes into the step result.</summary>
public sealed record StepOutcome(string Status, JsonObject? Result, string? Error)
{
    /// <summary>A <c>blocked-quota</c> from a limit of the step itself, not from Claude: the backfill does not wait for it.</summary>
    public bool StepLimit { get; init; }

    public static StepOutcome Done(JsonObject result) => new(StepStatus.Done, result, null);

    /// <summary>A final outcome that stops the run: needs-extractor, blocked-auth or failed.</summary>
    public static StepOutcome Stop(string status, string error, JsonObject? result = null) => new(status, result, error);
}

/// <summary>One entry of a plan: the step and its handler, or null when no handler can do the step for the item.</summary>
public sealed record PlannedStep(string Step, IHandler? Handler);

/// <summary>
/// Builds the plan of an item (D51): for each step in the step order, the first registered handler that can handle the item.
/// So register specific handlers before generic ones. No DAG: the plan is a list that the runner runs in order.
/// </summary>
public sealed class HandlerRegistry(IEnumerable<IHandler> handlers, IReadOnlyList<string>? steps = null)
{
    private readonly IReadOnlyList<IHandler> handlers = handlers.ToList();
    private readonly IReadOnlyList<string> steps = steps ?? PipelineSteps.InOrder;

    /// <summary>The optional steps <see cref="PipelineSteps.Links"/>, <see cref="PipelineSteps.Follow"/>, <see cref="PipelineSteps.Distil"/>, <see cref="PipelineSteps.Things"/>, <see cref="PipelineSteps.Confirm"/>, <see cref="PipelineSteps.Articles"/>, <see cref="PipelineSteps.Found"/>, <see cref="PipelineSteps.Learnings"/> and <see cref="PipelineSteps.Extracts"/> are left out of the plan when no handler can do them.</summary>
    public IReadOnlyList<PlannedStep> Plan(CaptureItem item) =>
        steps.Select(step => new PlannedStep(step, handlers.FirstOrDefault(h => h.Step == step && h.CanHandle(item))))
            .Where(p => p.Handler is not null || p.Step != PipelineSteps.Links && !PipelineSteps.IsKnowledge(p.Step)).ToList();
}

/// <summary>The config hash of a handler (docs/pipeline-contract.md, "Step results and history").</summary>
public static class StepConfig
{
    public static string Hash(IHandler handler) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{handler.Name}\n{handler.Version}\n{handler.Configuration}")))[..16];
}
