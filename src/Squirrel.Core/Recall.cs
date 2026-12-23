namespace Squirrel.Core;

/// <summary>
/// Outbound port: the ranked recall search (D102, D103), the one operation behind GET /api/recall and the MCP tool
/// <c>recall</c> (capture contract v9, docs/pipeline-contract.md "Recall store"). Self-hosted targets only (D47):
/// no Cosmos adapter. Every row carries the owner, and the operation reads only the caller's items and knowledge rows.
/// </summary>
public interface IRecallStore
{
    /// <summary>
    /// The ranked <see cref="RecallResult"/> for <paramref name="query"/> in <paramref name="scope"/>: the items,
    /// claims, entities and topics that match, each group at most <see cref="RecallQuery.Limit"/> rows, score
    /// descending with the contract's tie-break (docs/pipeline-contract.md "Recall store"). Archived items are
    /// included and flagged. A query with no term to match answers no group.
    /// </summary>
    Task<RecallResult> SearchAsync(OwnerScope scope, RecallQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// A recall search (capture contract v9 "GET /api/recall"). The endpoint validates the text (1 to 200 characters)
/// and the limit (default 20, at most 50) before it calls the store. Whitespace separates terms, a quoted phrase
/// matches as a phrase and <c>-term</c> excludes a term: the full-text search rules of the store.
/// </summary>
public sealed record RecallQuery(string Text, int Limit);

/// <summary>The response of a recall search: the four ranked groups (capture contract v9 "GET /api/recall").</summary>
public sealed record RecallResult(
    IReadOnlyList<RecallItemHit> Items,
    IReadOnlyList<RecallClaimHit> Claims,
    IReadOnlyList<RecallEntityHit> Entities,
    IReadOnlyList<RecallTopicHit> Topics);

/// <summary>
/// One matching item. <see cref="MatchedIn"/> lists the fields that matched, each of <see cref="RecallFields"/>;
/// a displayTitle match is reported as <see cref="RecallFields.Title"/>. An item that only the graph found (an
/// entity or topic match) carries half the score of that hit; an item that only a claim found carries the claim's
/// score. <see cref="Excerpt"/> shows the match in context and holds at most 200 characters.
/// </summary>
public sealed record RecallItemHit(
    string Id,
    string? Title,
    string SourceType,
    string CapturedAt,
    bool Archived,
    double Score,
    IReadOnlyList<string> MatchedIn,
    string? Excerpt)
{
    /// <summary>Where the terms to match stand in <see cref="Excerpt"/>, in order and without overlap (capture contract v12
    /// "Highlight marks"). Empty for an ask answered before v12.</summary>
    public IReadOnlyList<RecallHighlight> Highlights { get; init; } = [];
}

/// <summary>One marked range of an excerpt, in UTF-16 code units; <see cref="End"/> is exclusive.</summary>
public sealed record RecallHighlight(int Start, int End);

/// <summary>One matching claim, with the id of the item it is a statement from.</summary>
public sealed record RecallClaimHit(string ItemId, string Text, double Score);

/// <summary>One matching entity, with the ids of the items that name it.</summary>
public sealed record RecallEntityHit(string Id, string Name, string Type, IReadOnlyList<string> ItemIds, double Score);

/// <summary>One matching topic, with the number of items it holds.</summary>
public sealed record RecallTopicHit(string Id, string Name, int ItemCount, double Score);

/// <summary>The field names of <see cref="RecallItemHit.MatchedIn"/> (capture contract v9 "GET /api/recall").</summary>
public static class RecallFields
{
    public const string Title = "title";
    public const string Note = "note";
    public const string Summary = "summary";
    public const string Tags = "tags";
    public const string Text = "text";
    public const string Claim = "claim";
    public const string Entity = "entity";
    public const string Topic = "topic";
}
