using Squirrel.Core;

namespace Squirrel.Adapters;

public sealed class InMemoryOverviewStore(InMemoryCaptureStore items, InMemoryKnowledgeStore knowledge) : IOverviewStore
{
    public async Task<OverviewPage> ListAsync(OwnerScope scope, CaptureQuery query, string? via, CancellationToken cancellationToken)
    {
        var all = items.All(scope);
        var edges = await knowledge.ListItemEdgesAsync(new KnowledgeOwner(scope.Owner.Provider, scope.Owner.UserId), all.Select(i => i.Id).ToList(), cancellationToken);
        var ends = edges.SelectMany(e => new[] { e.FromId, e.ToId }).ToHashSet(StringComparer.Ordinal);
        var groups = new OverviewGroups(
            edges.Select(e => (e.FromId, e.ToId)),
            all.Where(i => i.Client == CaptureClients.Found || ends.Contains(i.Id)).Select(i => new OverviewNode(i.Id, i.Client, i.Url, i.SourceType, i.DisplayTitle ?? i.Title, i.ArchivedAt is not null, i.CapturedAt)),
            all.Where(i => i.Client != CaptureClients.Found && i.ArchivedAt is null).Select(i => new SavedAddress(i.Id, i.Url)));

        var folding = OverviewGroups.Folds(query, via);
        Func<CaptureItem, bool> shown = i => true;
        if (via is not null)
        {
            var only = groups.FindsOf(via).ToHashSet(StringComparer.Ordinal);
            shown = i => only.Contains(i.Id);
        }
        else if (folding)
        {
            var folded = groups.Folded.ToHashSet(StringComparer.Ordinal);
            shown = i => !folded.Contains(i.Id);
        }

        var page = items.Page(scope, OverviewGroups.ForList(query, via), shown);
        return new OverviewPage(page.Items.Select(i => groups.Row(i, folding)).ToList(), page.ContinuationToken);
    }
}
