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
        await Write(req, await endpoints.ListAsync(Caller(req), name => req.Query.GetValues(name) ?? [], cancellationToken));

    [Function("GetCapture")]
    public async Task<HttpResponseData> GetCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "captures/{id}")] HttpRequestData req,
        string id,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.GetAsync(Caller(req), id, cancellationToken));

    [Function("PatchCapture")]
    public async Task<HttpResponseData> PatchCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "captures/{id}")] HttpRequestData req,
        string id,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.PatchAsync(Caller(req), id, await req.ReadAsStringAsync() ?? "", cancellationToken));

    [Function("DeleteCapture")]
    public async Task<HttpResponseData> DeleteCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "captures/{id}")] HttpRequestData req,
        string id,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.DeleteAsync(Caller(req), id, cancellationToken));

    [Function("ReprocessCapture")]
    public async Task<HttpResponseData> ReprocessCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "captures/{id}/reprocess")] HttpRequestData req,
        string id,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.ReprocessAsync(Caller(req), id, await req.ReadAsStringAsync() ?? "", cancellationToken));

    [Function("ListTags")]
    public async Task<HttpResponseData> ListTags(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "tags")] HttpRequestData req,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.ListTagsAsync(Caller(req), cancellationToken));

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
