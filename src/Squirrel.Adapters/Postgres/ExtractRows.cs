namespace Squirrel.Adapters.Postgres;

public sealed class ItemExtractRow
{
    public required string ItemId { get; set; }

    public required string Kind { get; set; }

    public int Position { get; set; }

    public required string Text { get; set; }

    public string? Detail { get; set; }

    public string? Quote { get; set; }

    public int Version { get; set; }
}
