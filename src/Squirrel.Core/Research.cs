namespace Squirrel.Core;

/// <summary>
/// A question on one topic of the owner, with its stored answer (D809, capture contract v18 "The research shape").
/// <see cref="Status"/> is one of <see cref="ResearchStatus"/>. <see cref="Citations"/> holds item ids.
/// <see cref="Web"/> is the switch for new sources (D824), <see cref="NextLookAt"/> the earliest time of the next weekly look,
/// and <see cref="Changes"/> goes up when the suggestions or the state of a question change.
/// </summary>
public sealed record Research(string Id, KnowledgeOwner Owner, string TopicId, string Question, string Status, bool Stopped,
    string? Answer, IReadOnlyList<string> Citations, string CreatedAt, string? UpdatedAt, string? Error,
    bool Web, string? NextLookAt, int Changes);

/// <summary>
/// A statement with its sources. <see cref="Kind"/> is one of <see cref="FindingKind"/>, <see cref="Origin"/> one of <see cref="ResearchOrigin"/>.
/// <see cref="Why"/> is the reason for it, or null.
/// </summary>
public sealed record ResearchFinding(string Id, string Text, IReadOnlyList<string> Citations, string Kind, string Origin, string? Why = null);

/// <summary>
/// An open question. <see cref="Origin"/> is <see cref="ResearchOrigin.Model"/> or <see cref="ResearchOrigin.User"/>,
/// <see cref="State"/> one of <see cref="QuestionState"/>.
/// </summary>
public sealed record ResearchQuestion(string Id, string Text, string Origin, string State);

/// <summary>An open question with the id of its research, for the worker.</summary>
public sealed record ResearchLookQuestion(string ResearchId, ResearchQuestion Question);

/// <summary>A source found on the web, which counts only after "Keep" (D824). <see cref="State"/> is one of <see cref="SuggestionState"/>.</summary>
public sealed record ResearchSuggestion(string Id, string Title, string Url, string Place, string Reason, string State, string FoundAt, string? ItemId);

/// <summary>What <see cref="IResearchStore.BeginLookAsync"/> did.</summary>
public enum LookStart
{
    Started,
    AlreadyLooking,
    LimitReached,
    Unknown,
}

/// <summary>The values of <see cref="ResearchQuestion.State"/>.</summary>
public static class QuestionState
{
    public const string Open = "open";
    public const string Looking = "looking";
}

/// <summary>The values of <see cref="ResearchSuggestion.State"/>.</summary>
public static class SuggestionState
{
    public const string Waiting = "waiting";
    public const string Kept = "kept";
    public const string Skipped = "skipped";
}

/// <summary>One turn of the chat. <see cref="Status"/> is one of <see cref="AskStatus"/>.</summary>
public sealed record ResearchMessage(string Id, string ResearchId, string Question, string Status, string? Answer,
    IReadOnlyList<string> Citations, bool? Answered, string? KeptFindingId, string CreatedAt, string? Error);

/// <summary>A finding as a run made it.</summary>
public sealed record ResearchResultFinding(string Text, IReadOnlyList<string> Citations, string Kind, string? Why = null);

/// <summary>What a run writes, after the checks of the job (docs/pipeline-contract.md "Prompt rules").</summary>
public sealed record ResearchResult(string? Answer, IReadOnlyList<string> Citations, IReadOnlyList<ResearchResultFinding> Findings,
    IReadOnlyList<string> OpenQuestions, IReadOnlyList<string> AnsweredQuestions);

/// <summary>The queue message of a research run.</summary>
public static class ResearchJobs
{
    public static ProcessingMessage Run(string researchId) =>
        new(researchId, ProcessingReason.ResearchRun, Kind: JobKinds.ResearchRun, Lane: QueueLanes.Knowledge);

    public static ProcessingMessage Chat(string messageId) =>
        new(messageId, ProcessingReason.ResearchChat, Kind: JobKinds.ResearchChat, Lane: QueueLanes.Ask);

    public static ProcessingMessage Look(string researchId) =>
        new(researchId, ProcessingReason.ResearchLook, Kind: JobKinds.ResearchLook, Lane: QueueLanes.Knowledge);

    public static ProcessingMessage LookQuestion(string questionId) =>
        new(questionId, ProcessingReason.ResearchLookQuestion, Kind: JobKinds.ResearchLook, Lane: QueueLanes.Knowledge);
}

/// <summary>The values of <see cref="Research.Status"/>.</summary>
public static class ResearchStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Ready = "ready";
    public const string WaitingQuota = "waiting-quota";
    public const string Failed = "failed";
}

/// <summary>The values of <see cref="ResearchFinding.Kind"/>.</summary>
public static class FindingKind
{
    public const string Agree = "agree";
    public const string OneSource = "one-source";
    public const string Disagree = "disagree";
}

