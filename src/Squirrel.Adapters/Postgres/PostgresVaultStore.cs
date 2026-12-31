using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>VaultStore adapter: the tables onedrive_connections and vault_notes.</summary>
public sealed class PostgresVaultStore(IDbContextFactory<SquirrelDbContext> factory, Func<CancellationToken, Task<SettingsCipher?>> cipher)
    : IVaultStore
{
    private readonly VaultTokens tokens = new(cipher);

    public async Task<OneDriveConnection?> GetConnectionAsync(ItemOwner owner, CancellationToken ct)
    {
        var (provider, userId) = owner;
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.OneDriveConnections.AsNoTracking()
            .SingleOrDefaultAsync(c => c.OwnerProvider == provider && c.OwnerUserId == userId, ct);
        return row is null ? null : await tokens.ReadAsync(Connection(row), ct);
    }

    public async Task<IReadOnlyList<OneDriveConnection>> ListConnectionsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.OneDriveConnections.AsNoTracking().ToListAsync(ct);
        var read = new List<OneDriveConnection>();
        // Sorted here: the order of the port is ordinal, the order of the database depends on its collation.
        foreach (var row in rows.OrderBy(r => r.OwnerProvider, StringComparer.Ordinal).ThenBy(r => r.OwnerUserId, StringComparer.Ordinal))
        {
            read.Add(await tokens.ReadAsync(Connection(row), ct));
        }

        return read;
    }

    public async Task<bool> SignInAsync(ItemOwner owner, string accountId, string accountName, string token, DateTimeOffset now, CancellationToken ct)
    {
        if (await tokens.ProtectAsync(owner, token, ct) is not { } data)
        {
            return false;
        }

        var (provider, userId) = owner;
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO onedrive_connections AS c (owner_provider, owner_user_id, account_id, account_name, token, saved_at, waiting)
            VALUES ({provider}, {userId}, {accountId}, {accountName}, {data}, {now.ToUniversalTime()}, 0)
            ON CONFLICT (owner_provider, owner_user_id) DO UPDATE SET
                folder = CASE WHEN c.account_id = excluded.account_id THEN c.folder END,
                folder_item_id = CASE WHEN c.account_id = excluded.account_id THEN c.folder_item_id END,
                last_run_at = CASE WHEN c.account_id = excluded.account_id THEN c.last_run_at END,
                folder_url = CASE WHEN c.account_id = excluded.account_id THEN c.folder_url END,
                progress_done = NULL, progress_total = NULL, progress_current = NULL, progress_at = NULL,
                account_id = excluded.account_id, account_name = excluded.account_name, token = excluded.token,
                saved_at = excluded.saved_at, trouble = NULL, retry_after = NULL, waiting = 0
            """, ct);
        return true;
    }

    public async Task<bool> RenewTokenAsync(OneDriveConnection read, string token, CancellationToken ct)
    {
        if (await tokens.ProtectAsync(read.Owner, token, ct) is not { } data)
        {
            return false;
        }

        var (provider, userId) = read.Owner;
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.OneDriveConnections
            .Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId && c.AccountId == read.AccountId && c.Token == read.StoredToken)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Token, data), ct) == 1;
    }

    public async Task<bool> SaveRunAsync(OneDriveConnection read, VaultRunResult result, CancellationToken ct)
    {
        var (provider, userId) = read.Owner;
        var savedAt = read.SavedAt.ToUniversalTime();
        var retryAfter = result.RetryAfter?.ToUniversalTime();
        var lastSyncedAt = result.LastSyncedAt?.ToUniversalTime();
        var progressAt = result.Progress?.At?.ToUniversalTime();
        int? done = result.Progress?.Done;
        int? total = result.Progress?.Total;
        var current = result.Progress?.Current;
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.OneDriveConnections
            .Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId && c.AccountId == read.AccountId && c.SavedAt == savedAt)
            .ExecuteUpdateAsync(set => set
                .SetProperty(c => c.Trouble, result.Trouble)
                .SetProperty(c => c.RetryAfter, retryAfter)
                .SetProperty(c => c.Folder, result.Folder)
                .SetProperty(c => c.FolderItemId, result.FolderItemId)
                .SetProperty(c => c.LastRunAt, lastSyncedAt)
                .SetProperty(c => c.Waiting, result.Waiting)
                .SetProperty(c => c.FolderUrl, result.FolderUrl)
                .SetProperty(c => c.ProgressDone, done)
                .SetProperty(c => c.ProgressTotal, total)
                .SetProperty(c => c.ProgressCurrent, current)
                .SetProperty(c => c.ProgressAt, progressAt), ct) == 1;
    }

    public async Task<bool> SaveProgressAsync(OneDriveConnection read, VaultProgress progress, CancellationToken ct)
    {
        var (provider, userId) = read.Owner;
        var savedAt = read.SavedAt.ToUniversalTime();
        var at = progress.At?.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.OneDriveConnections
            .Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId && c.AccountId == read.AccountId && c.SavedAt == savedAt)
            .ExecuteUpdateAsync(set => set
                .SetProperty(c => c.ProgressDone, progress.Done)
                .SetProperty(c => c.ProgressTotal, progress.Total)
                .SetProperty(c => c.ProgressCurrent, progress.Current)
                .SetProperty(c => c.ProgressAt, at), ct) == 1;
    }

    public async Task<IAsyncDisposable?> TryLockRunAsync(ItemOwner owner, CancellationToken ct)
    {
        var key = $"vault-run:{owner.Provider}:{owner.UserId}";
        var db = await factory.CreateDbContextAsync(ct);
        try
        {
            await db.Database.OpenConnectionAsync(ct);
            var locked = await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({key}, 0)) AS \"Value\"").ToListAsync(ct);
            if (locked[0])
            {
                return new RunLock(db, key);
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }

        await db.DisposeAsync();
        return null;
    }

    private sealed class RunLock(SquirrelDbContext db, string key) : IAsyncDisposable
    {
        private SquirrelDbContext? held = db;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref held, null) is not { } context)
            {
                return;
            }

            await using (context)
            {
                await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({key}, 0))", CancellationToken.None);
            }
        }
    }

    public async Task DisconnectAsync(ItemOwner owner, CancellationToken ct)
    {
        var (provider, userId) = owner;
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.OneDriveConnections.Where(c => c.OwnerProvider == provider && c.OwnerUserId == userId).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<WrittenVaultNote>> ListNotesAsync(ItemOwner owner, string accountId, CancellationToken ct)
    {
        var (provider, userId) = owner;
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.VaultNotes.AsNoTracking()
            .Where(n => n.OwnerProvider == provider && n.OwnerUserId == userId && n.AccountId == accountId)
            .ToListAsync(ct);
        return rows.OrderBy(r => r.NodeType, StringComparer.Ordinal).ThenBy(r => r.NodeId, StringComparer.Ordinal).Select(Note).ToList();
    }

    public async Task<bool> ChangeNotesAsync(ItemOwner owner, string accountId, DateTimeOffset savedAt, IReadOnlyList<VaultNode> remove, IReadOnlyList<WrittenVaultNote> save,
        CancellationToken ct)
    {
        var (provider, userId) = owner;
        var signedInAt = savedAt.ToUniversalTime();
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The lock of the connection: a delete of the user waits for this change, or this change finds no connection.
        var connected = await db.OneDriveConnections.FromSql($"""
            SELECT * FROM onedrive_connections
            WHERE owner_provider = {provider} AND owner_user_id = {userId} AND account_id = {accountId} AND saved_at = {signedInAt} FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        if (connected.Count == 0)
        {
            return false;
        }

        // All removes before all inserts, so two notes can swap their names.
        foreach (var node in remove.Concat(save.Select(n => n.Node)))
        {
            await db.VaultNotes
                .Where(n => n.OwnerProvider == provider && n.OwnerUserId == userId && n.AccountId == accountId
                    && n.NodeType == node.Type && n.NodeId == node.Id)
                .ExecuteDeleteAsync(ct);
        }

        try
        {
            foreach (var note in save)
            {
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO vault_notes (owner_provider, owner_user_id, account_id, node_type, node_id, folder, name, name_key, item_id, etag,
                        format, state, own_hash, content_hash, written_at, sending_hash, sending_content_hash, looked_since_gone, not_there, file_name, searched, named_by_user)
                    VALUES ({provider}, {userId}, {accountId}, {note.Node.Type}, {note.Node.Id}, {note.Folder}, {note.Name},
                        {note.Name.ToUpperInvariant()}, {note.ItemId}, {note.ETag}, {note.Format}, {note.State}, {note.Written?.Part},
                        {note.Written?.Content}, {note.WrittenAt?.ToUniversalTime()}, {note.Sending?.Part}, {note.Sending?.Content},
                        {note.LookedSinceGone}, {note.NotThere}, {note.FileName}, {note.Searched}, {note.NamedByUser})
                    """, ct);
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    private static OneDriveConnection Connection(OneDriveConnectionRow row) => new(new ItemOwner(row.OwnerProvider, row.OwnerUserId),
        row.AccountId, row.AccountName, null, row.Token, row.SavedAt, row.Trouble, row.RetryAfter, row.Folder, row.FolderItemId,
        row.LastRunAt, row.Waiting, row.FolderUrl,
        row is { ProgressDone: { } done, ProgressTotal: { } total } ? new VaultProgress(done, total, row.ProgressCurrent, row.ProgressAt) : null);

    internal static VaultNoteRow Row(ItemOwner owner, string accountId, WrittenVaultNote note) => new()
    {
        OwnerProvider = owner.Provider,
        OwnerUserId = owner.UserId,
        AccountId = accountId,
        NodeType = note.Node.Type,
        NodeId = note.Node.Id,
        Folder = note.Folder,
        Name = note.Name,
        NameKey = note.Name.ToUpperInvariant(),
        ItemId = note.ItemId,
        Etag = note.ETag,
        Format = note.Format,
        State = note.State,
        OwnHash = note.Written?.Part,
        ContentHash = note.Written?.Content,
        WrittenAt = note.WrittenAt?.ToUniversalTime(),
        SendingHash = note.Sending?.Part,
        SendingContentHash = note.Sending?.Content,
        LookedSinceGone = note.LookedSinceGone,
        NotThere = note.NotThere,
        FileName = note.FileName,
        Searched = note.Searched,
        NamedByUser = note.NamedByUser,
    };

    internal static WrittenVaultNote Note(VaultNoteRow row) => new(new VaultNode(row.NodeType, row.NodeId), row.Folder, row.Name, row.ItemId,
        row.Etag, row.Format, row.State, Hashes(row.OwnHash, row.ContentHash), row.WrittenAt,
        Hashes(row.SendingHash, row.SendingContentHash), row.LookedSinceGone, row.NotThere, row.FileName, row.Searched, row.NamedByUser);

    private static VaultHashes? Hashes(string? part, string? content) => part is null || content is null ? null : new VaultHashes(part, content);
}
