using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Squirrel.Core;

namespace Squirrel.Api;

/// <summary>Functions host for the Capture port: reads the SWA identity and writes the shared endpoint result (D25).</summary>
public sealed class CaptureFunctions(CaptureEndpoints endpoints)
{
    [Function("PostCapture")]
    public async Task<HttpResponseData> PostCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "captures")] HttpRequestData req,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.PostAsync(Caller(req), await req.ReadAsStringAsync() ?? "", cancellationToken));

    [Function("ListCaptures")]
    public async Task<HttpResponseData> ListCaptures(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "captures")] HttpRequestData req,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.ListAsync(Caller(req), name => req.Query[name], cancellationToken));

    private static CallerIdentity? Caller(HttpRequestData req) =>
        SwaClientPrincipal.Read(req.Headers.TryGetValues(SwaClientPrincipal.HeaderName, out var values) ? values.FirstOrDefault() : null);

    private static async Task<HttpResponseData> Write(HttpRequestData req, EndpointResult result)
    {
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        if (result.Body is not null)
        {
            response.Headers.Add("Content-Type", "application/json; charset=utf-8");
            await response.WriteStringAsync(JsonSerializer.Serialize(result.Body, SquirrelJson.Options));
        }

        return response;
    }
}
