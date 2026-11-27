using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Api;

/// <summary>HTTP endpoints of the Capture port (docs/capture-contract.md).</summary>
public sealed class CaptureFunctions(CaptureService service, AllowList allowList, ILogger<CaptureFunctions> logger)
{
    [Function("PostCapture")]
    public async Task<HttpResponseData> PostCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "captures")] HttpRequestData req,
        CancellationToken cancellationToken)
    {
        if (Deny(req) is { } denied)
        {
            return denied;
        }

        CaptureRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<CaptureRequest>(await req.ReadAsStringAsync() ?? "", SquirrelJson.Options);
        }
        catch (JsonException)
        {
            return await Json(req, HttpStatusCode.BadRequest, new ErrorResponse("invalid-body", "The body must be valid JSON that matches capture contract v1."));
        }

        var result = await service.CaptureAsync(request, cancellationToken);
        return result.Outcome switch
        {
            CaptureOutcome.Created => await Json(req, HttpStatusCode.Created, result.Response!),
            CaptureOutcome.Existing => await Json(req, HttpStatusCode.OK, result.Response!),
            _ => await Json(req, HttpStatusCode.BadRequest, result.Error!),
        };
    }

    [Function("ListCaptures")]
    public async Task<HttpResponseData> ListCaptures(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "captures")] HttpRequestData req,
        CancellationToken cancellationToken)
    {
        if (Deny(req) is { } denied)
        {
            return denied;
        }

        var query = CaptureQuery.Parse(req.Query["status"], req.Query["sourceType"], req.Query["continuationToken"], req.Query["pageSize"], out var error);
        if (query is null)
        {
            return await Json(req, HttpStatusCode.BadRequest, error!);
        }

        return await Json(req, HttpStatusCode.OK, await service.ListAsync(query, cancellationToken));
    }

    /// <summary>Returns 401 or 403 without a body (no redirect), or null when the caller is on the allow-list.</summary>
    private HttpResponseData? Deny(HttpRequestData req)
    {
        if (allowList.IsEmpty)
        {
            logger.LogWarning("Auth:AllowedUsers is empty, so every request is denied.");
        }

        var header = req.Headers.TryGetValues(ClientPrincipal.HeaderName, out var values) ? values.FirstOrDefault() : null;
        return ClientPrincipal.Check(header, allowList) switch
        {
            Access.Allowed => null,
            Access.Forbidden => req.CreateResponse(HttpStatusCode.Forbidden),
            _ => req.CreateResponse(HttpStatusCode.Unauthorized),
        };
    }

    private static async Task<HttpResponseData> Json<T>(HttpRequestData req, HttpStatusCode status, T body)
    {
        var response = req.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await response.WriteStringAsync(JsonSerializer.Serialize(body, SquirrelJson.Options));
        return response;
    }
}
