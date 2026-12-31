namespace Squirrel.Core;

/// <summary>How long an item takes. <see cref="Kind"/> is <c>read</c>, <c>listen</c> or <c>watch</c> (docs/pipeline-contract.md "Estimate rules").</summary>
public sealed record ReadingEstimate(int Seconds, string Kind);

/// <summary>
/// One page request of a reading queue. <see cref="Sort"/> is <see cref="Newest"/> or <see cref="Oldest"/>, by queuedAt, ties by item id ascending (ordinal).
/// <see cref="TopicId"/> and <see cref="Tag"/> (normalized) filter; both combine with AND.
/// </summary>
public sealed record QueueQuery(string Sort, string? TopicId, string? Tag, string? ContinuationToken, int PageSize)
{
    public const string Newest = "newest";
    public const string Oldest = "oldest";
}

/// <summary>One unread entry joined with its item (capture contract v10, GET /api/queue).</summary>
public sealed record QueueEntryView(string Id, string? Title, string? DisplayTitle, string SourceType, string? Summary,
                                    IReadOnlyList<string> Tags, string QueuedAt, ReadingEstimate? Estimate, bool HasText = false);

/// <summary>One page. <see cref="UnreadCount"/> counts all unread entries of settled items of the owner, whatever the filters and the page.</summary>
public sealed record QueuePage(IReadOnlyList<QueueEntryView> Items, string? ContinuationToken, int UnreadCount);

public sealed record QueueState(bool Unread, ReadingEstimate? Estimate);

/// <summary>
/// Outbound port: the reading queue, one entry per owner and item (D104, docs/pipeline-contract.md "Reading queue").
/// Deleting an item deletes its entries. The Azure target has none (D47).
/// </summary>
public interface IReadingQueueStore
{
    /// <summary>
    /// Inserts an unread entry, or makes the owner's existing one unread again (its queuedAt and estimate stay). False when no item has this id.
    /// The store does not check who owns the item: the caller does.
    /// </summary>
    Task<bool> AddAsync(ItemOwner owner, string itemId, CancellationToken ct);

    /// <summary>
    /// Inserts an unread entry when the owner has none for this item. An existing entry, unread or done, stays unchanged.
    /// True only when it inserted. The store does not check who owns the item: the caller does.
    /// </summary>
    Task<bool> AddIfMissingAsync(ItemOwner owner, string itemId, CancellationToken ct);

    /// <summary>Marks the owner's unread entry done. False when there is none.</summary>
    Task<bool> MarkDoneAsync(ItemOwner owner, string itemId, CancellationToken ct);

    /// <summary>
    /// One page of the owner's unread entries whose item is settled (status not <c>captured</c> or <c>processing</c>).
    /// Throws <see cref="InvalidContinuationTokenException"/> when the store cannot read the continuation token, or the token is from another sort, topic or tag.
    /// </summary>
    Task<QueuePage> ListAsync(ItemOwner owner, QueueQuery query, CancellationToken ct);

    Task<IReadOnlyDictionary<string, QueueState>> StatesAsync(ItemOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken ct);

    /// <summary>Writes the estimate to every entry of the item, of every owner, done entries included. Returns the number of entries.</summary>
    Task<int> SetEstimateAsync(string itemId, ReadingEstimate estimate, CancellationToken ct);
}
