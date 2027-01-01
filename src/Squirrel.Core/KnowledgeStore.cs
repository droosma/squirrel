namespace Squirrel.Core;

/// <summary>The owner of knowledge rows: the host's <c>(provider, userId)</c> (CLAUDE.md). Every <see cref="IKnowledgeStore"/> operation is scoped to one.</summary>
public readonly record struct KnowledgeOwner(string Provider, string UserId)
{
    /// <summary>The owner of the knowledge of an item: the item's owner, else this instance owner (docs/pipeline-contract.md "Knowledge owner").</summary>
    public KnowledgeOwner For(CaptureItem item) => For(item.Owner);

    /// <summary>The owner of the knowledge of an item with this stored owner.</summary>
    public KnowledgeOwner For(ItemOwner? stored) => stored is { } owner ? new KnowledgeOwner(owner.Provider, owner.UserId) : this;

    /// <summary>Reads <c>provider:userId</c> (the user id is the text after the first colon). Null when either part is missing.</summary>
    public static KnowledgeOwner? Parse(string? setting) =>
        setting?.Split(':', 2, StringSplitOptions.TrimEntries) is [{ Length: > 0 } provider, { Length: > 0 } userId] ? new KnowledgeOwner(provider, userId) : null;
}

/// <summary>
/// The knowledge owner of the items without an owner, for a step or job of the worker: the instance owner at the time of each use,
/// which changes when its login goes to another user (capture contract v29, "The instance owner").
/// </summary>
public sealed class FallbackOwner(OwnerPolicy owners, IUserLogins? logins = null, TimeProvider? time = null)
{
    public KnowledgeOwner Current => owners.InstanceOwner is { } owner
        ? new KnowledgeOwner(owner.Provider, owner.UserId)
        : throw new InvalidOperationException("No instance owner is set.");

    /// <summary>
    /// The owner for the writes under the hold of an item with this owner. For an item without one it reads the instance owner again, so a
    /// merge right before the hold counts. Only then: a merge takes the lock of the users and waits for the hold of an item with an owner.
    /// </summary>
    public async Task<KnowledgeOwner> HeldAsync(ItemOwner? stored, CancellationToken cancellationToken)
    {
        if (stored is null && logins is not null)
        {
            using var timeout = new CancellationTokenSource(OwnerPolicy.FollowInterval, time ?? TimeProvider.System);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            await owners.FollowAsync(logins, linked.Token);
        }

        return Current.For(stored);
    }

    /// <summary>A fallback that never changes.</summary>
    public static implicit operator FallbackOwner(KnowledgeOwner owner) => new(new OwnerPolicy(new ItemOwner(owner.Provider, owner.UserId)));
}

/// <summary>The fixed vocabularies of the knowledge model (D80, docs/pipeline-contract.md "Knowledge store").</summary>
public static class KnowledgeModel
{
    public static readonly IReadOnlyList<string> TopicStates = ["proposed", "active", "archived"];
    public static readonly IReadOnlyList<string> TopicKinds = ["topic", "project"];
    public static readonly IReadOnlyList<string> EntityTypes = ["person", "organisation", "project", "concept", "book", "skill"];
    public static readonly IReadOnlyList<string> Origins = ["owner", "model", "tag"];

    public const string Item = "item";
    public const string Topic = "topic";
    public const string Entity = "entity";

    /// <summary>The link kind of an edge between two items (D135).</summary>
    public const string Mentions = "mentions";

    /// <summary>The link kind from an item to the entity that made it (D928).</summary>
    public const string CreatedBy = "created-by";

    /// <summary>Link kind to its (from, to) node types.</summary>
    public static readonly IReadOnlyDictionary<string, (string From, string To)> LinkKinds = new Dictionary<string, (string, string)>
    {
        ["item-topic"] = (Item, Topic),
        ["item-entity"] = (Item, Entity),
        ["entity-topic"] = (Entity, Topic),
        ["related"] = (Topic, Topic),
        ["part-of"] = (Topic, Topic),
        ["same-as"] = (Entity, Entity),
        [Mentions] = (Item, Item),
        [CreatedBy] = (Item, Entity),
    };

