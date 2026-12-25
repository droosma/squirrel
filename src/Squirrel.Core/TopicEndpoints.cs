using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

public sealed record TopicListItem(string Id, string Name, string Kind, string State, int ItemCount, string? LastItemAt, string? DigestPreview, string? ResearchId, string? StoppedResearchId);

public sealed record TopicRunView(string Id, string Status);

public sealed record TopicListView(IReadOnlyList<TopicListItem> Topics, TopicRunView? DigestRun);

public sealed record TopicItemRef(string Id, string Title, string Url, string CapturedAt);

public sealed record TopicEntityView(string Id, string Name, string? Url, string? Status, IReadOnlyList<string> ItemIds);

public sealed record TopicDetail(string Id, string Name, string Kind, string State, string? Description, string? Digest, IReadOnlyList<TopicItemRef> Items,
    IReadOnlyDictionary<string, IReadOnlyList<TopicEntityView>> Entities, string? ResearchId, string? StoppedResearchId);

/// <summary>GET /api/topics and GET /api/topics/{id} (docs/capture-contract.md, v7 and v18). Read only, scoped to the caller. Self-hosted host only (D47).</summary>
public sealed class TopicEndpoints(IKnowledgeStore knowledge, IAccessPolicy policy, ILogger<TopicEndpoints> logger, IResearchStore? research = null)
{
    public const int PreviewLength = 200;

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
        foreach (var summary in await knowledge.ListTopicsAsync(owner, state, cancellationToken))
        {
            // shortcut: one query per topic for the last item date, fine at one owner's scale, upgrade with a store count query.
            var last = (await knowledge.ListItemsAfterAsync(owner, summary.Topic.Id, null, cancellationToken)).Select(i => i.CapturedAt).DefaultIfEmpty().Max(StringComparer.Ordinal);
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
            return new EndpointResult(404, new ErrorResponse("not-found", $"No topic with id '{id}'."));
        }

        var items = await knowledge.ListItemsAfterAsync(owner, id, null, cancellationToken);
        var inTopic = items.Select(i => i.Id).ToHashSet();
        var entities = new SortedDictionary<string, IReadOnlyList<TopicEntityView>>(StringComparer.Ordinal);
        var seen = new HashSet<string>();
        // Entities linked to the topic (a project named in a note) and entities named by the topic's items (the repo or book of a reel).
        var candidates = (await knowledge.NeighboursAsync(owner, KnowledgeModel.Topic, id, 1, cancellationToken)).Where(n => n.Type == KnowledgeModel.Entity).ToList();
        foreach (var item in items)
        {
            candidates.AddRange((await knowledge.NeighboursAsync(owner, KnowledgeModel.Item, item.Id, 1, cancellationToken)).Where(n => n.Type == KnowledgeModel.Entity));
        }

        foreach (var node in candidates)
        {
            if (await knowledge.GetEntityAsync(owner, node.Id, cancellationToken) is not { } entity || !seen.Add(entity.Id))
            {
                continue;
            }

            // The items of this topic that name the entity: the repo of two items is one entry with both ids.
            var itemIds = (await knowledge.NeighboursAsync(owner, KnowledgeModel.Entity, entity.Id, 1, cancellationToken))
                .Where(n => n.Type == KnowledgeModel.Item && inTopic.Contains(n.Id)).Select(n => n.Id).ToList();
            var view = new TopicEntityView(entity.Id, entity.Name, entity.Url, entity.Status, itemIds);
            entities[entity.Type] = [.. entities.GetValueOrDefault(entity.Type) ?? [], view];
        }

        var (researchId, stoppedResearchId) = ResearchIds(await ResearchByTopicAsync(owner, cancellationToken), id);
        return new EndpointResult(200, new TopicDetail(topic.Id, topic.Name, topic.Kind, topic.State, topic.Description, topic.Digest,
            [.. items.Select(i => new TopicItemRef(i.Id, i.DisplayTitle ?? i.Title ?? i.Url, i.Url, i.CapturedAt))], entities, researchId, stoppedResearchId));
    }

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