/// <summary>Who made a finding or a question.</summary>
public static class ResearchOrigin
{
    public const string Model = "model";
    public const string Chat = "chat";
    public const string User = "user";
}

/// <summary>The limits of the research store (capture contract v18 "Limits").</summary>
public static class ResearchLimits
{
    public const int MaxUserQuestions = 20;
    public const int MaxListedMessages = 200;
    public const int MaxModelQuestions = 6;

    /// <summary>The most "Look" calls of one user on one UTC day.</summary>
    public const int MaxLooksPerDay = 10;

    /// <summary>A longer address (UTF-8 bytes) is not stored as a suggestion.</summary>
    public const int MaxSuggestionUrlBytes = 2000;

    /// <summary>The most suggestions one research gets within <see cref="SuggestionWindow"/>.</summary>
    public const int MaxSuggestionsPerWeek = 5;

    /// <summary>The span in which <c>maxPerWeek</c> of <see cref="IResearchStore.AddSuggestionsAsync"/> counts.</summary>
    public static readonly TimeSpan SuggestionWindow = TimeSpan.FromDays(7);

    /// <summary>When a research with these suggestions has room again, or null when it has room at <paramref name="now"/>.</summary>
    public static DateTimeOffset? WeekFullUntil(IReadOnlyList<ResearchSuggestion> known, DateTimeOffset now)
    {
        var recent = known.Select(s => CaptureValidator.ParseTimestamp(s.FoundAt)!.Value)
            .Where(at => at > now - SuggestionWindow).Order().ToList();
        return recent.Count < MaxSuggestionsPerWeek ? null : recent[^MaxSuggestionsPerWeek] + SuggestionWindow;
    }
}

/// <summary>
/// Outbound port: research, its findings, open questions and chat (docs/pipeline-contract.md "Research store").
/// Operations with an owner answer null or false for another owner's id; operations without one are for the worker
/// and for code that already holds an id of the owner. Self-hosted targets only (D47): no Cosmos adapter.
/// </summary>
public interface IResearchStore
{
    /// <summary>
    /// A <see cref="ResearchStatus.Pending"/> research. Opens the stopped research of the topic again when there is one.
    /// Null when the topic has running research. The caller checked the topic and the limit of running research.
    /// </summary>
    Task<Research?> StartAsync(KnowledgeOwner owner, string topicId, string question, bool web, CancellationToken ct);

    Task<Research?> GetAsync(KnowledgeOwner owner, string id, CancellationToken ct);

    Task<Research?> GetForWorkerAsync(string id, CancellationToken ct);

    /// <summary>The owner's research, createdAt descending, ties by id ascending (ordinal), stopped ones included.</summary>
    Task<IReadOnlyList<Research>> ListAsync(KnowledgeOwner owner, CancellationToken ct);

    /// <summary>
    /// Writes the given values; null leaves a value. A stop ends the current run. A stop, or <paramref name="web"/> off, ends the looks.
    /// Null when unknown.
    /// </summary>
    Task<Research?> ChangeAsync(KnowledgeOwner owner, string id, string? question, bool? stopped, bool? web, CancellationToken ct);

    /// <summary>True: the caller queues a run job (docs/pipeline-contract.md "Run state").</summary>
    Task<bool> RequestRunAsync(string id, CancellationToken ct);

    /// <summary>The run number when the job does the run, else null.</summary>
    Task<int?> BeginRunAsync(string id, CancellationToken ct);

    /// <summary>Sets <see cref="ResearchStatus.WaitingQuota"/>. False when the run can no longer write.</summary>
    Task<bool> WaitRunAsync(string id, int run, CancellationToken ct);

    /// <summary>Ends a run, or a request that has no job (<paramref name="run"/> null), with an error. True: the caller queues one more job.</summary>
    Task<bool> FailRunAsync(string id, string error, int? run, CancellationToken ct);

    /// <summary>Writes the result of a run. True: the caller queues one more job.</summary>
    Task<bool> FinishRunAsync(string id, int run, ResearchResult result, CancellationToken ct);

    /// <summary>The ids of the research that is not stopped and has a queued run or is <see cref="ResearchStatus.Pending"/>.</summary>
    Task<IReadOnlyList<string>> ListQueuedRunsAsync(CancellationToken ct);

    /// <summary>The ids of the research that is not stopped and is running or waiting for quota.</summary>
    Task<IReadOnlyList<string>> ListBusyRunsAsync(CancellationToken ct);

    /// <summary>The findings of the model in its order, then those from the chat, oldest first. Null when unknown.</summary>
    Task<IReadOnlyList<ResearchFinding>?> ListFindingsAsync(KnowledgeOwner owner, string id, CancellationToken ct);

