namespace Squirrel.Adapters.Postgres;

public sealed class LearningRow
{
    public required string Id { get; set; }

    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public required string Text { get; set; }

    public required string Why { get; set; }

    public string? How { get; set; }

    public required string TextItemId { get; set; }

    public DateTimeOffset? DoneAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class LearningSourceRow
{
    public required string LearningId { get; set; }

    public required string ItemId { get; set; }

    public required string Text { get; set; }

    public required string Why { get; set; }

    public string? How { get; set; }

    public string? Quote { get; set; }

    public int Position { get; set; }

    public DateTimeOffset AddedAt { get; set; }
}

public sealed class LearningPairRow
{
    public const string Asked = "asked";

    public const string Different = "different";

    public required string OwnerProvider { get; set; }

    public required string OwnerUserId { get; set; }

    public required string AId { get; set; }

    public required string BId { get; set; }

    public required string State { get; set; }

    public string? ReasonItemId { get; set; }

    public string? Differs { get; set; }
}
