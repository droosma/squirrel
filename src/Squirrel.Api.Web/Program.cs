using Microsoft.Extensions.FileProviders;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Api.Web;
using Squirrel.Core;
using Squirrel.Pipeline;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
// A command of the server terminal, not the web host: squirrel-setup runs it.
if (args is [SetupKeyCommand.Name, ..])
{
    return await SetupKeyCommand.RunAsync(args, config, Console.Out, Console.Error);
}

if (args is [ProxyAddressCommand.Name])
{
    return await ProxyAddressCommand.RunAsync(config, Console.Out);
}

// Before any registration reads the configuration: a stored setting wins over every other source (D118).
await config.AddStoredSettingsAsync(CancellationToken.None);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RestartHold>();
builder.Services.AddSingleton(ThingKind.Labels());
builder.Services.AddSingleton<CaptureService>();
builder.Services.AddSingleton<CaptureEndpoints>();
// The instance owner for the read-time rule on items with no owner (D98, D99); OwnerPolicy is also the caller's scope on the capture endpoints.
builder.Services.AddSingleton(OwnerPolicy.FromConfiguration(config["Auth:Owner"], config["Knowledge:Owner"]));
builder.Services.AddSingleton(ExtensionOrigins.Parse(config["Auth:ExtensionOrigins"]));
builder.Services.AddSingleton<Func<IAccessPolicy>>(sp => () => sp.GetRequiredService<IAccessPolicy>());
builder.Services.AddSingleton<LiveProgressHub>();
builder.Services.AddSingleton<UserRequests>();
builder.Services.AddSquirrelAdapters(config);
// The stored users decide who has access (D113). Cosmos has no user store (D47), so there the allow-list stays the rule.
var allowList = AllowList.Parse(config["Auth:AllowedUsers"]);
var hasUsers = builder.Services.Any(d => d.ServiceType == typeof(IUserStore));
if (hasUsers)
{
    builder.Services.AddSingleton(allowList);
    builder.Services.AddSingleton<UserAccess>();
    builder.Services.AddSingleton<IAccessPolicy>(sp => sp.GetRequiredService<UserAccess>());
    builder.Services.AddHostedService<UserAccessRefresh>();
    builder.Services.AddSingleton<AccessRequests>();
    builder.Services.AddSingleton<LoginEndpoints>();
    // No HttpClient loggers: they would write the looked-up login, and users are logged by id only.
    builder.Services.AddHttpClient<IGitHubUsers, GitHubUsers>(GitHubUsers.Configure).RemoveAllLoggers();
    builder.Services.AddTransient<UserEndpoints>();
    builder.Services.AddHttpClient(UpdateEndpoints.HttpClientName, UpdateEndpoints.Configure)
        .ConfigurePrimaryHttpMessageHandler(UpdateEndpoints.CreateHandler);
    builder.Services.AddSingleton<UpdateEndpoints>();
    builder.Services.AddSingleton<Transfer>();
    builder.Services.AddSingleton<ExportEndpoints>();
    builder.Services.AddHostedService<TransferSweep>();
}
else
{
    builder.Services.AddSingleton<IAccessPolicy>(allowList);
}

// Setup in the browser (D124, D125) needs a setup store and a user store. Cosmos has neither (D47).
var hasSetup = hasUsers && builder.Services.Any(d => d.ServiceType == typeof(ISetupStore));
if (hasSetup)
{
    builder.Services.AddSquirrelSetup();
}

// Stored settings (D118) need a settings store and a user store. Cosmos has neither (D47).
var hasSettings = hasUsers && builder.Services.Any(d => d.ServiceType == typeof(ISettingsStore));
if (hasSettings)
{
    // No HttpClient loggers: the check sends client secrets.
    builder.Services.AddHttpClient<ILoginAppCheck, LoginAppCheck>(LoginAppCheck.Configure)
        .ConfigurePrimaryHttpMessageHandler(LoginAppCheck.Handler).RemoveAllLoggers();
    builder.Services.AddSquirrelOwnAddresses();
    builder.Services.AddSingleton<SettingsEndpoints>();
}

