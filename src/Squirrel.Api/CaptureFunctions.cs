using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Squirrel.Core;

namespace Squirrel.Api;

/// <summary>Functions host for the Capture port: reads the SWA identity and writes the shared endpoint result (D25).</summary>
public sealed class CaptureFunctions(CaptureEndpoints endpoints, ExtensionOrigins extensionOrigins)
{
    [Function("PostCapture")]
    public async Task<HttpResponseData> PostCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "captures")] HttpRequestData req,
        CancellationToken cancellationToken) =>
        await Write(req, Refuse(req) ?? await endpoints.PostAsync(Caller(req), await req.ReadAsStringAsync() ?? "", cancellationToken));

    [Function("ListCaptures")]
    public async Task<HttpResponseData> ListCaptures(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "captures")] HttpRequestData req,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.ListAsync(Caller(req), name => req.Query.GetValues(name) ?? [], cancellationToken));

    [Function("CountCaptures")]
    public async Task<HttpResponseData> CountCaptures(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "captures/counts")] HttpRequestData req,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.CountsAsync(Caller(req), name => req.Query.GetValues(name) ?? [], cancellationToken));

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
        await Write(req, Refuse(req) ?? await endpoints.PatchAsync(Caller(req), id, await req.ReadAsStringAsync() ?? "", cancellationToken));

    [Function("DeleteCapture")]
    public async Task<HttpResponseData> DeleteCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "captures/{id}")] HttpRequestData req,
        string id,
        CancellationToken cancellationToken) =>
        await Write(req, Refuse(req) ?? await endpoints.DeleteAsync(Caller(req), id, cancellationToken));

    [Function("ReprocessCapture")]
    public async Task<HttpResponseData> ReprocessCapture(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "captures/{id}/reprocess")] HttpRequestData req,
        string id,
        CancellationToken cancellationToken) =>
        await Write(req, Refuse(req) ?? await endpoints.ReprocessAsync(Caller(req), id, await req.ReadAsStringAsync() ?? "", cancellationToken));

    [Function("ListTags")]
    public async Task<HttpResponseData> ListTags(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "tags")] HttpRequestData req,
        CancellationToken cancellationToken) =>
        await Write(req, await endpoints.ListTagsAsync(Caller(req), cancellationToken));

    /// <summary>Origin and content-type checks (SEC-3, SEC-4) before the body is read. Behind SWA the app origin is the forwarded host.</summary>
    private EndpointResult? Refuse(HttpRequestData req)
    {
        string? Header(string name) => req.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        var host = Header("X-Forwarded-Host") ?? req.Url.Authority;
        return WriteRules.Check(
            req.Headers.TryGetValues("Origin", out var origins) ? origins.ToArray() : [],
            Header("Sec-Fetch-Site") ?? "",
            $"{(Header("X-Forwarded-Host") is null ? req.Url.Scheme : "https")}://{host}",
            extensionOrigins,
            Header("Content-Length") is { } length ? length != "0" : Header("Transfer-Encoding") is not null,
            Header("Content-Type"));
    }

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
