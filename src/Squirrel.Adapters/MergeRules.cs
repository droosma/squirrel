using Squirrel.Core;

namespace Squirrel.Adapters;

internal sealed record MergeTopicNode(string Id, string Name, DateTimeOffset CreatedAt);

internal sealed record MergeEntityNode(string Id, string Type, string NameKey, string? MergedInto);

/// <summary>A link of one of the two users, with its ends already on the topics and entities that stay.</summary>
internal sealed record MergeLink<TId>(TId Id, bool FromOther, string Kind, string FromId, string ToId, string Origin);

internal sealed record MergeResearch(string Id, string TopicId, string CreatedAt);

/// <summary>
/// What goes into what when the knowledge of one user ("from") comes to another ("into"), for both adapters
/// (docs/pipeline-contract.md "Merge two users").
/// </summary>
internal static class MergeRules
{
    /// <summary>Each topic of <paramref name="from"/> that has the name of one of <paramref name="into"/>, with the id of that one.</summary>
    public static Dictionary<string, string> Topics(IReadOnlyCollection<MergeTopicNode> from, IReadOnlyCollection<MergeTopicNode> into)
    {
        var targets = into.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var topic in from)
        {
            var key = KnowledgeModel.TopicKey(topic.Name);
            var target = targets.FirstOrDefault(t => KnowledgeModel.Key(t.Name) == KnowledgeModel.Key(topic.Name))
                ?? targets.FirstOrDefault(t => KnowledgeModel.TopicKey(t.Name) == key);
            if (target is not null)
            {
                map[topic.Id] = target.Id;
            }
        }

        return map;
    }

    /// <summary>The state, description, digest and tag of a topic that another one goes into.</summary>
    public static KnowledgeTopic Join(KnowledgeTopic into, KnowledgeTopic from) => into with
    {
        State = into.State == "proposed" ? from.State : into.State,
        Description = into.Description ?? from.Description,
        Digest = into.Digest ?? from.Digest,
        Tag = into.Tag ?? from.Tag,
        DigestLastItemId = null,
        BuiltFromItemCount = null,
    };

    /// <summary>
    /// <c>Targets</c> gives for each entity of <paramref name="from"/> that becomes one with an entity of <paramref name="into"/> the id
    /// that it goes into. That covers the whole merge chain of an entity with the same type and name. <c>Removed</c> are the ones with
    /// the same type and name: the key allows no second row. The others in <c>Targets</c> stay, merged into the target.
    /// </summary>
    public static (Dictionary<string, string> Targets, HashSet<string> Removed) Entities(
        IReadOnlyCollection<MergeEntityNode> from, IReadOnlyCollection<MergeEntityNode> into)
    {
        var mine = into.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var theirs = from.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var named = into.ToDictionary(e => (e.Type, e.NameKey));
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chain in from.GroupBy(e => End(e, theirs).Id, StringComparer.Ordinal))
        {
            var same = chain.Where(e => named.ContainsKey((e.Type, e.NameKey)))
                .OrderByDescending(e => e.Id == chain.Key).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
            if (same.Count == 0)
            {
                continue;
            }

            var target = End(named[(same[0].Type, same[0].NameKey)], mine).Id;
            foreach (var entity in chain)
            {
                targets[entity.Id] = target;
            }

            removed.UnionWith(same.Select(e => e.Id));
        }

        return (targets, removed);
    }

    private static MergeEntityNode End(MergeEntityNode entity, Dictionary<string, MergeEntityNode> all)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (entity.MergedInto is { } next && seen.Add(entity.Id) && all.TryGetValue(next, out var target))
        {
            entity = target;
        }

        return entity;
    }

    /// <summary>Where an end of a link of this kind goes: the topic or entity that stays.</summary>
    public static (string From, string To) Ends(string kind, string fromId, string toId,
        IReadOnlyDictionary<string, string> topics, IReadOnlyDictionary<string, string> entities)
    {
        var types = KnowledgeModel.LinkKinds[kind];
        string Move(string type, string id) =>
            (type == KnowledgeModel.Topic ? topics : type == KnowledgeModel.Entity ? entities : null)?.GetValueOrDefault(id) ?? id;
        return (Move(types.From, fromId), Move(types.To, toId));
    }

    /// <summary>The links to delete: of a thing to itself, and all but one of equal links, the owner's else that of "into".</summary>
    public static HashSet<TId> Dropped<TId>(IEnumerable<MergeLink<TId>> links)
    {
        var dropped = new HashSet<TId>();
        foreach (var equal in links.GroupBy(l => (l.Kind, l.FromId, l.ToId)))
        {
            var ordered = equal.OrderBy(l => l.Origin != "owner").ThenBy(l => l.FromOther).ToList();
            dropped.UnionWith((equal.Key.FromId == equal.Key.ToId ? ordered : ordered.Skip(1)).Select(l => l.Id));
        }

        return dropped;
    }

    /// <summary>Of the research that is not stopped on one topic, all but the newest.</summary>
    public static IEnumerable<string> Stopped(IEnumerable<MergeResearch> running) =>
        running.GroupBy(r => r.TopicId, StringComparer.Ordinal)
            .SelectMany(g => g.OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal).ThenByDescending(r => r.Id, StringComparer.Ordinal).Skip(1))
            .Select(r => r.Id);

    /// <summary>
    /// The rows of one list of <paramref name="from"/> as they go into the list of the same account of the user that stays, which
    /// holds <paramref name="staying"/>.
    /// </summary>
    public static List<WrittenVaultNote> Notes(ItemOwner from, IReadOnlyCollection<WrittenVaultNote> moving,
        IReadOnlyCollection<WrittenVaultNote> staying, IReadOnlyDictionary<string, string> topics, IReadOnlyDictionary<string, string> entities)
    {
        var nodes = staying.Select(n => n.Node).ToHashSet();
        var theirs = staying.Select(n => n.Name).ToHashSet(VaultNames.Comparer);
        var taken = new HashSet<string>(staying.Concat(moving).Select(n => n.Name), VaultNames.Comparer);
        var moved = new List<WrittenVaultNote>();
        foreach (var row in moving.OrderBy(n => n.State == VaultNoteStates.Gone)
            .ThenBy(n => n.Node.Type, StringComparer.Ordinal).ThenBy(n => n.Node.Id, StringComparer.Ordinal))
        {
            var map = row.Node.Type == VaultNodes.Topic ? topics : row.Node.Type == VaultNodes.Entity ? entities : null;
            var node = row.Node with { Id = map?.GetValueOrDefault(row.Node.Id) ?? row.Node.Id };
            if (!nodes.Add(node) && !nodes.Add(node = row.Node))
            {
                var own = $"{row.Node.Id}@{from.Provider}:{from.UserId}";
                node = row.Node with { Id = own };
                for (var number = 2; !nodes.Add(node); number++)
                {
                    node = row.Node with { Id = $"{own}:{number}" };
                }
            }

            // Format 0 makes the next run confirm the hashes under the joined ids; a note that was deleted is then not written.
            var next = row with { Node = node, LookedSinceGone = false, Format = 0 };
            if (theirs.Contains(row.Name))
            {
                next = next with { Name = VaultNames.Take(VaultNames.WithoutNumber(row.Name), taken), FileName = row.FileName ?? row.Name };
            }

            moved.Add(next);
        }

        return moved;
    }

    public static void RequireTwoUsers(ItemOwner from, ItemOwner into)
    {
        if (from == into)
        {
            throw new ArgumentException("A user cannot be merged into itself.", nameof(into));
        }
    }
}