builder.Services.AddSquirrelDiskCheck(config);
builder.Services.AddSquirrelDataProtection(config);
builder.Services.AddSquirrelForwardedHeaders(config);
builder.AddSquirrelAuth();
// A settings change stops the process at once, unless setup holds it until apply; running requests end first (D120).
builder.Services.AddSettingsWatcher(config, sp => sp.GetRequiredService<RestartHold>().WaitAsync);

// Tokens need a store that has IAccessTokenStore. Cosmos has none (D47), so the token routes do not exist there.
var hasTokens = builder.Services.Any(d => d.ServiceType == typeof(IAccessTokenStore));
if (hasTokens)
{
    builder.Services.AddSingleton<AccessTokenService>();
    builder.Services.AddSingleton<TokenEndpoints>();
    builder.Services.AddSquirrelMcp();
}

// The digest button needs a knowledge store. Cosmos has none (D47), so the route does not exist there.
var hasKnowledge = builder.Services.Any(d => d.ServiceType == typeof(IKnowledgeStore));
if (hasKnowledge)
{
    builder.Services.AddSingleton<DigestEndpoints>();
    builder.Services.AddSingleton<TopicEndpoints>();
}

// Recall needs a recall store. Cosmos has none (D47), so the route does not exist there.
var hasRecall = builder.Services.Any(d => d.ServiceType == typeof(IRecallStore));
if (hasRecall)
{
    builder.Services.AddSingleton<RecallService>();
    builder.Services.AddSingleton<RecallEndpoints>();
}

// The reading queue needs a queue store. Cosmos has none (D47), so the routes do not exist there.
var hasReadingQueue = builder.Services.Any(d => d.ServiceType == typeof(IReadingQueueStore));
if (hasReadingQueue)
{
    builder.Services.AddSingleton<QueueEndpoints>();
}

// Asks need an ask store. Cosmos has none (D47), so the routes do not exist there.
var hasAsks = builder.Services.Any(d => d.ServiceType == typeof(IAskStore));
if (hasAsks)
{
    builder.Services.AddSingleton<AskEndpoints>();
}

// Learnings need a learning store. Cosmos has none (D47), so the routes do not exist there.
var hasLearnings = builder.Services.Any(d => d.ServiceType == typeof(ILearningStore));
if (hasLearnings)
{
    builder.Services.AddSingleton<LearningEndpoints>();
}

// Research needs a research store (D809). Without one the routes do not exist.
var hasResearch = builder.Services.Any(d => d.ServiceType == typeof(IResearchStore));
if (hasResearch)
{
    builder.Services.AddSingleton<ResearchEndpoints>();
}

var hasOneDrive = builder.Services.Any(d => d.ServiceType == typeof(IVaultStore))
    && builder.Services.Any(d => d.ServiceType == typeof(IJobQueries));
if (hasOneDrive)
{
    var fetch = config.GetSection("Fetch").Get<FetchOptions>() ?? new FetchOptions();
    builder.Services.AddOneDrive(config, () => GenericHttpFetch.CreateHttpHandler(fetch));
    builder.Services.AddSingleton<OneDriveEndpoints>();
}

var app = builder.Build();
builder.Configuration.LogStoredSettingsWarnings(app.Logger);
SpeechModelRequest.Leave(config, app.Logger);

// D98: with neither instance-owner setting, items stored without an owner are visible to nobody. The operator must notice.
InstanceOwnerNotice.WarnIfNoInstanceOwner(app.Services.GetRequiredService<OwnerPolicy>(), app.Logger);

app.UseSquirrelSecurityHeaders();
// Before the forwarded headers: the setup gate judges the peer of the connection as it is (D125).
if (hasSetup)
{
    app.UseSquirrelSetupGate();
}
else
{
    app.UseSquirrelNoSetup();
}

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
if (hasTokens)
{
    app.UseSquirrelMcpGuards();
}

app.UseSquirrelUserRequests();

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = LiveEndpoints.KeepAlive });

app.MapSquirrelAuth();

if (hasSetup)
{
    SetupUnlock.Map(app, webRoot);
    SetupEndpoints.Map(app);
    SetupClaim.Map(app);
    ImportEndpoints.Map(app);
}

if (hasUsers)
{
    app.MapSquirrelAccessRequests();
    app.MapSquirrelLogins();
}