    /// <summary>The longest path <see cref="IKnowledgeStore.NeighboursAsync"/> follows.</summary>
    public const int MaxDepth = 2;

    /// <summary>The key of a name for matching: lower case, trimmed.</summary>
    public static string Key(string name) => name.Trim().ToLowerInvariant();

    public static void Require(IReadOnlyList<string> allowed, string value, string what)
    {
        if (!allowed.Contains(value))
        {
            throw new ArgumentException($"{what} '{value}' is not one of: {string.Join(", ", allowed)}.", what);
        }
    }

    /// <summary>The key by which two users have the same topic: case, hyphen, space and a final plural <c>s</c> do not count.</summary>
    public static string TopicKey(string name) => TagRules.VariantKey(Key(name).Replace(" ", ""));

    public static string RequireName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A name is required.", nameof(name));
        }

        return name.Trim();
    }
}

/// <summary>A topic. <c>Tag</c> is the tag it was migrated from, if any.</summary>
/// <remarks>The last three fields describe the digest build (D93): the number of items it covers, how many builds there were, and the last item folded in. All null before the first build.</remarks>
public sealed record KnowledgeTopic(string Id, string Name, string Kind, string State, string? Description, string? Digest, string? Tag, string CreatedAt, string UpdatedAt,
    int? BuiltFromItemCount = null, int? DigestVersion = null, string? DigestLastItemId = null);

/// <summary>The status of a digest run (D93).</summary>
public static class DigestRunStatus
{
    public const string Requested = "requested";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> Finished = [Done, Failed];
}

/// <summary>One press of the digest button. The counts are set by <see cref="IKnowledgeStore.FinishDigestRunAsync"/>.</summary>
public sealed record DigestRun(string Id, string Status, string RequestedAt, string? StartedAt, string? FinishedAt, int TopicsUpdated, int ItemsFolded, int Skipped);

/// <summary>A topic and the number of items linked to it (<c>item-topic</c> links).</summary>
public sealed record KnowledgeTopicSummary(KnowledgeTopic Topic, int ItemCount);

/// <summary>A topic that holds an item (capture contract v43).</summary>
public sealed record ItemTopic(string Id, string Name);

/// <summary>An entity. Entities that were merged are never returned: the target is. <c>Url</c>, <c>Status</c> (<see cref="EntityStatus"/>) and <c>CheckedAt</c> are set by the confirm step (D92).</summary>
public sealed record KnowledgeEntity(string Id, string Type, string Name, IReadOnlyList<string> Aliases, string? Url = null, string? Status = null, string? CheckedAt = null);

/// <summary>The status of an entity after the confirm step (D92).</summary>
public static class EntityStatus
{
    public const string Confirmed = "confirmed";
    public const string Unconfirmed = "unconfirmed";
    public const string Unverified = "unverified";

    public static readonly IReadOnlyList<string> All = [Confirmed, Unconfirmed, Unverified];
}

/// <summary>One part of the items of a topic, the one that joined last first. <c>Total</c> counts all items of the topic.</summary>
public sealed record TopicItemPage(IReadOnlyList<CaptureItem> Items, string? ContinuationToken, int Total);

/// <summary>A typed edge between two nodes. <c>SourceItemId</c> is the item that is the evidence, null for an owner action.</summary>
public sealed record KnowledgeLink(string Kind, string FromId, string ToId, string Origin, string? SourceItemId = null, double? Confidence = null);

/// <summary>A <c>mentions</c> edge between two items (D135).</summary>
public sealed record ItemEdge(string FromId, string ToId, DateTimeOffset CreatedAt);

/// <summary>Who made an item, and other items by the same creator (capture contract "Item fields (v23)").</summary>
public sealed record ItemCreator(string Name, IReadOnlyList<CreatorItem> Items)
{
    public const int MaxItems = 10;
}

