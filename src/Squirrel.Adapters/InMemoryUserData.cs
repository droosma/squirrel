using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// UserDataStore adapter in process memory, for development and tests (D116). It clears the other in-memory stores one after the other:
/// no step of them can fail, so it needs no transaction. <paramref name="queue"/> is null when the host uses another queue adapter.
/// </summary>
public sealed class InMemoryUserDataStore(InMemoryCaptureStore captures, InMemoryKnowledgeStore knowledge, InMemoryReadingQueueStore readingQueue,
    InMemoryAskStore asks, InMemoryAccessTokenStore tokens, InMemoryProcessingQueue? queue) : IUserDataStore
{
    public Task DeleteAllAsync(ItemOwner owner, CancellationToken ct)
    {
        var itemIds = captures.DeleteOwner(owner);
        var askIds = asks.DeleteOwner(owner);
        var runIds = knowledge.DeleteOwner(new KnowledgeOwner(owner.Provider, owner.UserId));
        readingQueue.DeleteOwner(owner);
        tokens.DeleteOwner(owner);
        queue?.Remove(message => message.Kind switch
        {
            null => itemIds.Contains(message.ItemId),
            JobKinds.Ask => askIds.Contains(message.ItemId),
            JobKinds.TopicDigest => runIds.Contains(message.ItemId),
            _ => false,
        });
        return Task.CompletedTask;
    }
}
