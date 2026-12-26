using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>One entry of <c>sources</c> in the research shape (capture contract v18).</summary>
public sealed record ResearchSourceView(string Id, string Title, string Url, string SourceType, string CapturedAt, string? Summary);

/// <summary>One entry of <c>suggestions</c> in the research shape (capture contract v19).</summary>
public sealed record ResearchSuggestionView(string Id, string Title, string Url, string Place, string Reason, string FoundAt);

/// <summary>The body of POST /api/research/{id}/suggestions/{sid}/keep.</summary>
public sealed record KeptSourceResponse(string ItemId);

/// <summary>The one shape of a research in every research route (capture contract v19 "The research shape").</summary>
public sealed record ResearchView(
    string Id,
    string TopicId,
    string Name,
    string Question,
    string Status,
    bool Stopped,
    string? Answer,
    IReadOnlyList<string> Citations,
    IReadOnlyList<ResearchFinding> Findings,
    IReadOnlyList<ResearchQuestion> Questions,
    IReadOnlyList<ResearchSourceView> Sources,
    string? UpdatedAt,
    string? Error,
    bool Web,
    string? NextLookAt,
    IReadOnlyList<ResearchSuggestionView> Suggestions);

/// <summary>The message shape of the research chat (capture contract v18 "The message shape").</summary>
public sealed record ResearchMessageView(
    string Id,
    string Question,
    string Status,
    string? Answer,
    IReadOnlyList<string> Citations,
    bool? Answered,
    string? KeptFindingId,
    string CreatedAt,
    string? Error)
{
    public static ResearchMessageView From(ResearchMessage message) => new(message.Id, message.Question, message.Status, message.Answer,
        message.Citations, message.Answered, message.KeptFindingId, message.CreatedAt, message.Error);
}

/// <summary>The body of GET /api/research/{id}/messages.</summary>
public sealed record ResearchMessagesResponse(IReadOnlyList<ResearchMessageView> Messages);

/// <summary>The research routes (capture contract v19), scoped to the caller. Self-hosted host only (D47).</summary>
public sealed class ResearchEndpoints(IResearchStore research, IKnowledgeStore knowledge, ICaptureStore items, IProcessingQueue queue, IAccessPolicy policy, OwnerPolicy owners, TimeProvider time, ILogger<ResearchEndpoints> log)
{
    public const int MaxQuestionLength = 500, MaxRunning = 10, MaxNameLength = 60, MaxTopicSources = 30;

    /// <summary>POST /api/research: 202 with the stored, queued research.</summary>
    public async Task<EndpointResult> CreateAsync(CallerIdentity? caller, string body, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Parse(body) is not { } root
            || !root.TryGetProperty("question", out var rawQuestion) || !TryText(rawQuestion, out var raw))
        {
            return InvalidBody("The body must be a JSON object with a string question.");
        }

        string? topicId = null;
        if (root.TryGetProperty("topicId", out var rawTopic) && rawTopic.ValueKind != JsonValueKind.Null && !TryText(rawTopic, out topicId))
        {
            return InvalidBody("topicId must be a string or null.");
        }

        if (!TryFlag(root, "web", out var web))
        {
            return NotBoolean("web");
        }

        if (Clean(raw!) is not { } question)
        {
            return InvalidQuestion("question");
        }

        var owner = Owner(caller!);
        if (topicId is not null && await knowledge.GetTopicAsync(owner, topicId, ct) is null)
        {
            return new EndpointResult(404, new ErrorResponse("not-found", $"No topic with id '{topicId}'."));
        }

        var running = await RunningAsync(owner, ct);
        if (running.Any(r => r.TopicId == topicId))
        {
            return Exists();
        }

        if (running.Count >= MaxRunning)
        {
            return TooMany();
        }

        if (topicId is null)
        {
            topicId = await CreateTopicAsync(owner, question, ct);
        }
        else
        {
            await knowledge.SetTopicStateAsync(owner, topicId, "active", ct);
        }

        if (await research.StartAsync(owner, topicId, question, web ?? true, ct) is not { } started)
        {
            return Exists();
        }

