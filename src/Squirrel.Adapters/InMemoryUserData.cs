using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// UserDataStore adapter in process memory, for development and tests (D116). It clears the other in-memory stores one after the other:
/// no step of them can fail, so it needs no transaction. <paramref name="users"/> is null when the host uses another user store. It waits for the holds of <see cref="InMemoryKnowledgeStore.HoldItemAsync"/>. <paramref name="queue"/> is null when the host uses another queue adapter.
/// </summary>
public sealed class InMemoryUserDataStore(InMemoryCaptureStore captures, InMemoryKnowledgeStore knowledge, InMemoryReadingQueueStore readingQueue,
    InMemoryAskStore asks, InMemoryResearchStore research,
    InMemoryAccessTokenStore tokens, InMemoryLearningStore learnings, InMemoryVaultStore vault, InMemoryProcessingQueue? queue,
    InMemoryUserStore? users = null, TimeProvider? time = null) : IUserDataStore
{
    public async Task DeleteAllAsync(ItemOwner owner, CancellationToken ct)
    {
        await knowledge.HoldGate.WaitAsync(ct);
        try
        {
            Delete(owner);
        }
        finally
        {
            knowledge.HoldGate.Release();
        }
    }

    public Task<MergeCounts> CountAsync(ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        var (items, sameAddress) = captures.CountOwner(from, into);
        return Task.FromResult(new MergeCounts(items, learnings.CountOwner(new KnowledgeOwner(from.Provider, from.UserId)), sameAddress));
    }

    public async Task<bool> MergeAsync(ItemOwner from, ItemOwner into, CancellationToken ct)
    {
        MergeRules.RequireTwoUsers(from, into);
        await knowledge.HoldGate.WaitAsync(ct);
        try
        {
            var token = await vault.MovedTokenAsync(from, into, ct);
            if (users is null)
            {
                Merge(from, into, token);
                return true;
            }

            return users.MergeIfAllowed(from, into, () => Merge(from, into, token));
        }
        finally
        {
            knowledge.HoldGate.Release();
        }
    }

    private void Merge(ItemOwner from, ItemOwner into, byte[]? token)
    {
        var (source, target) = (new KnowledgeOwner(from.Provider, from.UserId), new KnowledgeOwner(into.Provider, into.UserId));
        captures.MoveOwner(from, into);
        var (topics, entities, endedRuns) = knowledge.MoveOwner(source, target);
        research.MoveOwner(source, target, topics);
        learnings.MoveOwner(source, target);
        readingQueue.MoveOwner(from, into);
        asks.MoveOwner(from, into);
        tokens.MoveOwner(from, into);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        vault.MoveOwner(from, into, token, topics, entities, now);
        users?.Merge(from, into, now);
        var vaultJobId = JobKinds.VaultSyncItemId(from);
        queue?.Remove(message => message.Kind switch
        {
            JobKinds.TopicDigest => endedRuns.Contains(message.ItemId),
            JobKinds.VaultSync => message.ItemId == vaultJobId,
            _ => false,
        });
    }

    private void Delete(ItemOwner owner)
    {
        var itemIds = captures.DeleteOwner(owner);
        var askIds = asks.DeleteOwner(owner);
        var graph = new KnowledgeOwner(owner.Provider, owner.UserId);
        var runIds = knowledge.DeleteOwner(graph);
        var (researchIds, messageIds, questionIds) = research.DeleteOwner(graph);
        readingQueue.DeleteOwner(owner);
        tokens.DeleteOwner(owner);
        learnings.DeleteOwner(graph);
        vault.DeleteOwner(owner);
        var vaultJobId = JobKinds.VaultSyncItemId(owner);
        queue?.Remove(message => message.Kind switch
        {
            null => itemIds.Contains(message.ItemId),
            JobKinds.Ask => askIds.Contains(message.ItemId),
            JobKinds.TopicDigest => runIds.Contains(message.ItemId),
            JobKinds.ResearchRun => researchIds.Contains(message.ItemId),
            JobKinds.ResearchChat => messageIds.Contains(message.ItemId),
            JobKinds.ResearchLook => researchIds.Contains(message.ItemId) || questionIds.Contains(message.ItemId),
            JobKinds.VaultSync => message.ItemId == vaultJobId,
            _ => false,
        });
    }
}
