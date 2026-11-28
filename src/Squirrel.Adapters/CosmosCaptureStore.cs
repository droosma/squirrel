using System.Net;
using Microsoft.Azure.Cosmos;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>CaptureStore adapter: Cosmos DB for NoSQL, one document per item, partition key /id.</summary>
public sealed class CosmosCaptureStore(Container container) : ICaptureStore
{
    /// <summary>Direct mode unless <paramref name="connectionMode"/> is set. The Linux (vNext) emulator supports only "Gateway".</summary>
    public static CosmosClientOptions ClientOptions(string? connectionMode) => new()
    {
        UseSystemTextJsonSerializerWithOptions = SquirrelJson.Options,
        ConnectionMode = string.IsNullOrEmpty(connectionMode) ? ConnectionMode.Direct : Enum.Parse<ConnectionMode>(connectionMode, ignoreCase: true),
    };

    public async Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        try
        {
            await container.CreateItemAsync(item, new PartitionKey(item.Id), cancellationToken: cancellationToken);
            return new CreateResult(true, item.Status);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var existing = await container.ReadItemAsync<CaptureItem>(item.Id, new PartitionKey(item.Id), cancellationToken: cancellationToken);
            return new CreateResult(false, existing.Resource.Status);
        }
    }

    public async Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken)
    {
        using var iterator = container.GetItemQueryIterator<CaptureItem>(
            BuildQuery(query),
            query.ContinuationToken,
            new QueryRequestOptions { MaxItemCount = query.PageSize });
        if (!iterator.HasMoreResults)
        {
            return new CapturePage([], null);
        }

        try
        {
            var page = await iterator.ReadNextAsync(cancellationToken);
            return new CapturePage(page.ToList(), page.ContinuationToken);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && query.ContinuationToken is not null)
        {
            // The query text is ours, so a 400 with a token comes from the token (the SDK: substatus 20007, malformed continuation token).
            throw new InvalidContinuationTokenException(ex);
        }
    }

    public static QueryDefinition BuildQuery(CaptureQuery query)
    {
        var filters = new List<string>();
        if (query.Status is not null)
        {
            filters.Add("c.status = @status");
        }

        if (query.SourceType is not null)
        {
            filters.Add("c.sourceType = @sourceType");
        }

        var where = filters.Count == 0 ? "" : " WHERE " + string.Join(" AND ", filters);
        var definition = new QueryDefinition($"SELECT * FROM c{where} ORDER BY c.capturedAt DESC");
        if (query.Status is not null)
        {
            definition = definition.WithParameter("@status", query.Status);
        }

        if (query.SourceType is not null)
        {
            definition = definition.WithParameter("@sourceType", query.SourceType);
        }

        return definition;
    }
}
