using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

public sealed record LearningView(string Id, string Text, string Why, string? How, int Links, int Sources, bool Done, string CreatedAt)
{
    public static LearningView From(Learning l) => new(l.Id, l.Text, l.Why, l.How, l.Links, l.Sources, l.Done, l.CreatedAt);
}

public sealed record LearningListResponse(IReadOnlyList<LearningView> Learnings, int Total, int Done, int Links, string? ContinuationToken);

public sealed record LearningSourceView(string ItemId, string? Title, string Url, string SourceType, string? Creator, string Text, string? Quote, bool Original, string? About);

public sealed record LearningDetailView(string Id, string Text, string Why, string? How, int Links, bool Done, string CreatedAt,
    IReadOnlyList<LearningSourceView> Sources, IReadOnlyList<LearningAsk> Asks);

public sealed record LearningIdResponse(string Id);

/// <summary>The /api/learnings routes (capture contract v23), scoped to the caller. Self-hosted host only (D47).</summary>
public sealed class LearningEndpoints(ILearningStore learnings, IKnowledgeStore knowledge, ICaptureStore captures, IAccessPolicy policy, ILogger<LearningEndpoints> log)
{
    public async Task<EndpointResult> ListAsync(CallerIdentity? caller, Func<string, IReadOnlyList<string>> q, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        string? First(string name) => q(name) is [var value, ..] && value.Length > 0 ? value : null;

        var sort = First("sort") ?? LearningSorts.Heard;
        var todo = First("todo") ?? "false";
        if (sort is not (LearningSorts.Heard or LearningSorts.Newest) || todo is not ("true" or "false"))
        {
            return Error(400, "invalid-filter", "sort must be heard or newest, and todo must be true or false.");
        }

        var topicId = First("topicId") is { } topic ? Known(topic) ?? "" : null;
        try
        {
            var page = await learnings.ListAsync(Owner(caller!), new LearningQuery(sort, todo == "true", topicId, First("continuationToken")), ct);
            return new EndpointResult(200, new LearningListResponse([.. page.Learnings.Select(LearningView.From)], page.Total, page.Done, page.Links, page.ContinuationToken));
        }
        catch (InvalidContinuationTokenException)
        {
            return Error(400, "invalid-continuation-token", "continuationToken must be a value from an earlier response.");
        }
    }

    public async Task<EndpointResult> GetAsync(CallerIdentity? caller, string id, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        var owner = Owner(caller!);
        if (await learnings.GetAsync(owner, id, ct) is not { } detail)
        {
            return NotFound();
        }

        var creators = await knowledge.ListCreatorNamesAsync(owner, [.. detail.Sources.Select(s => s.ItemId)], ct);
        var sources = new List<LearningSourceView>();
        foreach (var source in detail.Sources)
        {
            if (await captures.GetAsync(source.ItemId, ct) is { } item && (item.Owner is null || owner.For(item) == owner))
            {
                sources.Add(new LearningSourceView(item.Id, item.DisplayTitle ?? item.Title, item.Url, item.SourceType,
                    creators.GetValueOrDefault(item.Id), source.Text, source.Quote, source.Original, source.About));
            }
        }

        var l = detail.Learning;
        return new EndpointResult(200, new LearningDetailView(l.Id, l.Text, l.Why, l.How, l.Links, l.Done, l.CreatedAt, sources, detail.Asks));
    }

    public async Task<EndpointResult> PatchAsync(CallerIdentity? caller, string id, string body, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Body(body, root => Boolean(root, "done")) is not { } done)
        {
            return InvalidBody("The body must be a JSON object with a boolean done.");
        }

        return await learnings.SetDoneAsync(Owner(caller!), id, done, ct) is { } learning
            ? new EndpointResult(200, LearningView.From(learning))
            : NotFound();
    }

    public async Task<EndpointResult> SplitAsync(CallerIdentity? caller, string id, string body, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Body(body, root => Text(root, "itemId")) is not { } itemId)
        {
            return InvalidBody("The body must be a JSON object with a text itemId.");
        }

        if (Known(itemId) is null)
        {
            return NotFound();
        }

        var result = await learnings.SplitAsync(Owner(caller!), id, itemId, ct);
        return result.Status switch
        {
            SplitStatus.Split => new EndpointResult(200, new LearningIdResponse(result.Id!)),
            SplitStatus.LastSource => Error(409, "last-source", "The item is the only source of this learning."),
            _ => NotFound(),
        };
    }

    public async Task<EndpointResult> AnswerAsync(CallerIdentity? caller, string id, string body, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Body(body, root => Text(root, "otherId") is { } other && Boolean(root, "same") is { } value ? ((string Other, bool Same)?)(other, value) : null) is not { } answer
            || answer.Other == id)
        {
            return InvalidBody("The body must be a JSON object with a text otherId of another learning and a boolean same.");
        }

        return Known(answer.Other) is not null && await learnings.AnswerAsync(Owner(caller!), id, answer.Other, answer.Same, ct) is { } kept
            ? new EndpointResult(200, new LearningIdResponse(kept))
            : NotFound();
    }

    private static T? Body<T>(string body, Func<JsonElement, T?> read)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? read(document.RootElement) : default;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // InvalidOperationException: a lone surrogate.
        {
            return default;
        }
    }

    private static bool? Boolean(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // PostgreSQL text holds no NUL, so no stored id has one.
    private static string? Known(string id) => id.Contains('\0') ? null : id;

    private static KnowledgeOwner Owner(CallerIdentity caller) => new(caller.Provider, caller.UserId);

    private static EndpointResult Error(int status, string code, string message) => new(status, new ErrorResponse(code, message));

    private static EndpointResult InvalidBody(string message) => Error(400, "invalid-body", message);

    private static EndpointResult NotFound() => Error(404, "not-found", "No learning with this id.");
}
