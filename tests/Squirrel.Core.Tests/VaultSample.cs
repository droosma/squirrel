namespace Squirrel.Core.Tests;

internal static class VaultSample
{
    public const string Reel = "10000000-0000-4000-8000-000000000001";
    public const string Article = "10000000-0000-4000-8000-000000000002";
    public const string Rules = "20000000-0000-4000-8000-000000000001";
    public const string AgenticOs = "30000000-0000-4000-8000-000000000001";
    public const string Aiden = "40000000-0000-4000-8000-000000000001";
    public const string ClaudeCode = "40000000-0000-4000-8000-000000000002";
    public const string ClaudeMd = "40000000-0000-4000-8000-000000000003";
    public const string NodeJs = "40000000-0000-4000-8000-000000000004";
    public const string Created = "2026-12-19T11:00:00.000Z";

    public static readonly IReadOnlyDictionary<string, string> NoNames = new Dictionary<string, string>();

    public static CaptureItem Item(string id, string title, string capturedAt = Created, string? note = null, string? summary = null,
        string sourceType = "web", string? url = null, IReadOnlyList<string>? tags = null) =>
        new(id, 2, url ?? $"https://example.com/{id}", title, null, note, sourceType, "done", capturedAt, capturedAt, "web", summary, [], tags ?? [], null, capturedAt);

    public static VaultEntity Entity(string id, string type, string name, string? url = null, string createdAt = Created) =>
        new(new KnowledgeEntity(id, type, name, [], url), DateTimeOffset.Parse(createdAt, System.Globalization.CultureInfo.InvariantCulture));

    public static KnowledgeTopic Topic(string id, string name, string? digest = null) => new(id, name, "topic", "active", null, digest, null, Created, Created);

    public static KnowledgeLink Link(string kind, string from, string to) => new(kind, from, to, "model");

    public static LearningDetail Learning(string id, string text, string why, string? how, IReadOnlyList<LearningSource> sources, int? real = null, bool done = false) =>
        new(new Learning(id, text, why, how, sources.Count, real ?? sources.Count, done, Created), sources, []);

    public static LearningSource Source(string itemId, string? quote = null, bool original = false) => new(itemId, "", quote, original, null);

    public static VaultGraph Graph(IReadOnlyList<CaptureItem>? items = null, IReadOnlyList<KnowledgeTopic>? topics = null, IReadOnlyList<VaultEntity>? entities = null,
        IReadOnlyList<KnowledgeLink>? links = null, IReadOnlyList<LearningDetail>? learnings = null, IReadOnlyDictionary<string, IReadOnlyList<StoredExtract>>? extracts = null) =>
        new(items ?? [], topics ?? [], entities ?? [], links ?? [], learnings ?? [], extracts ?? new Dictionary<string, IReadOnlyList<StoredExtract>>());

    public static VaultGraph Contract()
    {
        CaptureItem[] items =
        [
            Item(Reel, "Aiden Johnston on rules that Claude cannot skip", "2026-12-19T10:00:00.000Z",
                "Try the hook idea: https://example.com/hooks#stop-hook\n\nThen remove the rule from the instructions.",
                "A reel about an article on hooks in Claude Code.\n\nIt shows one rule that became a hook.",
                "instagram", "https://www.instagram.com/reel/EXAMPLE1/", ["ai-coding", "claude code"]),
            Item(Article, "Rethinking Claude Code best practices", "2026-12-19T09:00:00.000Z",
                summary: "The author moves rules from the instructions into hooks.", url: "https://example.com/rethinking-claude-code", tags: ["ai-coding"]),
        ];
        var links = new List<KnowledgeLink>
        {
            Link("mentions", Reel, Article),
            Link("item-topic", Reel, AgenticOs),
            Link("item-topic", Article, AgenticOs),
            Link("created-by", Reel, Aiden),
        };
        foreach (var entity in (string[])[ClaudeCode, ClaudeMd, NodeJs])
        {
            links.Add(Link("item-entity", Reel, entity));
            links.Add(Link("item-entity", Article, entity));
        }

        return Graph(
            items,
            [Topic(AgenticOs, "agentic-os", "How to set up the place that an agent works in.")],
            [
                Entity(Aiden, "person", "Aiden Johnston"),
                Entity(ClaudeCode, "project", "Claude Code", "https://github.com/anthropics/claude-code"),
                Entity(ClaudeMd, "concept", "CLAUDE.md"),
                Entity(NodeJs, "project", "Node.js"),
            ],
            links,
            [
                Learning(Rules, "Enforce hard rules with deterministic mechanisms", "A written instruction can be forgotten; a hook cannot.",
                    "Add a deny rule or a Stop hook that runs the check.",
                    [Source(Article, "If a rule must always hold, make it a hook.", original: true), Source(Reel)], real: 1),
            ],
            new Dictionary<string, IReadOnlyList<StoredExtract>>
            {
                [Article] =
                [
                    new StoredExtract("facts", 0, "3 of 10 rules became hooks", "The author counted them in one repository.",
                        "Three of the ten rules are hooks now.\nThe others stayed text.", 1),
                ],
            });
    }
}