public sealed record CreatorItem(string Id, string? Title, string Url, string SourceType, string Creator, string CapturedAt);

/// <summary>A node reached by <see cref="IKnowledgeStore.NeighboursAsync"/>, with the number of links from the start.</summary>
public sealed record KnowledgeNeighbour(string Type, string Id, int Depth);

/// <summary>One statement from one item, with an optional quote and subject entity.</summary>
public sealed record KnowledgeClaim(string Id, string ItemId, string Text, string? Quote, string? SubjectEntityId);

/// <summary>A hold on an item. <see cref="Owner"/> is the stored owner of the item under the hold: a merge of users can have changed it.</summary>
public interface IItemHold : IAsyncDisposable
{
    ItemOwner? Owner { get; }
}

/// <summary>
/// Outbound port: topics, entities, claims and links (D80, D81, docs/pipeline-contract.md "Knowledge store"). Every operation is scoped to the owner.
/// Self-hosted targets only (D47): the Azure target has none. Invalid states, types and kinds throw <see cref="ArgumentException"/>.
/// </summary>
public interface IKnowledgeStore
{
    /// <summary>
    /// Holds the item so that <see cref="IUserDataStore.DeleteAllAsync"/> and <see cref="IUserDataStore.MergeAsync"/> of its owner
    /// wait until the hold is disposed (D116).
    /// Null when the item is gone. Hold it around writes that hang on no item (topics, entities). Do not take a second hold inside one.
    /// </summary>
    Task<IItemHold?> HoldItemAsync(string itemId, CancellationToken cancellationToken);

    /// <summary>Creates a topic, state <c>proposed</c> unless given. Null when the owner has a topic with this name (case-insensitive).</summary>
    Task<KnowledgeTopic?> CreateTopicAsync(KnowledgeOwner owner, string name, string kind, string state, string? description, string? tag, CancellationToken cancellationToken);

    /// <summary>Changes the state of a topic. False when the owner has no such topic.</summary>
    Task<bool> SetTopicStateAsync(KnowledgeOwner owner, string topicId, string state, CancellationToken cancellationToken);

    /// <summary>The owner's topics by name, with item counts. Null state means all states.</summary>
    Task<IReadOnlyList<KnowledgeTopicSummary>> ListTopicsAsync(KnowledgeOwner owner, string? state, CancellationToken cancellationToken);

    /// <summary>The <c>capturedAt</c> of the newest item of each of the owner's topics that has an item, by topic id.</summary>
    Task<IReadOnlyDictionary<string, string>> ListLastCapturedAtAsync(KnowledgeOwner owner, CancellationToken cancellationToken);

    /// <summary>The owner's topics that hold the item (<c>item-topic</c>), in all states, in the order of <see cref="ListTopicsAsync"/>.</summary>
    Task<IReadOnlyList<ItemTopic>> ListTopicsOfItemAsync(KnowledgeOwner owner, string itemId, CancellationToken cancellationToken);

