using System.Text;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

public sealed record TopicListItem(string Id, string Name, string Kind, string State, int ItemCount, string? LastItemAt, string? DigestPreview, string? ResearchId, string? StoppedResearchId);

public sealed record TopicRunView(string Id, string Status);

public sealed record TopicListView(IReadOnlyList<TopicListItem> Topics, TopicRunView? DigestRun);

public sealed record TopicItemRef(string Id, string Title, string Url, string CapturedAt);

public sealed record TopicEntityView(string Id, string Name, string? Url, string? Status, IReadOnlyList<string> ItemIds);

public sealed record TopicDetail(string Id, string Name, string Kind, string State, string? Description, string? Digest, IReadOnlyList<TopicItemRef> Items,
    IReadOnlyDictionary<string, IReadOnlyList<TopicEntityView>> Entities, string? ResearchId, string? StoppedResearchId);

/// <summary>An entity of an answer in parts (contract v44): at most <see cref="TopicEndpoints.MaxItemIds"/> of the ids, and the number of all of them.</summary>
public sealed record TopicEntityPartView(string Id, string Name, string? Url, string? Status, IReadOnlyList<string> ItemIds, int ItemCount);

/// <summary>GET /api/topics/{id} with <c>limit</c> (contract v44).</summary>
public sealed record TopicPartDetail(string Id, string Name, string Kind, string State, string? Description, string? Digest, IReadOnlyList<TopicItemRef> Items,
    int ItemCount, string? ContinuationToken, IReadOnlyDictionary<string, IReadOnlyList<TopicEntityPartView>> Entities, IReadOnlyDictionary<string, int> EntityCounts,
    string? ResearchId, string? StoppedResearchId);

/// <summary>GET /api/topics/{id}/entities (contract v44).</summary>
public sealed record TopicEntitiesPart(IReadOnlyList<TopicEntityPartView> Entities, int EntityCount, string? ContinuationToken);

/// <summary>GET /api/topics/{id}/entities/{entityId}/items (contract v45).</summary>
public sealed record TopicEntityItemsPart(IReadOnlyList<TopicItemRef> Items, int ItemCount, string? ContinuationToken);

/// <summary>GET /api/topics and the routes below one topic (docs/capture-contract.md, v7, v18, v44 and v45). Read only, scoped to the caller. Self-hosted host only (D47).</summary>
public sealed class TopicEndpoints(IKnowledgeStore knowledge, IAccessPolicy policy, ILogger<TopicEndpoints> logger, IResearchStore? research = null)
{
    public const int PreviewLength = 200;
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int TopEntities = 20;
    public const int MaxItemIds = 20;
    public const int DefaultEntityItems = 20;

    /// <summary>With more entities than this divided by <see cref="MaxItemIds"/> in one answer, each one gets fewer ids.</summary>
    private const int ItemIdsPerAnswer = 1000;

    public async Task<EndpointResult> ListAsync(CallerIdentity? caller, string? state, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        if (state is not null && !KnowledgeModel.TopicStates.Contains(state))
        {
            return new EndpointResult(400, new ErrorResponse("invalid-state", "state must be proposed, active or archived."));
        }

        var owner = new KnowledgeOwner(caller!.Provider, caller.UserId);
        var topics = new List<TopicListItem>();
        var researches = await ResearchByTopicAsync(owner, cancellationToken);
        var newest = await knowledge.ListLastCapturedAtAsync(owner, cancellationToken);
        foreach (var summary in await knowledge.ListTopicsAsync(owner, state, cancellationToken))
        {
            var last = newest.GetValueOrDefault(summary.Topic.Id);
            var digest = summary.Topic.Digest;
            var (running, stopped) = ResearchIds(researches, summary.Topic.Id);
            topics.Add(new TopicListItem(summary.Topic.Id, summary.Topic.Name, summary.Topic.Kind, summary.Topic.State, summary.ItemCount, last,
                digest is null ? null : digest.Length <= PreviewLength ? digest : digest[..PreviewLength], running, stopped));
        }

        var run = await knowledge.GetLatestDigestRunAsync(owner, cancellationToken);
        return new EndpointResult(200, new TopicListView(topics, run is null ? null : new TopicRunView(run.Id, run.Status)));
    }