// The shared Capture endpoints (D25). Identity comes only from the login cookie, never from a request header.
// The guards check the caller, origin, content type and size before an endpoint reads the body (SEC-3, SEC-4).
var api = app.MapGroup("/api").WithApiGuards();
api.MapPost("/captures", (HttpContext context, CaptureEndpoints endpoints) =>
    WithBody(context, body => endpoints.PostAsync(SquirrelAuth.Caller(context.User), body, context.RequestAborted)));
api.MapGet("/captures", async (HttpContext context, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User), name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
api.MapGet("/captures/counts", async (HttpContext context, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.CountsAsync(SquirrelAuth.Caller(context.User), name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
api.MapGet("/captures/{id}", async (HttpContext context, string id, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.GetAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
api.MapGet("/captures/{id}/text", async (HttpContext context, string id, CaptureEndpoints endpoints) =>
{
    var result = await endpoints.GetTextAsync(SquirrelAuth.Caller(context.User), id, context.Request.Headers.IfNoneMatch.ToString(), context.RequestAborted);
    if (result.Body is not ItemText text)
    {
        return ToResult(result);
    }

    context.Response.Headers.CacheControl = "private";
    context.Response.Headers.ETag = text.ETag;
    return text.Json is null ? Results.StatusCode(result.StatusCode) : Results.Content(text.Json, "application/json; charset=utf-8");
});
api.MapPatch("/captures/{id}", (HttpContext context, string id, CaptureEndpoints endpoints) =>
    WithBody(context, body => endpoints.PatchAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
api.MapDelete("/captures/{id}", async (HttpContext context, string id, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.DeleteAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
api.MapPost("/captures/{id}/reprocess", (HttpContext context, string id, CaptureEndpoints endpoints) =>
    WithBody(context, body => endpoints.ReprocessAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
api.MapPost("/captures/{id}/things/answer", (HttpContext context, string id, CaptureEndpoints endpoints) =>
    WithBody(context, body => endpoints.AnswerThingAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
api.MapGet("/tags", async (HttpContext context, CaptureEndpoints endpoints) =>
    ToResult(await endpoints.ListTagsAsync(SquirrelAuth.Caller(context.User), context.RequestAborted)));

// Admins manage users (D113, D114). Only with a user store; a path id is percent-encoded by the client.
if (hasUsers)
{
    var users = app.MapGroup("/api/users").WithApiGuards(adminOnly: true);
    users.MapGet("", async (HttpContext context, UserEndpoints endpoints) =>
        ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User)!, context.RequestAborted)));
    users.MapPost("", (HttpContext context, UserEndpoints endpoints) =>
        WithBody(context, body => endpoints.PostAsync(SquirrelAuth.Caller(context.User)!, body, context.RequestAborted)));
    users.MapPatch("/{provider}/{userId}", (HttpContext context, string provider, string userId, UserEndpoints endpoints) =>
        WithBody(context, body => endpoints.PatchAsync(SquirrelAuth.Caller(context.User)!, provider, userId, body, context.RequestAborted)));
    users.MapDelete("/{provider}/{userId}", async (HttpContext context, string provider, string userId, UserEndpoints endpoints) =>
        ToResult(await endpoints.DeleteAsync(SquirrelAuth.Caller(context.User)!, provider, userId,
            context.Items[typeof(UserRequests)] as IDisposable, context.RequestAborted)));
}

if (hasUsers)
{
    var update = app.MapGroup("/api/update").WithApiGuards(adminOnly: true);
    update.MapGet("", async (HttpContext context, UpdateEndpoints endpoints) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return ToResult(await endpoints.GetAsync());
    });
    update.MapPost("", async (HttpContext context, UpdateEndpoints endpoints) =>
        ToResult(await endpoints.PostAsync(SquirrelAuth.Caller(context.User)!)));
}

if (hasUsers)
{
    var export = app.MapGroup("/api/export").WithApiGuards(adminOnly: true);
    export.MapPost("", (HttpContext context, ExportEndpoints endpoints) =>
        WithBody(context, body => endpoints.PostAsync(SquirrelAuth.Caller(context.User)!, body)));
    export.MapGet("", (HttpContext context, ExportEndpoints endpoints) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return ToResult(endpoints.Get());
    });
    export.MapGet("/file", (HttpContext context, ExportEndpoints endpoints) => endpoints.DownloadAsync(context));
}

// Admins change the stored settings (D118). No answer is kept by a browser or a proxy.
if (hasSettings)
{
    var settings = app.MapGroup("/api/settings").WithApiGuards(adminOnly: true);
    settings.MapGet("", async (HttpContext context, SettingsEndpoints endpoints) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return ToResult(await endpoints.GetAsync(context.RequestAborted));
    });
    settings.MapPut("", (HttpContext context, SettingsEndpoints endpoints) =>
        WithBody(context, body => endpoints.PutAsync(SquirrelAuth.Caller(context.User)!, body, context.Connection.RemoteIpAddress, context.RequestAborted)));
    settings.MapPost("/check", (HttpContext context, SettingsEndpoints endpoints) =>
        WithBody(context, body => endpoints.CheckAsync(body, context.RequestAborted)));
    if (hasSetup)
    {
        settings.MapPost("/public-check", (HttpContext context, SettingsEndpoints endpoints, SetupTickets tickets) =>
            SetupEndpoints.StartPublicCheckAsync(endpoints, tickets, admin: true, context.RequestAborted));
    }
}

if (hasOneDrive)
{
    app.MapSquirrelOneDrive();
}

if (hasReadingQueue)
{
    api.MapGet("/queue", async (HttpContext context, QueueEndpoints endpoints) =>
        ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User), name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
    api.MapPost("/captures/{id}/queue", async (HttpContext context, string id, QueueEndpoints endpoints) =>
        ToResult(await endpoints.AddAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
    api.MapPost("/captures/{id}/done", async (HttpContext context, string id, QueueEndpoints endpoints) =>
        ToResult(await endpoints.DoneAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
}

// Personal access tokens (D68): cookie only, the same guards as every /api route. Each call reads and changes only the caller's tokens.
if (hasTokens)
{
    api.MapGet("/tokens", async (HttpContext context, TokenEndpoints endpoints) =>
        ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User), context.RequestAborted)));
    api.MapPost("/tokens", (HttpContext context, TokenEndpoints endpoints) =>
        WithBody(context, body => endpoints.PostAsync(SquirrelAuth.Caller(context.User), body, context.RequestAborted)));
    api.MapDelete("/tokens/{id}", async (HttpContext context, string id, TokenEndpoints endpoints) =>
        ToResult(await endpoints.DeleteAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
}

if (hasKnowledge)
{
    api.MapGet("/topics", async (HttpContext context, TopicEndpoints endpoints) =>
        ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User), context.Request.Query["state"].FirstOrDefault(), context.RequestAborted)));
    api.MapGet("/topics/{id}", async (HttpContext context, string id, TopicEndpoints endpoints) =>
        ToResult(await endpoints.GetAsync(SquirrelAuth.Caller(context.User), id, name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
    api.MapGet("/topics/{id}/entities", async (HttpContext context, string id, TopicEndpoints endpoints) =>
        ToResult(await endpoints.EntitiesAsync(SquirrelAuth.Caller(context.User), id, name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
    api.MapGet("/topics/{id}/entities/{entityId}/items", async (HttpContext context, string id, string entityId, TopicEndpoints endpoints) =>
        ToResult(await endpoints.EntityItemsAsync(SquirrelAuth.Caller(context.User), id, entityId, name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
    api.MapPost("/topics/digest", async (HttpContext context, DigestEndpoints endpoints) =>
        ToResult(await endpoints.PostAsync(SquirrelAuth.Caller(context.User), context.RequestAborted)));
}

if (hasRecall)
{
    api.MapGet("/recall", async (HttpContext context, RecallEndpoints endpoints) =>
        ToResult(await endpoints.SearchAsync(SquirrelAuth.Caller(context.User), name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
}

if (hasAsks)
{
    api.MapPost("/asks", (HttpContext context, AskEndpoints endpoints) =>
        WithBody(context, body => endpoints.CreateAsync(SquirrelAuth.Caller(context.User), body, context.RequestAborted)));
    api.MapGet("/asks", async (HttpContext context, AskEndpoints endpoints) =>
        ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User), name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
    api.MapGet("/asks/{id}", async (HttpContext context, string id, AskEndpoints endpoints) =>
        ToResult(await endpoints.GetAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
    api.MapPost("/asks/{id}/rerun", async (HttpContext context, string id, AskEndpoints endpoints) =>
        ToResult(await endpoints.RerunAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
}

if (hasLearnings)
{
    api.MapGet("/learnings", async (HttpContext context, LearningEndpoints endpoints) =>
        ToResult(await endpoints.ListAsync(SquirrelAuth.Caller(context.User), name => context.Request.Query[name].ToArray()!, context.RequestAborted)));
    api.MapGet("/learnings/{id}", async (HttpContext context, string id, LearningEndpoints endpoints) =>
        ToResult(await endpoints.GetAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
    api.MapPatch("/learnings/{id}", (HttpContext context, string id, LearningEndpoints endpoints) =>
        WithBody(context, body => endpoints.PatchAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
    api.MapPost("/learnings/{id}/split", (HttpContext context, string id, LearningEndpoints endpoints) =>
        WithBody(context, body => endpoints.SplitAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
    api.MapPost("/learnings/{id}/answer", (HttpContext context, string id, LearningEndpoints endpoints) =>
        WithBody(context, body => endpoints.AnswerAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
}

if (hasResearch)
{
    api.MapPost("/research", (HttpContext context, ResearchEndpoints endpoints) =>
        WithBody(context, body => endpoints.CreateAsync(SquirrelAuth.Caller(context.User), body, context.RequestAborted)));
    api.MapGet("/research/{id}", async (HttpContext context, string id, ResearchEndpoints endpoints) =>
        ToResult(await endpoints.GetAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
    api.MapPatch("/research/{id}", (HttpContext context, string id, ResearchEndpoints endpoints) =>
        WithBody(context, body => endpoints.PatchAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
    api.MapPost("/research/{id}/questions", (HttpContext context, string id, ResearchEndpoints endpoints) =>
        WithBody(context, body => endpoints.AddQuestionAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
    api.MapGet("/research/{id}/messages", async (HttpContext context, string id, ResearchEndpoints endpoints) =>
        ToResult(await endpoints.ListMessagesAsync(SquirrelAuth.Caller(context.User), id, context.RequestAborted)));
    api.MapPost("/research/{id}/messages", (HttpContext context, string id, ResearchEndpoints endpoints) =>
        WithBody(context, body => endpoints.AddMessageAsync(SquirrelAuth.Caller(context.User), id, body, context.RequestAborted)));
    api.MapPost("/research/{id}/messages/{mid}/keep", async (HttpContext context, string id, string mid, ResearchEndpoints endpoints) =>
        ToResult(await endpoints.KeepAsync(SquirrelAuth.Caller(context.User), id, mid, context.RequestAborted)));
    api.MapPost("/research/{id}/questions/{qid}/look", async (HttpContext context, string id, string qid, ResearchEndpoints endpoints) =>
        ToResult(await endpoints.LookAsync(SquirrelAuth.Caller(context.User), id, qid, context.RequestAborted)));
    api.MapPost("/research/{id}/suggestions/{sid}/keep", async (HttpContext context, string id, string sid, ResearchEndpoints endpoints) =>
        ToResult(await endpoints.KeepSuggestionAsync(SquirrelAuth.Caller(context.User), id, sid, context.RequestAborted)));
    api.MapPost("/research/{id}/suggestions/{sid}/skip", async (HttpContext context, string id, string sid, ResearchEndpoints endpoints) =>
        ToResult(await endpoints.SkipSuggestionAsync(SquirrelAuth.Caller(context.User), id, sid, context.RequestAborted)));
}

// Without an active service worker, a share cannot be saved. Same rule as staticwebapp.config.json.
app.MapMethods("/share-target", ["GET", "POST"], () => Results.Redirect("/index.html?share=lost"));

if (hasTokens)
{
    app.MapSquirrelMcp();
}

app.MapSquirrelLive();
app.MapSquirrelHealth();

app.Run();
return 0;

static async Task<IResult> WithBody(HttpContext context, Func<string, Task<EndpointResult>> handle) =>
    await RequestGuards.ReadBodyAsync(context.Request, context.RequestAborted) is { } body ? ToResult(await handle(body)) : RequestGuards.TooLarge();

static IResult ToResult(EndpointResult result) =>
    result.Body is null ? Results.StatusCode(result.StatusCode) : Results.Json(result.Body, SquirrelJson.Options, statusCode: result.StatusCode);
