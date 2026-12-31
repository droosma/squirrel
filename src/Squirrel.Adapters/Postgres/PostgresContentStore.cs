using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>ContentStore adapter: the capture_contents table. Its foreign key to captures deletes the text with the item.</summary>
public sealed class PostgresContentStore(IDbContextFactory<SquirrelDbContext> contexts) : IContentStore
{
    public async Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        try
        {
            return await db.Database.ExecuteSqlAsync($"""
                INSERT INTO capture_contents (item_id, name, text, updated_at)
                SELECT {itemId}, {name}, {text}, now() WHERE EXISTS (SELECT 1 FROM captures WHERE id = {itemId})
                ON CONFLICT (item_id, name) DO UPDATE SET text = excluded.text, updated_at = excluded.updated_at
                """, cancellationToken) == 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // The item was deleted between the check and the insert.
            return false;
        }
    }

    public async Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.CaptureContents.Where(c => c.ItemId == itemId && c.Name == name).Select(c => c.Text).SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlySet<string>> ItemIdsWithAsync(IReadOnlyCollection<string> itemIds, string name, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var found = await db.CaptureContents.Where(c => itemIds.Contains(c.ItemId) && c.Name == name && c.Text != "")
            .Select(c => c.ItemId).ToListAsync(cancellationToken);
        return found.ToHashSet(StringComparer.Ordinal);
    }
}