        await RequestRunAsync(started.Id, ct);
        return new EndpointResult(202, await ViewAsync(caller!, started, ct));
    }

    /// <summary>GET /api/research/{id}: 200, or 404 when the research is not the caller's.</summary>
    public async Task<EndpointResult> GetAsync(CallerIdentity? caller, string id, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        return await research.GetAsync(Owner(caller!), id, ct) is { } found
            ? new EndpointResult(200, await ViewAsync(caller!, found, ct))
            : NotFound(id);
    }

    /// <summary>PATCH /api/research/{id}: changes the question, stops the renewals or starts them again.</summary>
    public async Task<EndpointResult> PatchAsync(CallerIdentity? caller, string id, string body, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Parse(body) is not { } root)
        {
            return InvalidBody("The body must be a JSON object.");
        }

        string? raw = null;
        if (root.TryGetProperty("question", out var rawQuestion) && !TryText(rawQuestion, out raw))
        {
            return InvalidBody("question must be a string.");
        }

        if (!TryFlag(root, "stopped", out var stopped))
        {
            return NotBoolean("stopped");
        }

        if (!TryFlag(root, "web", out var web))
        {
            return NotBoolean("web");
        }

        string? question = null;
        if (raw is not null && (question = Clean(raw)) is null)
        {
            return InvalidQuestion("question");
        }

        var owner = Owner(caller!);
        if (await research.GetAsync(owner, id, ct) is not { } before)
        {
            return NotFound(id);
        }

        var restarts = before.Stopped && stopped == false;
        if (restarts && (await RunningAsync(owner, ct)).Count >= MaxRunning)
        {
            return TooMany();
        }

        if (await research.ChangeAsync(owner, id, question, stopped, web, ct) is not { } changed)
        {
            return NotFound(id);
        }

        // The store ignores the request for a stopped research.
        if (restarts || (question is not null && question != before.Question))
        {
            await RequestRunAsync(id, ct);
            changed = await research.GetAsync(owner, id, ct) ?? changed;
        }

        return new EndpointResult(200, await ViewAsync(caller!, changed, ct));
    }

    /// <summary>POST /api/research/{id}/questions: 201 with the stored open question. It queues no run.</summary>
    public async Task<EndpointResult> AddQuestionAsync(CallerIdentity? caller, string id, string body, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Parse(body) is not { } root || !root.TryGetProperty("text", out var rawText) || !TryText(rawText, out var raw))
        {
            return InvalidBody("The body must be a JSON object with a string text.");
        }

        if (Clean(raw!) is not { } text)
        {
            return InvalidQuestion("text");
        }

        var owner = Owner(caller!);
        if (await research.GetAsync(owner, id, ct) is null)
        {
            return NotFound(id);
        }

        return await research.AddQuestionAsync(owner, id, text, ct) is { } added
            ? new EndpointResult(201, added)
            : new EndpointResult(409, new ErrorResponse("too-many-questions",
                $"A research holds at most {ResearchLimits.MaxUserQuestions} open questions of its owner."));
    }

    /// <summary>GET /api/research/{id}/messages: 200 with the newest messages, oldest first.</summary>
    public async Task<EndpointResult> ListMessagesAsync(CallerIdentity? caller, string id, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        return await research.ListMessagesAsync(Owner(caller!), id, ct) is { } messages
            ? new EndpointResult(200, new ResearchMessagesResponse([.. messages.Select(ResearchMessageView.From)]))
            : NotFound(id);
    }

    /// <summary>POST /api/research/{id}/messages: 202 with the stored, queued message.</summary>
    public async Task<EndpointResult> AddMessageAsync(CallerIdentity? caller, string id, string body, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        if (Parse(body) is not { } root || !root.TryGetProperty("question", out var rawQuestion) || !TryText(rawQuestion, out var raw))
        {
            return InvalidBody("The body must be a JSON object with a string question.");
        }

        if (Clean(raw!) is not { } question)
        {
            return InvalidQuestion("question");
        }

        var owner = Owner(caller!);
        if (await research.GetAsync(owner, id, ct) is not { } found)
        {
            return NotFound(id);
        }

        if (found.Stopped)
        {
            return new EndpointResult(409, new ErrorResponse("research-stopped", "This research is stopped. Start it again to ask a question."));
        }

        if (await research.AddMessageAsync(owner, id, question, ct) is not { } message)
        {
            return NotFound(id);
        }

        try
        {
            await queue.EnqueueAsync(ResearchJobs.Chat(message.Id), ct);
        }
        catch
        {
            // No job: without this the message would stay pending for ever.
            await research.SetMessageStatusAsync(message.Id, AskStatus.Failed, "The question could not be queued.", CancellationToken.None);
            throw;
        }

        return new EndpointResult(202, ResearchMessageView.From(message));
    }

    /// <summary>POST /api/research/{id}/messages/{mid}/keep: 200 with the finding of the answer, the same one on each call.</summary>
    public async Task<EndpointResult> KeepAsync(CallerIdentity? caller, string id, string messageId, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        var owner = Owner(caller!);
        if (await research.GetAsync(owner, id, ct) is null)
        {
            return NotFound(id);
        }

        if (await research.GetMessageForWorkerAsync(messageId, ct) is not { } message || message.ResearchId != id)
        {
            return new EndpointResult(404, new ErrorResponse("not-found", $"No message with id '{messageId}'."));
        }

        return await research.KeepAsync(owner, id, messageId, ct) is { } finding
            ? new EndpointResult(200, finding)
            : new EndpointResult(409, new ErrorResponse("nothing-to-keep", "Only an answer with a source can be kept."));
    }

    /// <summary>POST /api/research/{id}/questions/{qid}/look: 202 with the open question, which a look works on.</summary>
    public async Task<EndpointResult> LookAsync(CallerIdentity? caller, string id, string questionId, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        var owner = Owner(caller!);
        if (await research.GetAsync(owner, id, ct) is not { } found)
        {
            return NotFound(id);
        }

        if ((await research.ListQuestionsAsync(owner, id, ct))?.FirstOrDefault(q => q.Id == questionId) is not { } question)
        {
            return NoQuestion(questionId);
        }

        if (found.Stopped)
        {
            return new EndpointResult(409, new ErrorResponse("research-stopped", "This research is stopped. Start it again to look for sources."));
        }

        if (!found.Web)
        {
            return new EndpointResult(409, new ErrorResponse("web-off", "Switch on the search for new sources first."));
        }

        var looking = new EndpointResult(202, question with { State = QuestionState.Looking });
        if (question.State == QuestionState.Looking)
        {
            return looking;
        }

        if (ResearchLimits.WeekFullUntil(await research.ListSuggestionsAsync(owner, id, ct) ?? [], time.GetUtcNow()) is { } again)
        {
            return new EndpointResult(429, new WeekFullResponse("week-full",
                $"This research got {ResearchLimits.MaxSuggestionsPerWeek} new sources in the last 7 days.",
                CaptureValidator.FormatTimestamp(again)));
        }

        switch (await research.BeginLookAsync(owner, id, questionId, ResearchLimits.MaxLooksPerDay, ct))
        {
            case LookStart.LimitReached:
                return new EndpointResult(429, new ErrorResponse("too-many-looks",
                    $"\"Look\" works {ResearchLimits.MaxLooksPerDay} times a day. Try again tomorrow."));
            case LookStart.Unknown:
                return NoQuestion(questionId);
            case LookStart.AlreadyLooking:
                return looking;
        }

        try
        {
            await queue.EnqueueAsync(ResearchJobs.LookQuestion(questionId), ct);
        }
        catch
        {
            // No job: without this the question would stay looking until the sweep.
            await research.EndLookAsync(questionId, CancellationToken.None);
            throw;
        }

        return looking;
    }

    /// <summary>POST /api/research/{id}/suggestions/{sid}/keep: 200 with the item of the source, the same one on each call.</summary>
    public async Task<EndpointResult> KeepSuggestionAsync(CallerIdentity? caller, string id, string suggestionId, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        var owner = Owner(caller!);
        if (await research.GetAsync(owner, id, ct) is not { } found
            || await research.ListSuggestionsAsync(owner, id, ct) is not { } suggestions)
        {
            return NotFound(id);
        }

        if (suggestions.FirstOrDefault(s => s.Id == suggestionId) is not { } suggestion)
        {
            return NoSuggestion(suggestionId);
        }

        if (suggestion.State == SuggestionState.Skipped)
        {
            return Decided("This source was skipped.");
        }

        if (suggestion.State == SuggestionState.Kept)
        {
            // A missing link means that the first call failed after its decision, so its run is missing too.
            if (await LinkAsync(owner, found, suggestion.ItemId!, ct))
            {
                await RequestRunAsync(id, CancellationToken.None);
            }

            return new EndpointResult(200, new KeptSourceResponse(suggestion.ItemId!));
        }

        var itemOwner = new ItemOwner(owner.Provider, owner.UserId);
        var scope = owners.ScopeFor(caller!);
        var address = PageAddress.Of(suggestion.Url);
        var itemId = await AddressItems.FindAsync(items, scope, address, null, ct);
        var made = false;
        if (itemId is null)
        {
            var item = AddressItems.New(itemOwner, address, CaptureClients.Research, time.GetUtcNow());
            var stored = await items.CreateIfAbsentAsync(item, ct);
            if (!stored.Created && stored.ExistingOwner != itemOwner)
            {
                throw new InvalidOperationException($"The id of the kept item {item.Id} is taken by another owner.");
            }

            itemId = item.Id;
            made = stored.Created;
        }

        // The item is stored: an aborted request must not leave it half way.
        var decided = await research.DecideAsync(owner, id, suggestionId, SuggestionState.Kept, itemId, CancellationToken.None);
        if (decided is not { State: SuggestionState.Kept })
        {
            if (made)
            {
                await items.DeleteAsync(scope, itemId, CancellationToken.None);
            }

            return decided is null ? NoSuggestion(suggestionId) : Decided("This source was skipped.");
        }

        // A parallel keep decided on another item: the one of this call would be a second item of the source.
        if (made && decided.ItemId != itemId)
        {
            await items.DeleteAsync(scope, itemId, CancellationToken.None);
            made = false;
        }

        await LinkAsync(owner, found, decided.ItemId!, CancellationToken.None);
        if (made)
        {
            await QueueCaptureAsync(itemId, address.Url);
        }
        else
        {
            await RequestRunAsync(id, CancellationToken.None);
        }

        return new EndpointResult(200, new KeptSourceResponse(decided.ItemId!));
    }

    /// <summary>POST /api/research/{id}/suggestions/{sid}/skip: 204, also on a second call.</summary>
    public async Task<EndpointResult> SkipSuggestionAsync(CallerIdentity? caller, string id, string suggestionId, CancellationToken ct)
    {
        if (policy.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        var owner = Owner(caller!);
        if (await research.GetAsync(owner, id, ct) is null)
        {
            return NotFound(id);
        }

        return await research.DecideAsync(owner, id, suggestionId, SuggestionState.Skipped, null, ct) switch
        {
            null => NoSuggestion(suggestionId),
            { State: SuggestionState.Kept } => Decided("This source was kept."),
            _ => new EndpointResult(204, null),
        };
    }

    private Task<bool> LinkAsync(KnowledgeOwner owner, Research found, string itemId, CancellationToken ct) =>
        knowledge.AddLinkAsync(owner, new KnowledgeLink("item-topic", itemId, found.TopicId, "owner"), ct);

    /// <summary>As for a capture: the item is stored, so a failed enqueue is logged and the sweep (D19) queues it.</summary>
    private async Task QueueCaptureAsync(string itemId, string url)
    {
        var message = new ProcessingMessage(itemId, ProcessingReason.Captured, Lane: QueueLanes.For(SourceTypes.FromUrl(url), url));
        try
        {
            await queue.EnqueueAsync(message, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Enqueue failed for kept item {ItemId}. The item is stored with status captured.", itemId);
        }
    }

    private async Task RequestRunAsync(string id, CancellationToken ct)
    {
        // The change is stored: an aborted request must not leave it without its run.
        if (!await research.RequestRunAsync(id, CancellationToken.None))
        {
            return;
        }

        try
        {
            await queue.EnqueueAsync(ResearchJobs.Run(id), ct);
        }
        catch
        {
            await research.FailRunAsync(id, "The research could not be queued.", null, CancellationToken.None);
            throw;
        }
    }

    private async Task<List<Research>> RunningAsync(KnowledgeOwner owner, CancellationToken ct) =>
        [.. (await research.ListAsync(owner, ct)).Where(r => !r.Stopped)];

    /// <summary>An active topic named after the question; a number follows a name that is taken.</summary>
    private async Task<string> CreateTopicAsync(KnowledgeOwner owner, string question, CancellationToken ct)
    {
        var name = TopicName(question);
        var candidate = name;
        for (var number = 2; ; number++)
        {
            if (await knowledge.CreateTopicAsync(owner, candidate, "topic", "active", null, null, ct) is { } topic)
            {
                return topic.Id;
            }

            candidate = $"{name} {number}";
        }
    }

    /// <summary>The question without its final question marks, cut at a word to at most <see cref="MaxNameLength"/> characters.</summary>
    private static string TopicName(string question)
    {
        var name = question;
        while (name.EndsWith('?'))
        {
            name = name[..^1].TrimEnd();
        }

        if (name.Length == 0)
        {
            name = question;
        }

        if (name.Length <= MaxNameLength)
        {
            return name;
        }

        var end = MaxNameLength;
        while (end > 0 && !char.IsWhiteSpace(name[end]))
        {
            end--;
        }

        // One long word: cut inside it, but not inside a surrogate pair.
        if (end == 0)
        {
            end = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
        }

        return name[..end].TrimEnd();
    }

    private async Task<ResearchView> ViewAsync(CallerIdentity caller, Research found, CancellationToken ct)
    {
        var owner = Owner(caller);
        var topic = await knowledge.GetTopicAsync(owner, found.TopicId, ct);
        var findings = await research.ListFindingsAsync(owner, found.Id, ct) ?? [];
        var questions = await research.ListQuestionsAsync(owner, found.Id, ct) ?? [];
        var sources = (await knowledge.ListItemsAfterAsync(owner, found.TopicId, null, ct))
            .OrderByDescending(i => i.CapturedAt, StringComparer.Ordinal)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .Take(MaxTopicSources)
            .ToList();
        var listed = sources.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var suggestions = await research.ListSuggestionsAsync(owner, found.Id, ct) ?? [];
        var scope = owners.ScopeFor(caller);
        foreach (var id in found.Citations.Concat(findings.SelectMany(f => f.Citations)))
        {
            if (listed.Add(id) && await items.GetAsync(scope, id, ct) is { } cited)
            {
                sources.Add(cited);
            }
        }

        return new ResearchView(found.Id, found.TopicId, topic!.Name, found.Question, found.Status, found.Stopped, found.Answer, found.Citations,
            findings, questions,
            [.. sources.Select(i => new ResearchSourceView(i.Id, i.DisplayTitle ?? i.Title ?? i.Url, i.Url, i.SourceType, i.CapturedAt, i.Summary))],
            found.UpdatedAt, found.Error, found.Web, found.NextLookAt,
            [.. suggestions.Where(x => x.State == SuggestionState.Waiting)
                .Select(x => new ResearchSuggestionView(x.Id, x.Title, x.Url, x.Place, x.Reason, x.FoundAt))]);
    }

    /// <summary>The root object of the body, or null when the body is not a JSON object.</summary>
    private static JsonElement? Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryText(JsonElement element, out string? text)
    {
        text = null;
        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            text = element.GetString();
            return true;
        }
        catch (InvalidOperationException) // A lone surrogate.
        {
            return false;
        }
    }

    /// <summary>False when the field is there and is not a boolean. An absent field gives null.</summary>
    private static bool TryFlag(JsonElement root, string name, out bool? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element))
        {
            return true;
        }

        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = element.GetBoolean();
        return true;
    }

    /// <summary>The question as stored: no NUL, trimmed. Null when the length does not fit.</summary>
    private static string? Clean(string raw)
    {
        var text = CaptureValidator.StripNul(raw)!.Trim();
        return text.Length is 0 or > MaxQuestionLength ? null : text;
    }

    private static KnowledgeOwner Owner(CallerIdentity caller) => new(caller.Provider, caller.UserId);

    private static EndpointResult InvalidBody(string message) => new(400, new ErrorResponse("invalid-body", message));

    private static EndpointResult InvalidQuestion(string field) =>
        new(400, new ErrorResponse("invalid-question", $"{field} must hold 1 to {MaxQuestionLength} characters."));

    private static EndpointResult NotBoolean(string field) => InvalidBody($"{field} must be a boolean.");

    private static EndpointResult NoQuestion(string id) => new(404, new ErrorResponse("not-found", $"No open question with id '{id}'."));

    private static EndpointResult NoSuggestion(string id) => new(404, new ErrorResponse("not-found", $"No suggestion with id '{id}'."));

    private static EndpointResult Decided(string message) => new(409, new ErrorResponse("already-decided", message));

    private static EndpointResult Exists() => new(409, new ErrorResponse("research-exists", "This topic has research already."));

    private static EndpointResult TooMany() =>
        new(409, new ErrorResponse("too-many-research", $"At most {MaxRunning} research topics can run. Stop one first."));

    private static EndpointResult NotFound(string id) => new(404, new ErrorResponse("not-found", $"No research with id '{id}'."));
}
