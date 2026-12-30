using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

public sealed class PostgresOverviewStore(IDbContextFactory<SquirrelDbContext> contexts) : IOverviewStore
{
    public async Task<OverviewPage> ListAsync(OwnerScope scope, CaptureQuery query, string? via, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var (provider, userId) = (scope.Owner.Provider, scope.Owner.UserId);
        var mentions = db.Links.Where(l => l.Provider == provider && l.UserId == userId && l.Kind == KnowledgeModel.Mentions);
        var edges = await mentions.OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).Select(l => new { l.FromId, l.ToId }).ToListAsync(cancellationToken);
        var scoped = db.Captures.AsNoTracking().Where(PostgresCaptureStore.ScopeFilter(scope));

        var ends = edges.SelectMany(e => new[] { e.FromId, e.ToId }).Distinct().ToArray();
        var nodes = await scoped.Where(c => c.Client == CaptureClients.Found || ends.Contains(c.Id))
            .Select(c => new OverviewNode(c.Id, c.Client, c.Url, c.SourceType, c.DisplayTitle ?? c.Title, c.ArchivedAt != null, c.CapturedAt))
            .ToListAsync(cancellationToken);
        var saved = nodes.Any(n => n.Client == CaptureClients.Found)
            ? await scoped.Where(c => c.Client != CaptureClients.Found && c.ArchivedAt == null).Select(c => new SavedAddress(c.Id, c.Url)).ToListAsync(cancellationToken)
            : [];
        var groups = new OverviewGroups(edges.Select(e => (e.FromId, e.ToId)), nodes, saved);

        var folding = OverviewGroups.Folds(query, via);
        var only = via is null ? null : groups.FindsOf(via).ToArray();
        var except = folding ? groups.Folded.ToArray() : [];
        var page = await PostgresCaptureStore.PageAsync(db, scope, OverviewGroups.ForList(query, via), captures =>
        {
            if (only is not null)
            {
                captures = captures.Where(c => only.Contains(c.Id));
            }

            return except.Length == 0 ? captures : captures.Where(c => !except.Contains(c.Id));
        }, cancellationToken);
        return new OverviewPage(page.Items.Select(i => groups.Row(i, folding)).ToList(), page.ContinuationToken);
    }
}
