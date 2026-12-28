using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>ExtractStore adapter in process memory, for development and tests.</summary>
public sealed class InMemoryExtractStore : IExtractStore
{
    private readonly InMemoryCaptureStore items;

    // Lock order: the capture store's lock before this one. Never call the capture store while holding it.
    private readonly Lock gate = new();
    private readonly Dictionary<(string ItemId, string Kind), IReadOnlyList<StoredExtract>> entries = [];

    public InMemoryExtractStore(InMemoryCaptureStore items)
    {
        this.items = items;
        items.ItemDeleted += Remove;
    }

    public Task<bool> ReplaceAsync(string itemId, string kind, IReadOnlyList<ExtractEntry> entries, int version, CancellationToken ct) =>
        Task.FromResult(items.WithItem(itemId, () =>
        {
            lock (gate)
            {
                this.entries[(itemId, kind)] = entries.Select((e, position) => new StoredExtract(kind, position, e.Text, e.Detail, e.Quote, version)).ToList();
            }
        }));

    public Task<IReadOnlyList<StoredExtract>> ListAsync(string itemId, CancellationToken ct)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<StoredExtract>>(entries.Where(e => e.Key.ItemId == itemId)
                .OrderBy(e => e.Key.Kind, StringComparer.Ordinal).SelectMany(e => e.Value).ToList());
        }
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<StoredExtract>>> ListManyAsync(IReadOnlyCollection<string> itemIds, CancellationToken ct)
    {
        var ids = itemIds.ToHashSet(StringComparer.Ordinal);
        lock (gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<StoredExtract>>>(entries.Where(e => ids.Contains(e.Key.ItemId) && e.Value.Count > 0)
                .GroupBy(e => e.Key.ItemId, StringComparer.Ordinal).ToDictionary(g => g.Key,
                    g => (IReadOnlyList<StoredExtract>)[.. g.OrderBy(e => e.Key.Kind, StringComparer.Ordinal).SelectMany(e => e.Value)],
                    StringComparer.Ordinal));
        }
    }

    private void Remove(string itemId)
    {
        lock (gate)
        {
            foreach (var key in entries.Keys.Where(k => k.ItemId == itemId).ToList())
            {
                entries.Remove(key);
            }
        }
    }
}
