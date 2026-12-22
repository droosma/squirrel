namespace Squirrel.Core;

/// <summary>
/// A question about the owner's collection with a written answer (D108, capture contract v11 "The ask shape").
/// <see cref="Status"/> is one of <see cref="AskStatus"/>. <see cref="Citations"/> holds item ids and
/// <see cref="EvidenceJson"/> the recall result snapshot; both stay empty until the ask is answered.
/// </summary>
public sealed record Ask(string Id, ItemOwner Owner, string Question, string Status, string? Answer,
                         IReadOnlyList<string> Citations, string? EvidenceJson, string CreatedAt, string? AnsweredAt, string? Error);

/// <summary>The values of <see cref="Ask.Status"/>.</summary>
public static class AskStatus
{
    public const string Pending = "pending";
    public const string Answering = "answering";
    public const string Answered = "answered";
    public const string WaitingQuota = "waiting-quota";
    public const string Failed = "failed";
}

public sealed record AskPage(IReadOnlyList<Ask> Items, string? ContinuationToken);

/// <summary>
/// Outbound port: the asks and their answers (docs/pipeline-contract.md "Ask store"). Self-hosted targets only (D47):
/// no Cosmos adapter.
/// </summary>
public interface IAskStore
{
    /// <summary>Stores a <see cref="AskStatus.Pending"/> ask with a new id and returns it.</summary>
    Task<Ask> CreateAsync(ItemOwner owner, string question, CancellationToken ct);

    /// <summary>The ask, or null when the id is unknown or another owner's.</summary>
    Task<Ask?> GetAsync(ItemOwner owner, string id, CancellationToken ct);

    /// <summary>The ask of any owner, or null. Only the worker calls it.</summary>
    Task<Ask?> GetForWorkerAsync(string id, CancellationToken ct);

    /// <summary>
    /// One page of the owner's asks, createdAt descending, ties by id ascending (ordinal).
    /// Throws <see cref="InvalidContinuationTokenException"/> when the store cannot read the continuation token.
    /// </summary>
    Task<AskPage> ListAsync(ItemOwner owner, string? continuationToken, int pageSize, CancellationToken ct);

    /// <summary>Writes status and error. False, and nothing changes, when the ask does not exist or is answered or failed.</summary>
    Task<bool> SetStatusAsync(string id, string status, string? error, CancellationToken ct);

    /// <summary>
    /// Sets <see cref="AskStatus.Answered"/>, answeredAt, the answer, citations and evidence, and clears the error.
    /// False, and nothing changes, when the ask does not exist or is answered or failed.
    /// </summary>
    Task<bool> CompleteAsync(string id, string answer, IReadOnlyList<string> citations, string evidenceJson, CancellationToken ct);
}
