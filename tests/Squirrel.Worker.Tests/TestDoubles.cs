using System.Net;
using System.Text;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>A clock that moves only when a test sets it.</summary>
public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>An HTTP handler that answers with <paramref name="respond"/> and records each request.</summary>
public sealed class StubHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public static HttpResponseMessage Html(string html, string contentType = "text/html; charset=utf-8", HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(html)) { Headers = { { "Content-Type", contentType } } } };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        var response = respond(request);
        response.RequestMessage ??= request;
        return Task.FromResult(response);
    }
}

/// <summary>A Claude Code CLI that returns a fixed result and records each call.</summary>
public sealed class FakeClaudeCli(Func<ClaudeCliResult> result) : IClaudeCli
{
    public List<(IReadOnlyList<string> Arguments, string Stdin)> Calls { get; } = [];

    public static ClaudeCliResult Success(string summary, params string[] tags) => WithTitle(summary, "A title", tags);

    public static ClaudeCliResult WithTitle(string summary, string title, params string[] tags) => new(0, System.Text.Json.JsonSerializer.Serialize(new
    {
        type = "result",
        is_error = false,
        result = "",
        modelUsage = new Dictionary<string, object> { ["claude-sonnet-x"] = new { } },
        structured_output = new { summary, title, tags },
    }), "");

    public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Add((arguments, stdin));
        return Task.FromResult(result());
    }
}

/// <summary>A handler whose behavior a test sets.</summary>
public sealed class FakeHandler(string step, string name, Func<PipelineContext, StepOutcome> run, string version = "1",
    Func<CaptureItem, bool>? canHandle = null, IReadOnlyList<string>? inputs = null, IReadOnlyList<string>? outputs = null) : IHandler
{
    public IReadOnlyList<string> Outputs => outputs ?? [];

    public int Runs { get; private set; }

    public string Step => step;

    public string Name => name;

    public string Version => version;

    public IReadOnlyList<string> Inputs => inputs ?? [];

    public bool CanHandle(CaptureItem item) => canHandle?.Invoke(item) ?? true;

    public Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        Runs++;
        return Task.FromResult(run(context));
    }
}

public static class Items
{
    public static CaptureItem New(string id, string status = "captured", string receivedAt = "2026-11-29T10:00:00.000Z", string url = "https://example.com/a", string[]? tags = null) =>
        new(id, 2, url, "Shared title", null, null, SourceTypes.FromUrl(url), status, receivedAt, receivedAt, "pwa/1", null, [], tags ?? [], null, receivedAt);
}

public sealed class QueueClaude(params Func<ClaudeCliResult>[] results) : IClaudeCli
{
    private readonly Queue<Func<ClaudeCliResult>> next = new(results);

    public List<(IReadOnlyList<string> Arguments, string Stdin)> Calls { get; } = [];

    public static ClaudeCliResult Structured(object output) => new(0, System.Text.Json.JsonSerializer.Serialize(new
    {
        type = "result",
        is_error = false,
        result = "",
        structured_output = output,
    }), "");

    public Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Add((arguments, stdin));
        return Task.FromResult(next.TryDequeue(out var result) ? result() : throw new InvalidOperationException("No call expected."));
    }
}
