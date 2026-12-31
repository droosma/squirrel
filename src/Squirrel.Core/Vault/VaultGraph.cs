namespace Squirrel.Core;

public sealed record VaultEntity(KnowledgeEntity Entity, DateTimeOffset CreatedAt);

public sealed record KnowledgeGraph(IReadOnlyList<VaultEntity> Entities, IReadOnlyList<KnowledgeLink> Links);

public sealed record VaultGraph(
    IReadOnlyList<CaptureItem> Items,
    IReadOnlyList<KnowledgeTopic> Topics,
    IReadOnlyList<VaultEntity> Entities,
    IReadOnlyList<KnowledgeLink> Links,
    IReadOnlyList<LearningDetail> Learnings,
    IReadOnlyDictionary<string, IReadOnlyList<StoredExtract>> Extracts)
{
    public ExtractKinds Kinds { get; init; } = ExtractKinds.Default;

    /// <summary>By entity id, the items that were made for that entity (a book or a tool that Squirrel found).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ItemsOfEntity { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
}

/// <summary>The nodes that have a note (docs/vault-contract.md, "Folder and notes").</summary>
public static class VaultNodes
{
    public const string Home = "home";
    public const string Link = "link";
    public const string Learning = "learning";
    public const string Topic = "topic";
    public const string Entity = "entity";
}
