using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>An HTTP response without a host type. Body is null for an empty body; otherwise the host writes it as JSON (SquirrelJson).</summary>
public sealed record EndpointResult(int StatusCode, object? Body);

/// <summary>
/// The HTTP endpoints of the Capture port (docs/capture-contract.md), shared by all hosts (D25).
/// The host passes the caller's identity as a value and writes the result. No host type enters here.
/// </summary>
public sealed class CaptureEndpoints(CaptureService service, AllowList allowList, ILogger<CaptureEndpoints> logger)
{
    public async Task<EndpointResult> PostAsync(CallerIdentity? caller, string body, CancellationToken cancellationToken)
    {
        if (Deny(caller) is { } denied)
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
            return new EndpointResult(400, new ErrorResponse("invalid-body", "The body must be valid JSON that matches capture contract v1."));
        }

        var result = await service.CaptureAsync(request, cancellationToken);
        return result.Outcome switch
        {
            CaptureOutcome.Created => new EndpointResult(201, result.Response),
            CaptureOutcome.Existing => new EndpointResult(200, result.Response),
            _ => new EndpointResult(400, result.Error),
        };
    }

    /// <summary>Lists captures. <paramref name="queryValue"/> returns a query string value by name, or null.</summary>
    public async Task<EndpointResult> ListAsync(CallerIdentity? caller, Func<string, string?> queryValue, CancellationToken cancellationToken)
    {
        if (Deny(caller) is { } denied)
        {
            return denied;
        }

        var query = CaptureQuery.Parse(queryValue("status"), queryValue("sourceType"), queryValue("continuationToken"), queryValue("pageSize"), out var error);
        if (query is null)
        {
            return new EndpointResult(400, error);
        }

        try
        {
            return new EndpointResult(200, await service.ListAsync(query, cancellationToken));
        }
        catch (InvalidContinuationTokenException)
        {
            return new EndpointResult(400, new ErrorResponse("invalid-continuation-token", "continuationToken must be a value from an earlier response."));
        }
    }

    /// <summary>Returns 401 or 403 without a body, or null when the caller is on the allow-list.</summary>
    private EndpointResult? Deny(CallerIdentity? caller)
    {
        if (allowList.IsEmpty)
        {
            logger.LogWarning("Auth:AllowedUsers is empty, so every request is denied.");
        }

        return allowList.Check(caller) switch
        {
            Access.Allowed => null,
            Access.Forbidden => new EndpointResult(403, null),
            _ => new EndpointResult(401, null),
        };
    }
}
