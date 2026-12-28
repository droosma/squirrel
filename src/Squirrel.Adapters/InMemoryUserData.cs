using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// UserDataStore adapter in process memory, for development and tests (D116). It clears the other in-memory stores one after the other:
/// no step of them can fail, so it needs no transaction. It waits for the holds of <see cref="InMemoryKnowledgeStore.HoldItemAsync"/>. <paramref name="queue"/> is null when the host uses another queue adapter.
/// </summary>
public sealed class InMemoryUserDataStore(InMemoryCaptureStore captures, InMemoryKnowledgeStore knowledge, InMemoryReadingQueueStore readingQueue,
    InMemoryAskStore asks, InMemoryResearchStore research,
    InMemoryAccessTokenStore tokens, InMemoryLearningStore learnings, InMemoryVaultStore vault, InMemoryProcessingQueue? queue) : IUserDataStore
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
