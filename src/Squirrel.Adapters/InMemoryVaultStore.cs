using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>VaultStore adapter in process memory, for development and tests.</summary>
public sealed class InMemoryVaultStore(Func<CancellationToken, Task<SettingsCipher?>> cipher) : IVaultStore
{
    private readonly VaultTokens tokens = new(cipher);
    private readonly Lock gate = new();
    private readonly Dictionary<ItemOwner, OneDriveConnection> connections = [];
    private readonly Dictionary<(ItemOwner Owner, string AccountId), Dictionary<VaultNode, WrittenVaultNote>> lists = [];

    public async Task<OneDriveConnection?> GetConnectionAsync(ItemOwner owner, CancellationToken ct)
    {
        OneDriveConnection? stored;
        lock (gate)
        {
            stored = connections.GetValueOrDefault(owner);
        }

        return stored is null ? null : await tokens.ReadAsync(stored, ct);
    }

    public async Task<IReadOnlyList<OneDriveConnection>> ListConnectionsAsync(CancellationToken ct)
    {
        List<OneDriveConnection> stored;
        lock (gate)
        {
            stored = connections.Values.OrderBy(c => c.Owner.Provider, StringComparer.Ordinal)
                .ThenBy(c => c.Owner.UserId, StringComparer.Ordinal).ToList();
        }

        var read = new List<OneDriveConnection>();
        foreach (var connection in stored)
        {
            read.Add(await tokens.ReadAsync(connection, ct));
        }

        return read;
    }

    public async Task<bool> SignInAsync(ItemOwner owner, string accountId, string accountName, string token, DateTimeOffset now, CancellationToken ct)
    {
        if (await tokens.ProtectAsync(owner, token, ct) is not { } data)
        {
            return false;
        }

        lock (gate)
        {
            var same = connections.GetValueOrDefault(owner) is { } present && present.AccountId == accountId ? present : null;
            connections[owner] = new OneDriveConnection(owner, accountId, accountName, null, data, now, null, null,
                same?.Folder, same?.FolderItemId, same?.LastSyncedAt, 0, same?.FolderUrl);
        }

        return true;
    }

    public async Task<bool> RenewTokenAsync(OneDriveConnection read, string token, CancellationToken ct)
    {
        if (await tokens.ProtectAsync(read.Owner, token, ct) is not { } data)
        {
            return false;
        }

        lock (gate)
        {
            if (connections.GetValueOrDefault(read.Owner) is not { } present || present.AccountId != read.AccountId
                || !present.StoredToken.AsSpan().SequenceEqual(read.StoredToken))
            {
                return false;
            }

            connections[read.Owner] = present with { StoredToken = data };
            return true;
        }
    }

    public Task<bool> SaveRunAsync(OneDriveConnection read, VaultRunResult result, CancellationToken ct)
    {
        lock (gate)
        {
            if (connections.GetValueOrDefault(read.Owner) is not { } present || present.AccountId != read.AccountId
                || present.SavedAt != read.SavedAt)
            {
                return Task.FromResult(false);
            }

            connections[read.Owner] = present with
            {
                Trouble = result.Trouble,
                RetryAfter = result.RetryAfter,
                Folder = result.Folder,
                FolderItemId = result.FolderItemId,
                LastSyncedAt = result.LastSyncedAt,
                Waiting = result.Waiting,
                FolderUrl = result.FolderUrl,
                Progress = result.Progress,
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> SaveProgressAsync(OneDriveConnection read, VaultProgress progress, CancellationToken ct)
    {
        lock (gate)
        {
            if (connections.GetValueOrDefault(read.Owner) is not { } present || present.AccountId != read.AccountId
                || present.SavedAt != read.SavedAt)
            {
                return Task.FromResult(false);
            }

            connections[read.Owner] = present with { Progress = progress };
            return Task.FromResult(true);
        }
    }

    private readonly HashSet<ItemOwner> running = [];

    public Task<IAsyncDisposable?> TryLockRunAsync(ItemOwner owner, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IAsyncDisposable?>(running.Add(owner) ? new RunLock(this, owner) : null);
        }
    }

    private sealed class RunLock(InMemoryVaultStore store, ItemOwner owner) : IAsyncDisposable
    {
        private bool released;

        public ValueTask DisposeAsync()
        {
            lock (store.gate)
            {
                if (!released)
                {
                    released = true;
                    store.running.Remove(owner);
                }
            }

            return ValueTask.CompletedTask;
        }
    }

    public Task DisconnectAsync(ItemOwner owner, CancellationToken ct)
    {
        lock (gate)
        {
            connections.Remove(owner);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WrittenVaultNote>> ListNotesAsync(ItemOwner owner, string accountId, CancellationToken ct)
    {
        lock (gate)
        {
            IReadOnlyList<WrittenVaultNote> notes = lists.GetValueOrDefault((owner, accountId))?.Values
                .OrderBy(n => n.Node.Type, StringComparer.Ordinal).ThenBy(n => n.Node.Id, StringComparer.Ordinal).ToList() ?? [];
            return Task.FromResult(notes);
        }
    }

    public Task<bool> ChangeNotesAsync(ItemOwner owner, string accountId, DateTimeOffset savedAt, IReadOnlyList<VaultNode> remove, IReadOnlyList<WrittenVaultNote> save,
        CancellationToken ct)
    {
        lock (gate)
        {
            if (connections.GetValueOrDefault(owner) is not { } present || present.AccountId != accountId || present.SavedAt != savedAt)
            {
                return Task.FromResult(false);
            }

            var changed = new Dictionary<VaultNode, WrittenVaultNote>(lists.GetValueOrDefault((owner, accountId)) ?? []);
            foreach (var node in remove.Concat(save.Select(n => n.Node)))
            {
                changed.Remove(node);
            }

            var names = changed.Values.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var note in save)
            {
                if (!changed.TryAdd(note.Node, note) || !names.Add(note.Name))
                {
                    return Task.FromResult(false);
                }
            }

            lists[(owner, accountId)] = changed;
            return Task.FromResult(true);
        }
    }

    internal async Task<byte[]?> MovedTokenAsync(ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        byte[]? stored;
        lock (gate)
        {
            stored = connections.GetValueOrDefault(from)?.StoredToken;
        }

        return stored is null ? null : await tokens.MoveAsync(from, into, stored, ct);
    }

    internal void MoveOwner(ItemOwner from, ItemOwner into, byte[]? token, IReadOnlyDictionary<string, string> topics,
        IReadOnlyDictionary<string, string> entities, DateTimeOffset now)
    {
        lock (gate)
        {
            var moved = false;
            foreach (var key in lists.Keys.Where(k => k.Owner == from).ToList())
            {
                var target = (into, key.AccountId);
                var staying = lists.GetValueOrDefault(target) ?? [];
                foreach (var note in MergeRules.Notes(from, lists[key].Values, staying.Values, topics, entities))
                {
                    staying[note.Node] = note;
                    moved = true;
                }

                lists[target] = staying;
                lists.Remove(key);
            }

            if (connections.GetValueOrDefault(into) is { } kept)
            {
                if (moved)
                {
                    connections[into] = kept with { SavedAt = now };
                }
            }
            else if (connections.GetValueOrDefault(from) is { } coming)
            {
                connections[into] = coming with { Owner = into, StoredToken = token ?? coming.StoredToken };
            }

            connections.Remove(from);
        }
    }

    internal void DeleteOwner(ItemOwner owner)
    {
        lock (gate)
        {
            connections.Remove(owner);
            foreach (var key in lists.Keys.Where(k => k.Owner == owner).ToList())
            {
                lists.Remove(key);
            }
        }
    }
}