    /// <summary>The open questions, oldest first. Null when unknown.</summary>
    Task<IReadOnlyList<ResearchQuestion>?> ListQuestionsAsync(KnowledgeOwner owner, string id, CancellationToken ct);

    /// <summary>Adds a user question. Null when unknown or the research has <see cref="ResearchLimits.MaxUserQuestions"/> of them.</summary>
    Task<ResearchQuestion?> AddQuestionAsync(KnowledgeOwner owner, string id, string text, CancellationToken ct);

    /// <summary>Adds a <see cref="AskStatus.Pending"/> message. Null when unknown.</summary>
    Task<ResearchMessage?> AddMessageAsync(KnowledgeOwner owner, string id, string question, CancellationToken ct);

    /// <summary>The newest <see cref="ResearchLimits.MaxListedMessages"/> messages, createdAt ascending, ties by id ascending. Null when unknown.</summary>
    Task<IReadOnlyList<ResearchMessage>?> ListMessagesAsync(KnowledgeOwner owner, string id, CancellationToken ct);

    /// <summary>The newest messages of all research of the owner, createdAt descending, ties by id ascending.</summary>
    Task<IReadOnlyList<ResearchMessage>> ListRecentMessagesAsync(KnowledgeOwner owner, int count, CancellationToken ct);

    Task<ResearchMessage?> GetMessageForWorkerAsync(string messageId, CancellationToken ct);

    /// <summary>The ids of the messages of all owners that are not final and were created before <paramref name="createdBefore"/>.</summary>
    Task<IReadOnlyList<string>> ListOpenMessagesAsync(DateTimeOffset createdBefore, CancellationToken ct);

    /// <summary>Writes status and error. False, and nothing changes, when the message is gone or final.</summary>
    Task<bool> SetMessageStatusAsync(string messageId, string status, string? error, CancellationToken ct);

    /// <summary>Sets <see cref="AskStatus.Answered"/> and clears the error. False, and nothing changes, when the message is gone or final.</summary>
    Task<bool> CompleteMessageAsync(string messageId, string answer, IReadOnlyList<string> citations, bool answered, string kind, CancellationToken ct);

    /// <summary>
    /// The finding of the message; two calls give one finding. Null when the message is unknown, not answered
    /// or its sources do not hold the answer.
    /// </summary>
    Task<ResearchFinding?> KeepAsync(KnowledgeOwner owner, string id, string messageId, CancellationToken ct);

    /// <summary>
    /// Stores in order and returns the number stored. Of each entry only title, address, place and reason count: the store sets the id,
    /// <see cref="SuggestionState.Waiting"/> and the time. Not stored: an address the research has in any state, after
    /// <see cref="UrlResolver.Normalize"/>, and everything once <paramref name="maxPerWeek"/> were found within
    /// <see cref="ResearchLimits.SuggestionWindow"/>. Nothing for a research that is gone, stopped or off.
    /// </summary>
    Task<int> AddSuggestionsAsync(string researchId, IReadOnlyList<ResearchSuggestion> found, int maxPerWeek, CancellationToken ct);

    /// <summary>All suggestions in every state, oldest first, ties by id. Null when unknown.</summary>
    Task<IReadOnlyList<ResearchSuggestion>?> ListSuggestionsAsync(KnowledgeOwner owner, string researchId, CancellationToken ct);

    /// <summary>
    /// Changes only a waiting suggestion, to kept with <paramref name="itemId"/> or to skipped. Returns it as it then is. Null when unknown.
    /// </summary>
    Task<ResearchSuggestion?> DecideAsync(KnowledgeOwner owner, string researchId, string suggestionId, string state, string? itemId, CancellationToken ct);

    /// <summary>Sets an open question to looking, when the owner has fewer than <paramref name="maxPerDay"/> looks on this UTC day.</summary>
    Task<LookStart> BeginLookAsync(KnowledgeOwner owner, string researchId, string questionId, int maxPerDay, CancellationToken ct);

    Task<ResearchLookQuestion?> GetQuestionForWorkerAsync(string questionId, CancellationToken ct);

    /// <summary>Sets the question to open. Nothing when it is gone.</summary>
    Task EndLookAsync(string questionId, CancellationToken ct);

    /// <summary>The ids of the looking questions.</summary>
    Task<IReadOnlyList<string>> ListLookingQuestionsAsync(CancellationToken ct);

    /// <summary>At most <paramref name="limit"/> research that is due for a weekly look, the longest due first.</summary>
    Task<IReadOnlyList<string>> DueForLookAsync(DateTimeOffset now, int limit, CancellationToken ct);

    /// <summary>Writes the time of the next weekly look. Nothing for a research that is gone, stopped or off.</summary>
    Task ScheduleLookAsync(string researchId, DateTimeOffset at, CancellationToken ct);
}
