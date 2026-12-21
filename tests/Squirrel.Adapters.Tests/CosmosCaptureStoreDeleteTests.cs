using System.Net;
using System.Reflection;
using Microsoft.Azure.Cosmos;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// Review of #460: the pipeline keeps writing to an item while it runs, so a write can land between the read of
/// <see cref="CosmosCaptureStore.DeleteAsync"/> and its conditional delete. The delete must not answer false (a 404
/// while the item is still there): it reads again, checks the scope again and retries, in a bounded loop. These
/// cases land that write at the exact moment: the fake container plays the store and the competing writer.
/// </summary>
public class CosmosCaptureStoreDeleteRaceTests
{
    private static readonly ItemOwner OwnerA = new("github", "a");
    private static readonly ItemOwner OwnerB = new("github", "b");
    private static readonly OwnerScope ScopeA = new(OwnerA, IncludeUnowned: false);

    private static CaptureItem Item(ItemOwner? owner = null) =>
        new CaptureItem("a", 2, "https://example.com/a", null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z",
            "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z") with { Owner = owner };

    [Fact]
    public async Task A_write_between_the_read_and_the_delete_retries_with_the_new_etag_and_deletes()
    {
        var container = new FakeCosmosContainer { Stored = Item(OwnerA) };
        var landed = false;
        container.AfterRead = () =>
        {
            if (landed)
            {
                return;
            }

            // The write lands between the read and the delete: a new version with a new ETag (a pipeline progress update).
            landed = true;
            container.Stored = container.Stored with { Status = "processing" };
            container.Etag = "\"2\"";
        };

        Assert.True(await new CosmosCaptureStore(container).DeleteAsync(ScopeA, "a", CancellationToken.None));

        Assert.Equal(2, container.Reads);
        Assert.Equal(["\"1\"", "\"2\""], container.DeleteEtags); // the retry carries the ETag of the new read
        Assert.Null(container.Stored);
    }

    [Fact]
    public async Task A_write_that_moves_the_item_out_of_scope_between_the_read_and_the_delete_stops_the_delete()
    {
        var container = new FakeCosmosContainer { Stored = Item(OwnerA) };
        container.AfterRead = () =>
        {
            // A write lands between the read and the delete and gives the item to another owner.
            container.Stored = container.Stored with { Owner = OwnerB };
            container.Etag = "\"2\"";
        };

        Assert.False(await new CosmosCaptureStore(container).DeleteAsync(ScopeA, "a", CancellationToken.None));

        Assert.Equal(2, container.Reads); // the delete retried after the 412 and the second read saw the item out of scope
        Assert.Equal(["\"1\""], container.DeleteEtags); // only the version the scope saw was ever a delete candidate
        Assert.Equal(OwnerB, container.Stored!.Owner); // the item stays, owned by the new owner
    }

    [Fact]
    public async Task A_delete_that_loses_every_retry_stops_after_the_bounded_attempts()
    {
        var container = new FakeCosmosContainer { Stored = Item(OwnerA) };
        container.AfterRead = () =>
        {
            // A write lands between every read and every delete: the item never stops being written.
            container.Stored = container.Stored with { Status = "processing" };
            container.Etag = "\"" + (container.Reads + 1) + "\"";
        };

        var ex = await Assert.ThrowsAsync<CosmosException>(() => new CosmosCaptureStore(container).DeleteAsync(ScopeA, "a", CancellationToken.None));

        Assert.Equal(HttpStatusCode.PreconditionFailed, ex.StatusCode);
        Assert.Equal(10, container.Reads);
        Assert.Equal(10, container.DeleteEtags.Count);
        Assert.NotNull(container.Stored); // the bounded loop stopped; it never deleted a version it never read
    }
}

