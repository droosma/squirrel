namespace Squirrel.Adapters.Postgres;

/// <summary>A topic (D80). NameKey is the lower-case name, unique per owner.</summary>
public sealed class TopicRow
{
    public required string Id { get; set; }
    public required string Provider { get; set; }
    public required string UserId { get; set; }
    public required string Name { get; set; }
    public required string NameKey { get; set; }
    public required string Kind { get; set; }
    public required string State { get; set; }
    public string? Description { get; set; }
    public string? Digest { get; set; }
    public string? Tag { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int? BuiltFromItemCount { get; set; }
    public int? DigestVersion { get; set; }
    public string? DigestLastItemId { get; set; }
}

/// <summary>One press of the digest button (D93).</summary>
public sealed class DigestRunRow
{
    public required string Id { get; set; }
    public required string Provider { get; set; }
    public required string UserId { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int TopicsUpdated { get; set; }
    public int ItemsFolded { get; set; }
    public int Skipped { get; set; }
}

/// <summary>An entity. MergedInto points at the target of a merge; a row is never deleted.</summary>
public sealed class EntityRow
{
    public required string Id { get; set; }
    public required string Provider { get; set; }
    public required string UserId { get; set; }
    public required string Type { get; set; }
    public required string Name { get; set; }
    public required string NameKey { get; set; }
    public string? MergedInto { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? Url { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
}

public sealed class EntityAliasRow
{
    public required string EntityId { get; set; }
    public required string Alias { get; set; }
    public required string AliasKey { get; set; }
}

/// <summary>A claim. Its item is required; the claim goes with the item.</summary>
public sealed class ClaimRow
{
    public required string Id { get; set; }
    public required string Provider { get; set; }
    public required string UserId { get; set; }
    public required string ItemId { get; set; }
    public required string Text { get; set; }
    public string? Quote { get; set; }
    public string? SubjectEntityId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A typed edge. FromType and ToType follow from Kind; they are stored so the neighbour query needs no join.</summary>
public sealed class LinkRow
{
    public long Id { get; set; }
    public required string Provider { get; set; }
    public required string UserId { get; set; }
    public required string Kind { get; set; }
    public required string FromType { get; set; }
    public required string FromId { get; set; }
    public required string ToType { get; set; }
    public required string ToId { get; set; }
    public required string Origin { get; set; }
    public string? SourceItemId { get; set; }
    public double? Confidence { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
