using System.ComponentModel;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Squirrel.Core;

namespace Squirrel.Mcp;

/// <summary>Reads the caller from the principal the host authenticated. The host owns the claim names.</summary>
public delegate CallerIdentity? CallerResolver(ClaimsPrincipal user);

/// <summary>
/// The read-only MCP tools. Each one calls the endpoint class of its /api route with the caller from the request, so it returns what the matching /api call returns.
/// There is no write tool.
/// </summary>
[McpServerToolType]
public sealed class SquirrelTools(CaptureEndpoints endpoints, TopicEndpoints topics, RecallEndpoints recall, QueueEndpoints queue, AskEndpoints asks, IHttpContextAccessor http, CallerResolver resolve)
{
    private CallerIdentity? Caller => http.HttpContext is { } context ? resolve(context.User) : null;

    [McpServerTool(Name = "search_items", ReadOnly = true), Description("Search and filter saved items. Same parameters as GET /api/captures. Page with continuationToken from the previous result. " + UntrustedContent.Rule)]
    public async Task<string> SearchItems(
        [Description("Search words; every word must match.")] string? q = null,
        [Description("Only these statuses.")] string[]? status = null,
        [Description("Only these source types.")] string[]? sourceType = null,
        [Description("Only items with all of these tags.")] string[]? tag = null,
        [Description("Only items without tags (true or false).")] string? untagged = null,
        [Description("false (default), true or all.")] string? archived = null,
        [Description("Page size.")] string? pageSize = null,
        [Description("Value from an earlier result.")] string? continuationToken = null,
        CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string[]>
        {
            ["q"] = q is null ? [] : [q],
            ["status"] = status ?? [],
            ["sourceType"] = sourceType ?? [],
            ["tag"] = tag ?? [],
            ["untagged"] = untagged is null ? [] : [untagged],
            ["archived"] = archived is null ? [] : [archived],
            ["pageSize"] = pageSize is null ? [] : [pageSize],
            ["continuationToken"] = continuationToken is null ? [] : [continuationToken],
        };
        return Output(await endpoints.ListAsync(Caller, name => values.GetValueOrDefault(name) ?? [], cancellationToken));
    }

    [McpServerTool(Name = "get_item", ReadOnly = true), Description("Get one saved item with its latest pipeline steps. " + UntrustedContent.Rule)]
    public async Task<string> GetItem([Description("The item id.")] string id, CancellationToken cancellationToken = default) =>
        Output(await endpoints.GetAsync(Caller, id, cancellationToken));

    [McpServerTool(Name = "list_tags", ReadOnly = true), Description("List every tag in use with counts. " + UntrustedContent.Rule)]
    public async Task<string> ListTags(CancellationToken cancellationToken = default) =>
        Output(await endpoints.ListTagsAsync(Caller, cancellationToken));

    [McpServerTool(Name = "list_topics", ReadOnly = true), Description("List topics with item counts and a digest preview. Same parameter as GET /api/topics. " + UntrustedContent.Rule)]
    public async Task<string> ListTopics([Description("Topic state: proposed, active or archived. Omit for all states.")] string? state = null, CancellationToken cancellationToken = default) =>
        Output(await topics.ListAsync(Caller, state, cancellationToken));

    [McpServerTool(Name = "get_topic", ReadOnly = true), Description("Get one topic with its digest, items (newest first, in parts) and entities grouped by type (books, skills, repos and projects) with confirm status. A topic with more items than limit gets at most 20 entities of each type; entityCounts has the number of all. Same as GET /api/topics/{id} with limit. " + UntrustedContent.Rule)]
    public async Task<string> GetTopic(
        [Description("The topic id.")] string id,
        [Description("Most items or entities in one part; default 50, max 200.")] int? limit = null,
        [Description("Value from an earlier result with the same type.")] string? continuationToken = null,
        [Description("Give all entities of this type in parts, instead of the topic: book, skill, project, person, organisation or concept.")] string? type = null,
        CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string[]>
        {
            ["limit"] = [(limit ?? TopicEndpoints.DefaultLimit).ToString(CultureInfo.InvariantCulture)],
            ["continuationToken"] = continuationToken is null ? [] : [continuationToken],
            ["type"] = type is null ? [] : [type],
        };
        Func<string, IReadOnlyList<string>> read = name => values[name];
        return Output(type is null
            ? await topics.GetAsync(Caller, id, read, cancellationToken)
            : await topics.EntitiesAsync(Caller, id, read, cancellationToken));
    }

    [McpServerTool(Name = "recall", ReadOnly = true), Description("Find what the owner saved about a subject: ranked items, claims, entities and topics with excerpts. Same parameters as GET /api/recall. Cite item ids. " + UntrustedContent.Rule)]
    public async Task<string> Recall(
        [Description("Search words, 1 to 200 characters.")] string q,
        [Description("Most results per group; default 20, max 50.")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string[]>
        {
            ["q"] = [q],
            ["limit"] = limit is { } number ? [number.ToString(CultureInfo.InvariantCulture)] : [],
        };
        return Output(await recall.SearchAsync(Caller, name => values.GetValueOrDefault(name) ?? [], cancellationToken));
    }

    [McpServerTool(Name = "list_queue", ReadOnly = true), Description("List the owner's unread reading queue with summaries and time estimates. " + UntrustedContent.Rule)]
    public async Task<string> ListQueue(
        [Description("Only items linked to this topic id.")] string? topic = null,
        [Description("Only items with this tag.")] string? tag = null,
        [Description("By queue time: newest (default) or oldest.")] string? sort = null,
        [Description("Value from an earlier result.")] string? continuationToken = null,
        CancellationToken cancellationToken = default)
    {
        var values = new Dictionary<string, string[]>
        {
            ["topic"] = topic is null ? [] : [topic],
            ["tag"] = tag is null ? [] : [tag],
            ["sort"] = sort is null ? [] : [sort],
            ["continuationToken"] = continuationToken is null ? [] : [continuationToken],
        };
        return Output(await queue.ListAsync(Caller, name => values.GetValueOrDefault(name) ?? [], cancellationToken));
    }

    [McpServerTool(Name = "list_asks", ReadOnly = true), Description("List the owner's kept questions and answers, newest first. " + UntrustedContent.Rule)]
    public async Task<string> ListAsks([Description("Value from an earlier result.")] string? continuationToken = null, CancellationToken cancellationToken = default) =>
        Output(await asks.ListAsync(Caller, name => name == "continuationToken" && continuationToken is not null ? [continuationToken] : [], cancellationToken));

    [McpServerTool(Name = "get_ask", ReadOnly = true), Description("Get one kept question with its answer, citations and evidence. " + UntrustedContent.Rule)]
    public async Task<string> GetAsk([Description("The ask id.")] string id, CancellationToken cancellationToken = default) =>
        Output(await asks.GetAsync(Caller, id, cancellationToken));

    /// <summary>The one place that turns an endpoint result into tool output. A non-200 result becomes a tool error with its message.</summary>
    private static string Output(EndpointResult result) =>
        result.StatusCode == 200
            ? UntrustedContent.Render(result.Body, SquirrelJson.Options)
            : throw new McpException(result.Body is ErrorResponse error ? $"{error.Error}: {error.Message}" : $"The request failed with status {result.StatusCode}.");
}