/// <summary>
/// A stand-in Cosmos container for the delete race: the store reads an item, a write lands between the read and the
/// conditional delete, and the store must read again and retry. <see cref="Container"/> is abstract with many members
/// the delete path never touches, so every unused member throws; only the two the store calls are implemented.
/// </summary>
public sealed class FakeCosmosContainer : Container
{
    /// <summary>
    /// The SDK has no public way to build an <see cref="ItemResponse{T}"/>: the internal constructor takes the status,
    /// the headers (the ETag), the item, the diagnostics and the request. The SDK version is pinned, so the test builds
    /// the responses the store reads back with it.
    /// </summary>
    private static ItemResponse<T> ItemResponseOf<T>(T item, string etag)
    {
        var headers = new Headers();
        typeof(Headers).GetProperty("ETag")!.SetValue(headers, etag);
        var constructor = typeof(ItemResponse<T>).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single(c => c.GetParameters().Length == 5);
        return (ItemResponse<T>)constructor.Invoke([HttpStatusCode.OK, headers, item, null, null]);
    }

    /// <summary>The stored item, or null when it is gone.</summary>
    public CaptureItem? Stored { get; set; }

    /// <summary>The ETag of the stored item. A conditional delete with another ETag fails, like Cosmos.</summary>
    public string Etag { get; set; } = "\"1\"";

    /// <summary>Runs after every successful read: the test lands a competing write with it.</summary>
    public Action? AfterRead { get; set; }

    public int Reads { get; private set; }

    /// <summary>The ETag every delete call carried, in order.</summary>
    public List<string?> DeleteEtags { get; } = [];

    /// <summary>The store reads CaptureItem only, so the fake casts the stored item to whatever the caller asks for.</summary>
    public override Task<ItemResponse<T>> ReadItemAsync<T>(string id, PartitionKey partitionKey, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default)
    {
        Reads++;
        if (Stored is null)
        {
            throw CosmosError(HttpStatusCode.NotFound, $"No item with id {id}.");
        }

        var response = ItemResponseOf<T>((T)(object)Stored!, Etag);
        AfterRead?.Invoke();
        return Task.FromResult(response);
    }

    public override Task<ResponseMessage> DeleteItemStreamAsync(string id, PartitionKey partitionKey, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default)
    {
        DeleteEtags.Add(requestOptions?.IfMatchEtag);
        if (Stored is null)
        {
            return Task.FromResult(new ResponseMessage(HttpStatusCode.NotFound, null!, null));
        }

        if (requestOptions?.IfMatchEtag != Etag)
        {
            throw CosmosError(HttpStatusCode.PreconditionFailed, $"The ETag {requestOptions?.IfMatchEtag} does not match the stored {Etag}.");
        }

        Stored = null;
        return Task.FromResult(new ResponseMessage(HttpStatusCode.OK, null!, null));
    }

    private static CosmosException CosmosError(HttpStatusCode status, string message) => new(message, status, 0, "fake-activity", 0);

    public override string Id => throw new NotSupportedException();

    public override Database Database => throw new NotSupportedException();

    public override Conflicts Conflicts => throw new NotSupportedException();

    public override Microsoft.Azure.Cosmos.Scripts.Scripts Scripts => throw new NotSupportedException();

