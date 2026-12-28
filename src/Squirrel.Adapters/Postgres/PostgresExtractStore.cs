using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>ExtractStore adapter: the item_extracts table.</summary>
public sealed class PostgresExtractStore(IDbContextFactory<SquirrelDbContext> contexts) : IExtractStore
{
    public async Task<bool> ReplaceAsync(string itemId, string kind, IReadOnlyList<ExtractEntry> entries, int version, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // One writer per item at a time. NO KEY UPDATE does not wait for the KEY SHARE hold of PostgresKnowledgeStore.HoldItemAsync.
        var found = await db.Database.SqlQuery<string>($"SELECT id AS \"Value\" FROM captures WHERE id = {itemId} FOR NO KEY UPDATE").ToListAsync(ct);
        if (found.Count == 0)
        {
            return false;
        }

        await db.ItemExtracts.Where(e => e.ItemId == itemId && e.Kind == kind).ExecuteDeleteAsync(ct);
        db.ItemExtracts.AddRange(entries.Select((e, position) => new ItemExtractRow
        {
            ItemId = itemId,
            Kind = kind,
            Position = position,
            Text = e.Text,
            Detail = e.Detail,
            Quote = e.Quote,
            Version = version,
        }));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<StoredExtract>> ListAsync(string itemId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.ItemExtracts.AsNoTracking().Where(e => e.ItemId == itemId)
            .OrderBy(e => EF.Functions.Collate(e.Kind, "C")).ThenBy(e => e.Position)
            .Select(e => new StoredExtract(e.Kind, e.Position, e.Text, e.Detail, e.Quote, e.Version))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<StoredExtract>>> ListManyAsync(IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var ids = itemIds.ToArray();
        var rows = await db.ItemExtracts.AsNoTracking().Where(e => ids.Contains(e.ItemId))
            .OrderBy(e => EF.Functions.Collate(e.Kind, "C")).ThenBy(e => e.Position)
            .ToListAsync(ct);
        return rows.GroupBy(e => e.ItemId, StringComparer.Ordinal).ToDictionary(g => g.Key,
            g => (IReadOnlyList<StoredExtract>)[.. g.Select(e => new StoredExtract(e.Kind, e.Position, e.Text, e.Detail, e.Quote, e.Version))],
            StringComparer.Ordinal);
    }
}