    Task<KnowledgeTopic?> GetTopicAsync(KnowledgeOwner owner, string topicId, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the digest of a topic and records the build: the last item folded in, the number of items the digest covers, and digest_version + 1.
    /// False when the owner has no such topic.
    /// </summary>
    Task<bool> SetDigestAsync(KnowledgeOwner owner, string topicId, string digest, string? lastItemId, int? builtFromItemCount, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="SetDigestAsync(KnowledgeOwner, string, string, string?, int?, CancellationToken)"/> for a digest run: false, with no
    /// change, when the run is not <c>running</c>. The check and the write are one step.
    /// </summary>
    Task<bool> SetDigestAsync(KnowledgeOwner owner, string topicId, string digest, string? lastItemId, int? builtFromItemCount, string runId, CancellationToken cancellationToken);

    /// <summary>The owner's run in status requested or running (<c>Created</c> false), else a new run in status requested (<c>Created</c> true) (D93).</summary>
    Task<(DigestRun Run, bool Created)> RequestDigestRunAsync(KnowledgeOwner owner, CancellationToken cancellationToken);

    Task<DigestRun?> GetDigestRunAsync(KnowledgeOwner owner, string runId, CancellationToken cancellationToken);

    /// <summary>The owner's newest run by request time, or null when there is none. The PWA reads it for the busy state.</summary>
    Task<DigestRun?> GetLatestDigestRunAsync(KnowledgeOwner owner, CancellationToken cancellationToken);

    /// <summary>The owner of the run, null for an unknown id. Unscoped: the digest job gets only the run id.</summary>
    Task<KnowledgeOwner?> GetDigestRunOwnerAsync(string runId, CancellationToken cancellationToken);

    /// <summary>Sets the run to running (started_at is set once). False when the owner has no such run or it is finished.</summary>
    Task<bool> StartDigestRunAsync(KnowledgeOwner owner, string runId, CancellationToken cancellationToken);

    /// <summary>Sets the status (<see cref="DigestRunStatus.Done"/> or <see cref="DigestRunStatus.Failed"/>), the counts and finished_at. False when the owner has no such run or it is finished.</summary>
    Task<bool> FinishDigestRunAsync(KnowledgeOwner owner, string runId, string status, int topicsUpdated, int itemsFolded, int skipped, CancellationToken cancellationToken);

    /// <summary>The items linked to the topic (<c>item-topic</c>) after the item <paramref name="afterItemId"/>, in the order they joined the topic. All of them when it is null or no longer linked.</summary>
    Task<IReadOnlyList<CaptureItem>> ListItemsAfterAsync(KnowledgeOwner owner, string topicId, string? afterItemId, CancellationToken cancellationToken);

    /// <summary>The ids of the items linked to the topic, in the order they joined the topic.</summary>
    Task<IReadOnlyList<string>> ListTopicItemIdsAsync(KnowledgeOwner owner, string topicId, CancellationToken cancellationToken);

    /// <summary>
    /// At most <paramref name="limit"/> items of the topic, the one that joined last first, after the part that gave <paramref name="continuationToken"/>.
    /// Throws <see cref="InvalidContinuationTokenException"/> when the store cannot read the continuation token.
    /// </summary>
    Task<TopicItemPage> ListTopicItemsAsync(KnowledgeOwner owner, string topicId, string? continuationToken, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="ListTopicItemsAsync"/> for the items of the topic that a link ties to this entity; <c>Total</c> counts those.
    /// The id is that of a merge target: this does not follow a merge.
    /// </summary>
    Task<TopicItemPage> ListEntityTopicItemsAsync(KnowledgeOwner owner, string topicId, string entityId, string? continuationToken, int limit, CancellationToken cancellationToken);

    /// <summary>The items of the scope with a summary and no <c>item-topic</c> link of the scope's owner.</summary>
    Task<int> CountItemsWithoutTopicAsync(OwnerScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// Finds the entity of this type by name or alias (case-insensitive) or creates it, and adds the aliases it lacks. A merged entity resolves to its target.
    /// </summary>
    Task<KnowledgeEntity> UpsertEntityAsync(KnowledgeOwner owner, string type, string name, IReadOnlyCollection<string> aliases, CancellationToken cancellationToken);

    /// <summary>Sets <c>url</c>, <c>status</c> and <c>checked_at</c> (now) of the entity or its merge target (D92). False when the owner has no such entity.</summary>
    Task<bool> SetEntityCheckAsync(KnowledgeOwner owner, string entityId, string? url, string status, CancellationToken cancellationToken);

    /// <summary>The entity, or its merge target. Null when the owner has no such entity.</summary>
    Task<KnowledgeEntity?> GetEntityAsync(KnowledgeOwner owner, string entityId, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GetEntityAsync"/> for each of the ids, by the id asked for. An id that the owner has no entity for is not in the result.
    /// The number of questions to the database grows with each 1,000 ids and each step of a merge chain, not with each id.
    /// </summary>
    Task<IReadOnlyDictionary<string, KnowledgeEntity>> GetEntitiesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken);

    /// <summary>
    /// Merges <paramref name="fromId"/> into <paramref name="intoId"/> (both resolved first): names become aliases, links move to the target. Nothing is deleted (the old id keeps resolving).
    /// False when either entity is unknown, the types differ or both are the same entity.
    /// </summary>
    Task<bool> MergeEntityAsync(KnowledgeOwner owner, string fromId, string intoId, CancellationToken cancellationToken);

    /// <summary>
    /// Entities whose name or an alias starts with the text (case-insensitive prefix match; no trigram: pg_trgm is not installed, D81), by name, at most <paramref name="limit"/>.
    /// </summary>
    Task<IReadOnlyList<KnowledgeEntity>> FindEntityCandidatesAsync(KnowledgeOwner owner, string text, int limit, CancellationToken cancellationToken);

    /// <summary>Adds a link. False when the same link (kind, from, to) exists or a node or the source item is unknown. Entity ends resolve to merge targets.
    /// A <c>mentions</c> edge has its <c>from</c> item as source item; false for an item itself or an item of another owner.</summary>
    Task<bool> AddLinkAsync(KnowledgeOwner owner, KnowledgeLink link, CancellationToken cancellationToken);

    /// <summary>Removes the owner's links of this kind from the node to any node except <paramref name="keepToId"/>.</summary>
    Task RemoveLinksAsync(KnowledgeOwner owner, string kind, string fromId, string keepToId, CancellationToken cancellationToken);

    /// <summary>The <c>mentions</c> edges from or to any of the items, oldest first. An edge with an end that does not exist is not returned.</summary>
    Task<IReadOnlyList<ItemEdge>> ListItemEdgesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken);

    /// <summary>The creator name of each of the items that has a <c>created-by</c> link, by item id (D928).</summary>
    Task<IReadOnlyDictionary<string, string>> ListCreatorNamesAsync(KnowledgeOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken);

    /// <summary>
    /// The entity of the item's <c>created-by</c> link, with at most <see cref="ItemCreator.MaxItems"/> other items in <paramref name="scope"/>
    /// with the same creator, newest first by <c>capturedAt</c>, then by id. Null when the item has no creator.
    /// </summary>
    Task<ItemCreator?> GetCreatorAsync(OwnerScope scope, string itemId, CancellationToken cancellationToken);

    /// <summary>The nodes within <paramref name="depth"/> (1 or 2) links of the node, following links in both directions, nearest first. The node itself is not returned.</summary>
    Task<IReadOnlyList<KnowledgeNeighbour>> NeighboursAsync(KnowledgeOwner owner, string nodeType, string nodeId, int depth, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="NeighboursAsync"/> with depth 1 for each of the nodes of one type, by the id asked for. Each id has an entry, also with no neighbours.
    /// The number of questions to the database grows with each 1,000 ids, not with each id.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<KnowledgeNeighbour>>> NeighboursOfAsync(KnowledgeOwner owner, string nodeType, IReadOnlyCollection<string> nodeIds, CancellationToken cancellationToken);

    Task<KnowledgeGraph> ReadGraphAsync(KnowledgeOwner owner, CancellationToken cancellationToken);

    /// <summary>Adds a claim. Null when the item is unknown or the subject entity is not the owner's.</summary>
    Task<KnowledgeClaim?> AddClaimAsync(KnowledgeOwner owner, string itemId, string text, string? quote, string? subjectEntityId, CancellationToken cancellationToken);

    /// <summary>The claims of an item, oldest first.</summary>
    Task<IReadOnlyList<KnowledgeClaim>> ListClaimsAsync(KnowledgeOwner owner, string itemId, CancellationToken cancellationToken);

    /// <summary>
    /// Moves every claim and link of an item whose stored owner differs from the row's owner into the item owner's graph
    /// (docs/pipeline-contract.md "Knowledge owner"). Unscoped and idempotent. Items without an owner are left.
    /// </summary>
    Task MoveToItemOwnersAsync(CancellationToken cancellationToken);
}
