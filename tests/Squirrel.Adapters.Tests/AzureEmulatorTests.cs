using System.Text.Json;
using Azure.Storage.Queues;
using Microsoft.Azure.Cosmos;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>A new database and items container (partition key /id) on the Cosmos emulator, for one test class.</summary>
public sealed class CosmosEmulatorContainer : IAsyncLifetime
{
    public Container Container { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var options = CosmosCaptureStore.ClientOptions("Gateway");
        // The emulator runs on a random host port, so the SDK must not follow the endpoints the emulator advertises.
        options.LimitToEndpoint = true;
        var client = new CosmosClient(await TestServers.CosmosConnectionStringAsync(), options);
        Database database = await client.CreateDatabaseAsync("test-" + Guid.NewGuid().ToString("N"));
        Container = await database.CreateContainerAsync("items", "/id");
    }

    public async Task DeleteAllItemsAsync()
    {
        using var ids = Container.GetItemQueryIterator<JsonElement>("SELECT c.id FROM c");
        while (ids.HasMoreResults)
        {
            foreach (var item in await ids.ReadNextAsync())
            {
                var id = item.GetProperty("id").GetString()!;
                await Container.DeleteItemAsync<JsonElement>(id, new PartitionKey(id));
            }
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[Trait("Backend", "AzureEmulators")]
public class CosmosCaptureStoreTests(CosmosEmulatorContainer emulator) : CaptureStoreContract, IClassFixture<CosmosEmulatorContainer>
{
    private const string PageSizeIgnored =
        "The Cosmos vNext emulator ignores the page size for ORDER BY queries and returns no continuation token, so paging cannot run on it. Check paging on real Cosmos.";

    protected override async Task<ICaptureStore> EmptyStoreAsync()
    {
        await emulator.DeleteAllItemsAsync();
        return new CosmosCaptureStore(emulator.Container);
    }

    // A document of the release before v2: no tags, archivedAt or updatedAt properties.
    protected override Task StoreV1ItemAsync(ICaptureStore store, string id, string capturedAt) =>
        emulator.Container.CreateItemAsync(
            new
            {
                id,
                schemaVersion = 1,
                url = "https://example.com/" + id,
                title = (string?)null,
                text = (string?)null,
                note = (string?)null,
                sourceType = "web",
                status = "captured",
                capturedAt,
                receivedAt = "2026-11-28T00:00:00.000Z",
                client = "pwa/1",
                summary = (string?)null,
                steps = Array.Empty<object>(),
            },
            new PartitionKey(id));

    [Fact(Skip = PageSizeIgnored)]
    public override Task Pages_cover_every_item_once_in_order_also_with_equal_captured_at_and_filters() => Task.CompletedTask;

    [Fact(Skip = PageSizeIgnored)]
    public override Task A_new_item_does_not_shift_the_next_page() => Task.CompletedTask;

    // The Cosmos store keeps the service's native continuation token and never binds it to a filter set, so it does
    // not have to reject a token from a different one (docs/capture-contract.md, GET /api/captures).
    [Fact(Skip = "The Cosmos store keeps the service's native continuation token and never binds it to a filter set.")]
    public override Task A_token_from_a_different_filter_set_throws_invalid_continuation_token() => Task.CompletedTask;

    // The Cosmos store pages with the service's native continuation token, not a keyset token, so keyset timestamp
    // handling (#450, finding 1) does not apply to it.
    [Fact(Skip = "The Cosmos store pages with the service's native continuation token, not a keyset token, so keyset timestamp handling does not apply.")]
    public override Task A_token_with_a_non_zero_utc_offset_timestamp_pages_from_the_same_instant() => Task.CompletedTask;
}

[Trait("Backend", "AzureEmulators")]
public class StorageProcessingQueueContractTests : ProcessingQueueContract
{
    private QueueClient poison = null!;

    protected override async Task<IProcessingQueue> EmptyQueueAsync()
    {
        var connectionString = await TestServers.AzuriteConnectionStringAsync();
        var options = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.None };
        var name = "q" + Guid.NewGuid().ToString("N");
        var queue = new QueueClient(connectionString, name, options);
        poison = new QueueClient(connectionString, name + "-poison", options);
        await queue.CreateAsync();
        await poison.CreateAsync();
        return new StorageProcessingQueue(queue, poison);
    }

    protected override async Task<IReadOnlyList<ProcessingMessage>> PoisonMessagesAsync() =>
        (await poison.PeekMessagesAsync(32)).Value.Select(m => JsonSerializer.Deserialize<ProcessingMessage>(m.MessageText, SquirrelJson.Options)!).ToList();
}
