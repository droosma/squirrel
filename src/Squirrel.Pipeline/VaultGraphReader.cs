using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed record UserGraph(VaultGraph Graph, IReadOnlyDictionary<string, CaptureListItem> Items);

public sealed class VaultGraphReader(ICaptureStore captures, IKnowledgeStore knowledge, ILearningStore learnings, IExtractStore extracts,
    ExtractKinds kinds, OwnerPolicy policy)
{
    public async Task<UserGraph> ReadAsync(ItemOwner owner, CancellationToken ct)
    {
        var graphOwner = new KnowledgeOwner(owner.Provider, owner.UserId);
        var scope = new OwnerScope(owner, policy.InstanceOwner == owner);
        var items = new Dictionary<string, CaptureListItem>();
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
        do
        {
            var page = await captures.ListAsync(scope, query, ct);
            foreach (var item in page.Items)
            {
                items[item.Id] = item;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);

        var details = new List<LearningDetail>();
        var wanted = new LearningQuery(LearningSorts.Newest, false, null, null);
        do
        {
            var page = await learnings.ListAsync(graphOwner, wanted, ct);
            foreach (var learning in page.Learnings)
            {
                if (await learnings.GetAsync(graphOwner, learning.Id, ct) is { } detail)
                {
                    details.Add(detail);
                }
            }

            wanted = wanted with { ContinuationToken = page.ContinuationToken };
        }
        while (wanted.ContinuationToken is not null);

        var found = new Dictionary<string, IReadOnlyList<StoredExtract>>();
        foreach (var id in items.Keys)
        {
            if (await extracts.ListAsync(id, ct) is { Count: > 0 } entries)
            {
                found[id] = entries;
            }
        }

        var links = await knowledge.ReadGraphAsync(graphOwner, ct);
        var topics = (await knowledge.ListTopicsAsync(graphOwner, null, ct)).Select(t => t.Topic).ToList();
        var graph = new VaultGraph([.. items.Values.Select(Item)], topics, links.Entities, links.Links, details, found) { Kinds = kinds };
        return new UserGraph(graph, items);
    }

    private static CaptureItem Item(CaptureListItem i) =>
        new(i.Id, i.SchemaVersion, i.Url, i.Title, null, i.Note, i.SourceType, i.Status, i.CapturedAt, i.ReceivedAt, i.Client, i.Summary, [],
            i.Tags, i.ArchivedAt, i.UpdatedAt, i.Links, i.DisplayTitle);
}
