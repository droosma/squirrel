using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed record UserGraph(VaultGraph Graph, IReadOnlyDictionary<string, CaptureListItem> Items);

public sealed class VaultGraphReader(ICaptureStore captures, IKnowledgeStore knowledge, ILearningStore learnings, IExtractStore extracts,
    IStepStore steps, ExtractKinds kinds, OwnerPolicy policy)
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

        var details = await learnings.ListDetailsAsync(graphOwner, ct);
        var found = await extracts.ListManyAsync(items.Keys, ct);

        var links = await knowledge.ReadGraphAsync(graphOwner, ct);
        var topics = (await knowledge.ListTopicsAsync(graphOwner, null, ct)).Select(t => t.Topic).ToList();
        var graph = new VaultGraph([.. items.Values.Select(Item)], topics, links.Entities, links.Links, details, found)
        {
            Kinds = kinds,
            ItemsOfEntity = await ItemsOfEntityAsync(items, links, ct),
        };
        return new UserGraph(graph, items);
    }

    /// <summary>
    /// The entity of a thing is linked from the post that presents it, or from the item of the thing, and has the name of the thing
    /// (docs/vault-contract.md, "Books and tools that Squirrel found").
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> ItemsOfEntityAsync(
        Dictionary<string, CaptureListItem> items, KnowledgeGraph knowledgeGraph, CancellationToken ct)
    {
        var posts = items.Values.Where(i => i.SourceType is SourceTypes.Instagram or SourceTypes.YouTube).Select(i => i.Id).ToList();
        var made = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (posts.Count > 0)
        {
            var found = await steps.LatestStepsAsync(posts, PipelineSteps.Found, ct);
            var things = await steps.LatestStepsAsync(posts, PipelineSteps.Things, ct);
            var repos = await steps.LatestStepsAsync(posts, PipelineSteps.Repos, ct);
            var entities = knowledgeGraph.Entities.ToDictionary(e => e.Entity.Id, e => e.Entity);
            var named = knowledgeGraph.Links.Where(l => l.Kind == "item-entity" && entities.ContainsKey(l.ToId))
                .ToLookup(l => l.FromId, l => entities[l.ToId]);
            foreach (var post in posts)
            {
                var ofPost = StoredThing.Of(things.GetValueOrDefault(post), repos.GetValueOrDefault(post));
                foreach (var entry in FoundThing.Of(found.GetValueOrDefault(post)))
                {
                    if (entry.Kind is not (ThingKind.Book or ThingKind.Tool) || !items.ContainsKey(entry.ItemId))
                    {
                        continue;
                    }

                    var thing = ofPost.FirstOrDefault(t => t.Is(entry.Kind, entry.Name, entry.Maker));
                    foreach (var entity in named[post].Concat(named[entry.ItemId]).Where(e => IsOf(e, entry, thing)))
                    {
                        if (!made.TryGetValue(entity.Id, out var of))
                        {
                            made[entity.Id] = of = new HashSet<string>(StringComparer.Ordinal);
                        }

                        of.Add(entry.ItemId);
                    }
                }
            }
        }

        return made.ToDictionary(m => m.Key, m => (IReadOnlyList<string>)[.. m.Value.Order(StringComparer.Ordinal)], StringComparer.Ordinal);
    }

    private static bool IsOf(KnowledgeEntity entity, FoundThing entry, StoredThing? thing)
    {
        var titles = new[] { thing?.EntityName, entry.Name }.OfType<string>().ToList();
        var names = entity.Aliases.Prepend(entity.Name).ToList();
        if (entry.Kind != ThingKind.Book)
        {
            return names.Any(n => titles.Any(t => KnowledgeModel.Key(n) == KnowledgeModel.Key(t)));
        }

        var keys = names.Select(BookFinder.TitleKey).ToList();
        var titleKeys = titles.Select(BookFinder.TitleKey).ToList();
        var authors = titleKeys.SelectMany(t => keys.Select(k => ThingsStep.AuthorAfter(k, t))).OfType<string>().ToList();
        var makers = new[] { thing?.EntityMaker, entry.Maker }.OfType<string>().ToList();
        // Two books can have one title: the author tells them apart, where both sides name one.
        return authors.Count > 0 && makers.Count > 0
            ? authors.Any(a => makers.Any(m => BookFinder.SameAuthor(m, a)))
            : authors.Count > 0 || keys.Intersect(titleKeys).Any();
    }

    private static CaptureItem Item(CaptureListItem i) =>
        new(i.Id, i.SchemaVersion, i.Url, i.Title, null, i.Note, i.SourceType, i.Status, i.CapturedAt, i.ReceivedAt, i.Client, i.Summary, [],
            i.Tags, i.ArchivedAt, i.UpdatedAt, i.Links, i.DisplayTitle);
}
