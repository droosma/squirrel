using Microsoft.Extensions.FileProviders;
using Squirrel.Api.Web;
using Squirrel.Core;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<CaptureService>();
builder.Services.AddSingleton<CaptureEndpoints>();
builder.Services.AddSingleton(AllowList.Parse(config["Auth:AllowedUsers"]));
builder.Services.AddSquirrelAdapters(config);
builder.Services.AddSquirrelDataProtection(config);
builder.Services.AddSquirrelForwardedHeaders(config);
builder.AddSquirrelAuth();

var app = builder.Build();

app.UseForwardedHeaders();

// The PWA (web/): anonymous. Development reads the repo folder (Web:Root); a publish has it in wwwroot.
// Cache-Control: no-cache: the browser revalidates every file (ETag), so a network fetch never returns an old copy (D44).
var webRoot = new PhysicalFileProvider(Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, config["Web:Root"] ?? "wwwroot")));
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webRoot });
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = webRoot,
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
});

// /sw.js with the content-hash version and /version.json (D44). These endpoints win over the static file.
app.MapSquirrelPwa(webRoot);

app.UseAuthentication();

app.MapSquirrelAuth();

// The shared Capture endpoints (D25). Identity comes only from the login cookie, never from a request header.
app.MapPost("/api/captures", async (HttpContext context, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.PostAsync(SquirrelAuth.Caller(context.User), await ReadBody(context), context.RequestAborted)));
app.MapGet("/api/captures", async (HttpContext context, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User), name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
app.MapPatch("/api/captures/{id}", async (HttpContext context, string id, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.PatchAsync(SquirrelAuth.Caller(context.User), id, await ReadBody(context), context.RequestAborted)));
app.MapDelete("/api/captures/{id}", async (HttpContext context, string id, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.DeleteAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
app.MapPost("/api/captures/{id}/reprocess", async (HttpContext context, string id, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.ReprocessAsync(SquirrelAuth.Caller(context.User), id, await ReadBody(context), context.RequestAborted)));
app.MapGet("/api/tags", async (HttpContext context, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.ListTagsAsync(SquirrelAuth.Caller(context.User), context.RequestAborted)));

// Without an active service worker, a share cannot be saved. Same rule as staticwebapp.config.json.
app.MapMethods("/share-target", ["GET", "POST"], () => Results.Redirect("/index.html?share=lost"));

app.MapSquirrelHealth();

app.Run();

static async Task<string> ReadBody(HttpContext context)
{
    using var reader = new StreamReader(context.Request.Body);
    return await reader.ReadToEndAsync(context.RequestAborted);
}

static IResult ToResult(EndpointResult result) =>
    result.Body is null ? Results.StatusCode(result.StatusCode) : Results.Json(result.Body, SquirrelJson.Options, statusCode: result.StatusCode);