    public async Task<EndpointResult> GetAsync(CallerIdentity? caller, string id, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        var owner = new KnowledgeOwner(caller!.Provider, caller.UserId);
        if (await knowledge.GetTopicAsync(owner, id, cancellationToken) is not { } topic)
        {
            return NotFound(id);
        }

        var items = await knowledge.ListItemsAfterAsync(owner, id, null, cancellationToken);
        var entities = new SortedDictionary<string, IReadOnlyList<TopicEntityView>>(StringComparer.Ordinal);
        foreach (var (entity, itemIds) in await EntitiesAsync(owner, id, [.. items.Select(i => i.Id)], cancellationToken))
        {
            var view = new TopicEntityView(entity.Id, entity.Name, entity.Url, entity.Status, itemIds);
            entities[entity.Type] = [.. entities.GetValueOrDefault(entity.Type) ?? [], view];
        }

        var (researchId, stoppedResearchId) = ResearchIds(await ResearchByTopicAsync(owner, cancellationToken), id);
        return new EndpointResult(200, new TopicDetail(topic.Id, topic.Name, topic.Kind, topic.State, topic.Description, topic.Digest,
            [.. items.Select(Ref)], entities, researchId, stoppedResearchId));
    }

    /// <summary>GET /api/topics/{id} with its query string: in parts with <c>limit</c>, else whole (contract v44).</summary>
    public async Task<EndpointResult> GetAsync(CallerIdentity? caller, string id, Func<string, IReadOnlyList<string>> values, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        var token = First(values, "continuationToken");
        if (First(values, "limit") is null)
        {
            return token is null
                ? await GetAsync(caller, id, cancellationToken)
                : new EndpointResult(400, new ErrorResponse("invalid-limit", "continuationToken needs limit."));
        }

        if (PageSize.Parse(values, DefaultLimit, MaxLimit, out var error, "limit", "invalid-limit") is not { } limit)
        {
            return new EndpointResult(400, error);
        }

        var owner = new KnowledgeOwner(caller!.Provider, caller.UserId);
        if (await knowledge.GetTopicAsync(owner, id, cancellationToken) is not { } topic)
        {
            return NotFound(id);
        }

        TopicItemPage page;
        try
        {
            page = await knowledge.ListTopicItemsAsync(owner, id, token, limit, cancellationToken);
        }
        catch (InvalidContinuationTokenException)
        {
            return InvalidToken();
        }

        var joined = new Dictionary<string, int>();
        var shown = new SortedDictionary<string, List<(KnowledgeEntity Entity, IReadOnlyList<string> ItemIds)>>(StringComparer.Ordinal);
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        // A topic that fits in the first part keeps all entities and ids, as without limit.
        var whole = token is null && page.ContinuationToken is null;
        if (token is null)
        {
            var itemIds = await knowledge.ListTopicItemIdsAsync(owner, id, cancellationToken);
            joined = Positions(itemIds);
            foreach (var type in (await EntitiesAsync(owner, id, itemIds, cancellationToken)).GroupBy(e => e.Entity.Type))
            {
                var all = type.ToList();
                counts[type.Key] = all.Count;
                shown[type.Key] = whole || all.Count <= TopEntities
                    ? all
                    : [.. all.OrderByDescending(e => e.ItemIds.Count).ThenBy(e => KnowledgeModel.Key(e.Entity.Name), StringComparer.Ordinal).ThenBy(e => e.Entity.Id, StringComparer.Ordinal).Take(TopEntities)];
            }
        }

        var ids = whole ? int.MaxValue : IdsEach(shown.Values.Sum(v => v.Count));
        var views = shown.ToDictionary(t => t.Key, t => (IReadOnlyList<TopicEntityPartView>)[.. t.Value.Select(e => View(e.Entity, e.ItemIds, ids, joined))]);
        var (researchId, stoppedResearchId) = ResearchIds(await ResearchByTopicAsync(owner, cancellationToken), id);
        return new EndpointResult(200, new TopicPartDetail(topic.Id, topic.Name, topic.Kind, topic.State, topic.Description, topic.Digest,
            [.. page.Items.Select(Ref)], page.Total, page.ContinuationToken, views, counts, researchId, stoppedResearchId));
    }

