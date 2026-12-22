using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>The one shape of an ask in every ask route (capture contract v11 "The ask shape").</summary>
public sealed record AskView(
    string Id,
    string Question,
    string Status,
    string? Answer,
    IReadOnlyList<string> Citations,
    JsonElement? Evidence,
    string CreatedAt,
    string? AnsweredAt,
    string? Error)
{
    public static AskView From(Ask ask) => new(
        ask.Id, ask.Question, ask.Status, ask.Answer, ask.Citations,
        ask.EvidenceJson is { } evidence ? JsonSerializer.Deserialize<JsonElement>(evidence) : null,
        ask.CreatedAt, ask.AnsweredAt, ask.Error);
}

/// <summary>The body of GET /api/asks.</summary>
public sealed record AskListResponse(IReadOnlyList<AskView> Items, string? ContinuationToken);

/// <summary>The asks routes (capture contract v11), scoped to the caller. Self-hosted host only (D47).</summary>
public sealed class AskEndpoints(IAskStore asks, IProcessingQueue queue, AllowList allowList, OwnerPolicy owners, ILogger<AskEndpoints> log)
{
    public const int DefaultPageSize = 20, MaxPageSize = 50, MaxQuestionLength = 500;

    /// <summary>POST /api/asks: 202 with the stored, queued ask.</summary>
    public async Task<EndpointResult> CreateAsync(CallerIdentity? caller, string body, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Question(body) is not { } raw)
        {
            return Invalid("invalid-body", "The body must be a JSON object with a string question.");
        }

        var question = CaptureValidator.StripNul(raw)!.Trim();
        return question.Length is 0 or > MaxQuestionLength
            ? Invalid("invalid-question", $"question must hold 1 to {MaxQuestionLength} characters.")
            : await StartAsync(Owner(caller!), question, ct);
    }

    /// <summary>GET /api/asks. <paramref name="q"/> returns all query string values of a parameter by name (none when absent).</summary>
    public async Task<EndpointResult> ListAsync(CallerIdentity? caller, Func<string, IReadOnlyList<string>> q, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        // An empty value counts as absent.
        string? First(string name) => q(name) is [var value, ..] && value.Length > 0 ? value : null;

        var size = DefaultPageSize;
        if (First("pageSize") is { } pageSize)
        {
            // Digits only; BigInteger so that a huge number is capped, not refused.
            if (!BigInteger.TryParse(pageSize, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                return Invalid("invalid-page-size", $"pageSize must be a whole number from 1 to {MaxPageSize}.");
            }

            size = (int)BigInteger.Min(number, MaxPageSize);
        }

        try
        {
            var page = await asks.ListAsync(Owner(caller!), First("continuationToken"), size, ct);
            return new EndpointResult(200, new AskListResponse([.. page.Items.Select(AskView.From)], page.ContinuationToken));
        }
        catch (InvalidContinuationTokenException)
        {
            return Invalid("invalid-continuation-token", "continuationToken must be a value from an earlier response.");
        }
    }

    /// <summary>GET /api/asks/{id}: 200, or 404 when the ask is not the caller's.</summary>
    public async Task<EndpointResult> GetAsync(CallerIdentity? caller, string id, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        return await asks.GetAsync(Owner(caller!), id, ct) is { } ask ? new EndpointResult(200, AskView.From(ask)) : NotFound(id);
    }

    /// <summary>POST /api/asks/{id}/rerun: 202 with a new ask of the same question, or 404.</summary>
    public async Task<EndpointResult> RerunAsync(CallerIdentity? caller, string id, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        var owner = Owner(caller!);
        return await asks.GetAsync(owner, id, ct) is { } ask ? await StartAsync(owner, ask.Question, ct) : NotFound(id);
    }

    private async Task<EndpointResult> StartAsync(ItemOwner owner, string question, CancellationToken ct)
    {
        var ask = await asks.CreateAsync(owner, question, ct);
        try
        {
            await queue.EnqueueAsync(new ProcessingMessage(ask.Id, ProcessingReason.Ask, Kind: JobKinds.Ask, Lane: QueueLanes.Ask), ct);
        }
        catch
        {
            // No job: without this the ask would stay pending for ever.
            await asks.SetStatusAsync(ask.Id, AskStatus.Failed, "The question could not be queued.", CancellationToken.None);
            throw;
        }

        return new EndpointResult(202, AskView.From(ask));
    }

    /// <summary>The question of the body as sent, or null when the body is not a JSON object with a string question.</summary>
    private static string? Question(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("question", out var question) && question.ValueKind == JsonValueKind.String
                    ? question.GetString()
                    : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // InvalidOperationException: a lone surrogate.
        {
            return null;
        }
    }

    private ItemOwner Owner(CallerIdentity caller) => owners.ScopeFor(caller).Owner;

    private static EndpointResult Invalid(string code, string message) => new(400, new ErrorResponse(code, message));

    private static EndpointResult NotFound(string id) => new(404, new ErrorResponse("not-found", $"No ask with id '{id}'."));
}