    public override Task<ItemResponse<T>> CreateItemAsync<T>(T item, PartitionKey? partitionKey = null, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> CreateItemStreamAsync(Stream streamPayload, PartitionKey partitionKey, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override TransactionalBatch CreateTransactionalBatch(PartitionKey partitionKey) => throw new NotSupportedException();

    public override Task<ContainerResponse> DeleteContainerAsync(ContainerRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> DeleteContainerStreamAsync(ContainerRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ItemResponse<T>> DeleteItemAsync<T>(string id, PartitionKey partitionKey, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override ChangeFeedEstimator GetChangeFeedEstimator(string processorName, Container leaseContainer) => throw new NotSupportedException();

    public override ChangeFeedProcessorBuilder GetChangeFeedEstimatorBuilder(string processorName, ChangesEstimationHandler estimationDelegate, TimeSpan? estimationPeriod = null) => throw new NotSupportedException();

    public override FeedIterator<T> GetChangeFeedIterator<T>(ChangeFeedStartFrom changeFeedStartFrom, ChangeFeedMode changeFeedMode, ChangeFeedRequestOptions? changeFeedRequestOptions = null) => throw new NotSupportedException();

    public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilder<T>(string processorName, ChangesHandler<T> onChangesDelegate) => throw new NotSupportedException();

    public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilder<T>(string processorName, ChangeFeedHandler<T> onChangesDelegate) => throw new NotSupportedException();

    public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilder(string processorName, ChangeFeedStreamHandler onChangesDelegate) => throw new NotSupportedException();

    public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilderWithManualCheckpoint<T>(string processorName, ChangeFeedHandlerWithManualCheckpoint<T> onChangesDelegate) => throw new NotSupportedException();

    public override ChangeFeedProcessorBuilder GetChangeFeedProcessorBuilderWithManualCheckpoint(string processorName, ChangeFeedStreamHandlerWithManualCheckpoint onChangesDelegate) => throw new NotSupportedException();

    public override FeedIterator GetChangeFeedStreamIterator(ChangeFeedStartFrom changeFeedStartFrom, ChangeFeedMode changeFeedMode, ChangeFeedRequestOptions? changeFeedRequestOptions = null) => throw new NotSupportedException();

    public override Task<IReadOnlyList<FeedRange>> GetFeedRangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override IOrderedQueryable<T> GetItemLinqQueryable<T>(bool allowSynchronousQueryExecution = false, string? continuationToken = null, QueryRequestOptions? requestOptions = null, CosmosLinqSerializerOptions? linqSerializerOptions = null) => throw new NotSupportedException();

    public override FeedIterator<T> GetItemQueryIterator<T>(QueryDefinition queryDefinition, string? continuationToken = null, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();

    public override FeedIterator<T> GetItemQueryIterator<T>(string? queryText = null, string? continuationToken = null, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();

    public override FeedIterator<T> GetItemQueryIterator<T>(FeedRange feedRange, QueryDefinition queryDefinition, string? continuationToken = null, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();

    public override FeedIterator GetItemQueryStreamIterator(QueryDefinition queryDefinition, string? continuationToken = null, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();

    public override FeedIterator GetItemQueryStreamIterator(string? queryText = null, string? continuationToken = null, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();

    public override FeedIterator GetItemQueryStreamIterator(FeedRange feedRange, QueryDefinition queryDefinition, string continuationToken, QueryRequestOptions? requestOptions = null) => throw new NotSupportedException();

    public override Task<ItemResponse<T>> PatchItemAsync<T>(string id, PartitionKey partitionKey, IReadOnlyList<PatchOperation> patchOperations, PatchItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> PatchItemStreamAsync(string id, PartitionKey partitionKey, IReadOnlyList<PatchOperation> patchOperations, PatchItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ContainerResponse> ReadContainerAsync(ContainerRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> ReadContainerStreamAsync(ContainerRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> ReadItemStreamAsync(string id, PartitionKey partitionKey, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<FeedResponse<T>> ReadManyItemsAsync<T>(IReadOnlyList<(string id, PartitionKey partitionKey)> items, ReadManyRequestOptions? readManyRequestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> ReadManyItemsStreamAsync(IReadOnlyList<(string id, PartitionKey partitionKey)> items, ReadManyRequestOptions? readManyRequestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<int?> ReadThroughputAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ThroughputResponse> ReadThroughputAsync(RequestOptions requestOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ContainerResponse> ReplaceContainerAsync(ContainerProperties containerProperties, ContainerRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> ReplaceContainerStreamAsync(ContainerProperties containerProperties, ContainerRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ItemResponse<T>> ReplaceItemAsync<T>(T item, string id, PartitionKey? partitionKey = null, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> ReplaceItemStreamAsync(Stream streamPayload, string id, PartitionKey partitionKey, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ThroughputResponse> ReplaceThroughputAsync(int throughput, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ThroughputResponse> ReplaceThroughputAsync(ThroughputProperties throughputProperties, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ItemResponse<T>> UpsertItemAsync<T>(T item, PartitionKey? partitionKey = null, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public override Task<ResponseMessage> UpsertItemStreamAsync(Stream streamPayload, PartitionKey partitionKey, ItemRequestOptions? requestOptions = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}