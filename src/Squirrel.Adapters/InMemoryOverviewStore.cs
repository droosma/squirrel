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
        var listed = OverviewGroups.ForList(query, via);
        CapturePage page;
        if (via is not null)
        {
            var order = groups.FindsOf(via);
            var only = order.ToHashSet(StringComparer.Ordinal);
            var matches = items.Page(scope, PostOrderPage.Whole(listed, order), i => only.Contains(i.Id)).Items;
            page = PostOrderPage.Of(listed, order, matches);
        }
        else
        {
            var folded = folding ? groups.Folded.ToHashSet(StringComparer.Ordinal) : [];
            page = items.Page(scope, listed, i => !folded.Contains(i.Id));
        }

        return new OverviewPage(page.Items.Select(i => groups.Row(i, folding)).ToList(), page.ContinuationToken);
    }
}
