namespace Squirrel.Core;

public sealed record Learning(string Id, string Text, string Why, string? How, int Links, int Sources, bool Done, string CreatedAt)
{
    public ItemLearning? Item { get; init; }
}

public sealed record ItemLearning(string Text, string Why, string? How, string? Quote, int Position, bool IsNew);

public sealed record LearningEntry(string Text, string Why, string? How, string? Quote, int Position, string? JoinId = null, string? AskId = null, string? AskReason = null);

public sealed record ItemLearningView(string Id, string Text, string Why, string? How, int Links, bool IsNew, bool Done);

public sealed record ItemLearningCounts(int Total, int Known, int NewOpen);

public sealed record ReplaceResult(IReadOnlyList<string> Ids);

public static class LearningSorts
{
    public const string Heard = "heard";
    public const string Newest = "newest";
}

public sealed record LearningQuery(string Sort, bool Todo, string? TopicId, string? ContinuationToken);

public sealed record LearningPage(IReadOnlyList<Learning> Learnings, int Total, int Done, int Links, string? ContinuationToken)
{
    public const int Size = 50;
}

public sealed record LearningDetail(Learning Learning, IReadOnlyList<LearningSource> Sources, IReadOnlyList<LearningAsk> Asks);

public sealed record LearningSource(string ItemId, string Text, string? Quote, bool Original, string? About);

public sealed record LearningAsk(string Id, string Text, string Why, string? Differs = null);

public enum SplitStatus
{
    Split,
    NotFound,
    LastSource,
}

public sealed record SplitResult(SplitStatus Status, string? Id);

public interface ILearningStore
{
    public const int MaxQuestions = 5;

    Task<IReadOnlyList<Learning>> CandidatesAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<string> texts, int limit, CancellationToken ct);

    Task<ReplaceResult> ReplaceForItemAsync(KnowledgeOwner owner, string itemId, IReadOnlyList<LearningEntry> entries, CancellationToken ct);

    Task<IReadOnlyList<Learning>> ListForItemAsync(KnowledgeOwner owner, string itemId, CancellationToken ct);

    Task<IReadOnlyDictionary<string, ItemLearningCounts>> CountForItemsAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken ct);

    Task<LearningPage> ListAsync(KnowledgeOwner owner, LearningQuery query, CancellationToken ct);

    Task<LearningDetail?> GetAsync(KnowledgeOwner owner, string id, CancellationToken ct);

    Task<IReadOnlyList<LearningDetail>> ListDetailsAsync(KnowledgeOwner owner, CancellationToken ct);

    Task<Learning?> SetDoneAsync(KnowledgeOwner owner, string id, bool done, CancellationToken ct);

    Task<SplitResult> SplitAsync(KnowledgeOwner owner, string id, string itemId, CancellationToken ct);

    Task<string?> AnswerAsync(KnowledgeOwner owner, string id, string otherId, bool same, CancellationToken ct);
}

public static class LearningWords
{
    private const int EarlierCut = 90;

    private const int EarlierCutShortest = EarlierCut - 2;

    /// <summary>True when the texts are equal, or <paramref name="stored"/> is the start of <paramref name="fresh"/> that an earlier release cut at 90 characters.</summary>
    public static bool Same(string stored, string fresh) =>
        stored == fresh
        || (stored.Length is >= EarlierCutShortest and <= EarlierCut && fresh.Length > stored.Length && fresh.StartsWith(stored, StringComparison.Ordinal));
}