    /// <summary>GET /api/topics/{id}/entities: the entities of one type in parts, by name, then id (contract v44).</summary>
    public async Task<EndpointResult> EntitiesAsync(CallerIdentity? caller, string id, Func<string, IReadOnlyList<string>> values, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        if (First(values, "type") is not { } type || !KnowledgeModel.EntityTypes.Contains(type))
        {
            return new EndpointResult(400, new ErrorResponse("invalid-type", $"type must be one of: {string.Join(", ", KnowledgeModel.EntityTypes)}."));
        }

        if (PageSize.Parse(values, DefaultLimit, MaxLimit, out var error, "limit", "invalid-limit") is not { } limit)
        {
            return new EndpointResult(400, error);
        }

        (string Name, string Id)? after = null;
        if (First(values, "continuationToken") is { } token)
        {
            after = DecodeEntityToken(token);
            if (after is null)
            {
                return InvalidToken();
            }
        }

        var owner = new KnowledgeOwner(caller!.Provider, caller.UserId);
        if (await knowledge.GetTopicAsync(owner, id, cancellationToken) is null)
        {
            return NotFound(id);
        }

        var itemIds = await knowledge.ListTopicItemIdsAsync(owner, id, cancellationToken);
        var all = (await EntitiesAsync(owner, id, itemIds, cancellationToken)).Where(e => e.Entity.Type == type)
            .Select(e => (Name: KnowledgeModel.Key(e.Entity.Name), e.Entity, e.ItemIds))
            .OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Entity.Id, StringComparer.Ordinal).ToList();
        var rest = after is { } last
            ? all.Where(e => string.CompareOrdinal(e.Name, last.Name) is var order && (order > 0 || (order == 0 && string.CompareOrdinal(e.Entity.Id, last.Id) > 0))).ToList()
            : all;
        var part = rest.Take(limit).ToList();
        var joined = Positions(itemIds);
        var ids = IdsEach(part.Count);
        var next = rest.Count > limit ? EncodeEntityToken(part[^1].Name, part[^1].Entity.Id) : null;
        return new EndpointResult(200, new TopicEntitiesPart([.. part.Select(e => View(e.Entity, e.ItemIds, ids, joined))], all.Count, next));
    }

    /// <summary>GET /api/topics/{id}/entities/{entityId}/items: the items of the topic that name the entity, in parts (contract v45).</summary>
    public async Task<EndpointResult> EntityItemsAsync(CallerIdentity? caller, string id, string entityId, Func<string, IReadOnlyList<string>> values, CancellationToken cancellationToken)
    {
        if (policy.Deny(caller, logger) is { } denied)
        {
            return denied;
        }

        if (PageSize.Parse(values, DefaultEntityItems, MaxLimit, out var error, "limit", "invalid-limit") is not { } limit)
        {
            return new EndpointResult(400, error);
        }

        var owner = new KnowledgeOwner(caller!.Provider, caller.UserId);
        if (await knowledge.GetTopicAsync(owner, id, cancellationToken) is null)
        {
            return NotFound(id);
        }

        if (await knowledge.GetEntityAsync(owner, entityId, cancellationToken) is not { } entity)
        {
            return new EndpointResult(404, new ErrorResponse("not-found", $"No entity with id '{entityId}'."));
        }

        try
        {
            var page = await knowledge.ListEntityTopicItemsAsync(owner, id, entity.Id, First(values, "continuationToken"), limit, cancellationToken);
            return new EndpointResult(200, new TopicEntityItemsPart([.. page.Items.Select(Ref)], page.Total, page.ContinuationToken));
        }
        catch (InvalidContinuationTokenException)
        {
            return InvalidToken();
        }
    }

    /// <summary>
    /// The entities linked to the topic (a project named in a note) and those named by the topic's items (the repo or book of a reel), each with
    /// the ids of the items of the topic that name it: the repo of two items is one entry with both ids.
    /// </summary>
    private async Task<IReadOnlyList<(KnowledgeEntity Entity, IReadOnlyList<string> ItemIds)>> EntitiesAsync(
        KnowledgeOwner owner, string topicId, IReadOnlyList<string> itemIds, CancellationToken cancellationToken)
    {
        var inTopic = itemIds.ToHashSet();
        var ofTopic = await knowledge.NeighboursOfAsync(owner, KnowledgeModel.Topic, [topicId], cancellationToken);
        var ofItems = await knowledge.NeighboursOfAsync(owner, KnowledgeModel.Item, itemIds, cancellationToken);
        var candidates = ofTopic[topicId].Concat(itemIds.SelectMany(i => ofItems[i])).Where(n => n.Type == KnowledgeModel.Entity).Select(n => n.Id).ToList();
        var found = await knowledge.GetEntitiesAsync(owner, candidates, cancellationToken);
        var named = candidates.Where(found.ContainsKey).Select(c => found[c]).DistinctBy(e => e.Id).ToList();
        var ofEntities = await knowledge.NeighboursOfAsync(owner, KnowledgeModel.Entity, [.. named.Select(e => e.Id)], cancellationToken);
        return [.. named.Select(e => (e, (IReadOnlyList<string>)ofEntities[e.Id].Where(n => n.Type == KnowledgeModel.Item && inTopic.Contains(n.Id)).Select(n => n.Id).ToList()))];
    }

    /// <summary>The most ids of each of this number of entities in one answer.</summary>
    private static int IdsEach(int entities) => Math.Clamp(ItemIdsPerAnswer / Math.Max(1, entities), 1, MaxItemIds);

    private static Dictionary<string, int> Positions(IReadOnlyList<string> itemIds) => itemIds.Select((id, at) => (id, at)).ToDictionary(x => x.id, x => x.at);

    /// <summary>When not all ids fit, the entity gets the ones that joined the topic last, last first.</summary>
    private static TopicEntityPartView View(KnowledgeEntity entity, IReadOnlyList<string> itemIds, int max, IReadOnlyDictionary<string, int> joined) =>
        new(entity.Id, entity.Name, entity.Url, entity.Status,
            itemIds.Count <= max ? itemIds : [.. itemIds.OrderByDescending(i => joined[i]).Take(max)], itemIds.Count);

    private static string EncodeEntityToken(string name, string id) => Convert.ToBase64String(Encoding.UTF8.GetBytes(id + "\n" + name));

    private static (string Name, string Id)? DecodeEntityToken(string token)
    {
        var bytes = new byte[token.Length];
        return Convert.TryFromBase64String(token, bytes, out var length) && Encoding.UTF8.GetString(bytes, 0, length).Split('\n', 2) is [var id, var name]
            ? (name, id)
            : null;
    }

    private static string? First(Func<string, IReadOnlyList<string>> values, string name) => values(name).FirstOrDefault() is { Length: > 0 } value ? value : null;

    private static TopicItemRef Ref(CaptureItem i) => new(i.Id, i.DisplayTitle ?? i.Title ?? i.Url, i.Url, i.CapturedAt);

    private static EndpointResult NotFound(string id) => new(404, new ErrorResponse("not-found", $"No topic with id '{id}'."));

    private static EndpointResult InvalidToken() => new(400, new ErrorResponse("invalid-continuation-token", "continuationToken must be a value from an earlier response."));

    /// <summary>The research of each topic. Empty on a store with no research.</summary>
    private async Task<ILookup<string, Research>> ResearchByTopicAsync(KnowledgeOwner owner, CancellationToken cancellationToken) =>
        (research is null ? [] : await research.ListAsync(owner, cancellationToken)).ToLookup(r => r.TopicId);

    /// <summary>The <c>researchId</c> and <c>stoppedResearchId</c> of a topic (contract v18).</summary>
    private static (string? Running, string? Stopped) ResearchIds(ILookup<string, Research> researches, string topicId)
    {
        var running = researches[topicId].FirstOrDefault(r => !r.Stopped)?.Id;
        return (running, running is null ? researches[topicId].FirstOrDefault()?.Id : null);
    }
}
