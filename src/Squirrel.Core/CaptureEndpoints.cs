using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>An HTTP response without a host type. Body is null for an empty body; otherwise the host writes it as JSON (SquirrelJson).</summary>
public sealed record EndpointResult(int StatusCode, object? Body);

/// <summary>
/// The HTTP endpoints of the Capture port (docs/capture-contract.md), shared by all hosts (D25).
/// The host passes the caller's identity as a value and writes the result. No host type enters here.
/// Every method answers in the caller's scope (contract v8, D97): <see cref="OwnerPolicy.ScopeFor"/> names the
/// caller's items, plus the unowned items for the instance owner only (D98), and an id outside the scope is 404.
/// </summary>
public sealed class CaptureEndpoints(CaptureService service, IAccessPolicy policy, OwnerPolicy owners, ILogger<CaptureEndpoints> logger)
{
    public async Task<EndpointResult> PostAsync(CallerIdentity? caller, string body, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        CaptureRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<CaptureRequest>(body, SquirrelJson.Options);
        }
        catch (JsonException)
        {
            return new EndpointResult(400, new ErrorResponse("invalid-body", "The body must be valid JSON that matches the capture contract."));
        }

        var result = await service.CaptureAsync(request, owners.ScopeFor(caller!).Owner, cancellationToken);
        return result.Outcome switch
        {
            CaptureOutcome.Created => new EndpointResult(201, result.Response),
            CaptureOutcome.Existing => new EndpointResult(200, result.Response),
            CaptureOutcome.IdTaken => new EndpointResult(409, result.Error),
            _ => new EndpointResult(400, result.Error),
        };
    }

    /// <summary>Lists captures. <paramref name="queryValues"/> returns all query string values of a parameter by name (none when absent).</summary>
    public async Task<EndpointResult> ListAsync(CallerIdentity? caller, Func<string, IReadOnlyList<string>> queryValues, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        var query = CaptureQuery.Parse(queryValues, out var error);
        if (query is null)
        {
            return new EndpointResult(400, error);
        }

        string? First(string name) => queryValues(name) is [var value, ..] && value.Length > 0 ? value : null;
        var view = First("view");
        if (view is not (null or "overview"))
        {
            return new EndpointResult(400, new ErrorResponse("invalid-filter", "view must be overview."));
        }

        var via = First("via");
        try
        {
            var scope = owners.ScopeFor(caller!);
            return new EndpointResult(200, (view is not null || via is not null) && service.HasOverview
                ? await service.OverviewAsync(scope, query, via, cancellationToken)
                : await service.ListAsync(scope, query, cancellationToken));
        }
        catch (InvalidContinuationTokenException)
        {
            return new EndpointResult(400, new ErrorResponse("invalid-continuation-token", "continuationToken must be a value from an earlier response."));
        }
    }

    /// <summary>GET /api/captures/counts: the total and the facet counts. Same filters and rules as the list; paging parameters are ignored.</summary>
    public async Task<EndpointResult> CountsAsync(CallerIdentity? caller, Func<string, IReadOnlyList<string>> queryValues, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        var query = CaptureQuery.Parse(queryValues, out var error);
        return query is null ? new EndpointResult(400, error) : new EndpointResult(200, await service.CountsAsync(owners.ScopeFor(caller!), query, cancellationToken));
    }

    /// <summary>GET /api/captures/{id}: 200 with the full item and its latest steps, or 404.</summary>
    public async Task<EndpointResult> GetAsync(CallerIdentity? caller, string id, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        // The owner is stored, never returned (D97). Cosmos serializes the same record, so clear it on the response only.
        return await service.GetAsync(owners.ScopeFor(caller!), id, cancellationToken) is { } item ? new EndpointResult(200, item with { Owner = null }) : NotFound(id);
    }

    /// <summary>GET /api/captures/{id}/text: 200 or 304 with an <see cref="ItemText"/>, or 404.</summary>
    public async Task<EndpointResult> GetTextAsync(CallerIdentity? caller, string id, string? ifNoneMatch, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        var (found, reading) = await service.GetTextAsync(owners.ScopeFor(caller!), id, cancellationToken);
        if (!found)
        {
            return NotFound(id);
        }

        if (reading is null)
        {
            return new EndpointResult(404, new ErrorResponse("no-text", $"The item '{id}' has no text."));
        }

        var text = ItemText.Of(reading, ifNoneMatch);
        return new EndpointResult(text.Json is null ? 304 : 200, text);
    }

    /// <summary>PATCH /api/captures/{id}: 200 with the list item after the change. The body is validated before the item is looked up.</summary>
    public async Task<EndpointResult> PatchAsync(CallerIdentity? caller, string id, string body, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        if (!CapturePatch.TryParse(body, out var patch, out var error))
        {
            return new EndpointResult(400, error);
        }

        return await service.UpdateAsync(owners.ScopeFor(caller!), id, patch, cancellationToken) is { } item ? new EndpointResult(200, item) : NotFound(id);
    }

    /// <summary>DELETE /api/captures/{id}: 204, or 404 when no item has this id (also a second DELETE).</summary>
    public async Task<EndpointResult> DeleteAsync(CallerIdentity? caller, string id, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        return await service.DeleteAsync(owners.ScopeFor(caller!), id, cancellationToken) ? new EndpointResult(204, null) : NotFound(id);
    }

    /// <summary>POST /api/captures/{id}/reprocess: 202 with the current status. The body (optional fromStep) is validated before the item is looked up.</summary>
    public async Task<EndpointResult> ReprocessAsync(CallerIdentity? caller, string id, string body, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        if (!TryParseFromStep(body, out var fromStep, out var error))
        {
            return new EndpointResult(400, error);
        }

        return await service.ReprocessAsync(owners.ScopeFor(caller!), id, fromStep, cancellationToken) is { } response ? new EndpointResult(202, response) : NotFound(id);
    }

    public async Task<EndpointResult> AnswerThingAsync(CallerIdentity? caller, string id, string body, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        ThingAnswerRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<ThingAnswerRequest>(body, SquirrelJson.Options);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is not { Kind.Length: > 0, Name.Length: > 0, Url.Length: > 0, Answer: ThingAnswer.Yes or ThingAnswer.No })
        {
            return new EndpointResult(400, new ErrorResponse("invalid-body", "The body needs kind, name, url and answer (yes or no)."));
        }

        var scope = owners.ScopeFor(caller!);
        return await service.AnswerThingAsync(scope, id, request, cancellationToken) switch
        {
            ThingAnswerOutcome.NoGuess => new EndpointResult(409, new ErrorResponse("no-guess", "The item has no such guess.")),
            ThingAnswerOutcome.Answered when await service.GetAsync(scope, id, cancellationToken) is { } item => new EndpointResult(200, item),
            _ => NotFound(id),
        };
    }

    /// <summary>GET /api/tags: every tag in use with counts. Query parameters are ignored.</summary>
    public async Task<EndpointResult> ListTagsAsync(CallerIdentity? caller, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        return new EndpointResult(200, await service.ListTagsAsync(owners.ScopeFor(caller!), cancellationToken));
    }

    /// <summary>An empty body, or a JSON object with an optional fromStep: one of the pipeline steps (fetch, extract, summarise, links).</summary>
    private static bool TryParseFromStep(string body, out string? fromStep, out ErrorResponse? error)
    {
        fromStep = null;
        error = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return true;
        }

        JsonElement? root;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            root = null;
        }

        var value = default(JsonElement);
        if (root is not { ValueKind: JsonValueKind.Object } json || (json.TryGetProperty("fromStep", out value) && value.ValueKind != JsonValueKind.String))
        {
            error = new ErrorResponse("invalid-body", "The body must be empty or a JSON object with an optional string fromStep.");
            return false;
        }

        if (value.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }

        if (!TagRules.TryGetString(value, out fromStep))
        {
            error = new ErrorResponse("invalid-body", "fromStep must be valid text.");
            return false;
        }

        // things, articles and found need the artifacts of distil: a client reprocesses from distil (docs/pipeline-contract.md "Queue message").
        if (fromStep is not (PipelineSteps.Things or PipelineSteps.Repos or PipelineSteps.Articles or PipelineSteps.Found or PipelineSteps.Extracts) && PipelineSteps.InOrder.Contains(fromStep))
        {
            return true;
        }

        error = new ErrorResponse("invalid-from-step", "fromStep must be fetch, extract, summarise, links, distil or learnings.");
        return false;
    }

    private static EndpointResult NotFound(string id) => new(404, new ErrorResponse("not-found", $"No item with id '{id}'."));
}
