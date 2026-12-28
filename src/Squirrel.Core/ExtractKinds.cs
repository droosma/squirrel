namespace Squirrel.Core;

/// <summary>A kind of information that Squirrel takes from an item (docs/pipeline-contract.md "Extracts").</summary>
public sealed record ExtractKind(string Name, string Label, string NoteProperty, int Max, bool InResearch);

/// <summary>The list of kinds, in the order in which the page of a link shows them.</summary>
public sealed class ExtractKinds(params IReadOnlyList<ExtractKind> all)
{
    public const string Facts = "facts";

    public static ExtractKinds Default { get; } = new(
        new ExtractKind(Facts, "Facts and numbers", "facts", 8, false));

    public IReadOnlyList<ExtractKind> All { get; } = all;

    public ExtractKind? Find(string name) => All.FirstOrDefault(k => k.Name == name);
}

public sealed record ExtractEntry(string Text, string? Detail, string? Quote)
{
    public const int MaxTextLength = 300;
    public const int MaxDetailLength = 500;
    public const int MaxQuoteLength = 200;
}

public sealed record StoredExtract(string Kind, int Position, string Text, string? Detail, string? Quote, int Version);

/// <summary>The entries of one kind of an item, as <c>GET /api/captures/{id}</c> returns them (contract v27).</summary>
public sealed record ItemExtractGroup(string Kind, string Label, IReadOnlyList<ExtractEntry> Entries);

/// <summary>Outbound port for the entries of items. Every adapter passes the shared suite <c>ExtractStoreContract</c>.</summary>
public interface IExtractStore
{
    /// <summary>Replaces the entries of one kind of the item. False, and nothing is written, when the item is gone.</summary>
    Task<bool> ReplaceAsync(string itemId, string kind, IReadOnlyList<ExtractEntry> entries, int version, CancellationToken ct);

    /// <summary>The entries of every kind of the item, by kind and position.</summary>
    Task<IReadOnlyList<StoredExtract>> ListAsync(string itemId, CancellationToken ct);

    Task<IReadOnlyDictionary<string, IReadOnlyList<StoredExtract>>> ListManyAsync(IReadOnlyCollection<string> itemIds, CancellationToken ct);
}
