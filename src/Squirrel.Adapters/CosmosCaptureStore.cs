using System.Net;
using Microsoft.Azure.Cosmos;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// CaptureStore adapter: Cosmos DB for NoSQL, one document per item, partition key /id.
/// There is no Cosmos ContentStore yet: large text goes to Blob Storage on Azure (D9), built when the Azure worker is.
/// </summary>
public sealed class CosmosCaptureStore(Container container) : ICaptureStore
{
    /// <summary>
    /// How often a read tries again after another write changed the item between the read and its write or delete.
    /// The pipeline worker and the user can write the same item at the same time, so allow more than a few rounds.
    /// </summary>
    private const int ConflictAttempts = 10;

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
            return new CreateResult(false, existing.Resource.Status, existing.Resource.Owner);
        }
    }

    public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) =>
        ListPageAsync(BuildQuery(scope, query), query, cancellationToken);

    /// <summary>Unscoped worker read: every item that matches the filters, whatever its owner (the sweep, the live progress, the knowledge counts).</summary>
    public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken) =>
        ListPageAsync(BuildQuery(null, query), query, cancellationToken);

    private async Task<CapturePage> ListPageAsync(QueryDefinition definition, CaptureQuery query, CancellationToken cancellationToken)
    {
        using var iterator = container.GetItemQueryIterator<CaptureItem>(
            definition,
            query.ContinuationToken,
            new QueryRequestOptions { MaxItemCount = query.PageSize });
        if (!iterator.HasMoreResults)
        {
            return new CapturePage([], null);
        }

        try
        {
            var page = await iterator.ReadNextAsync(cancellationToken);
            return new CapturePage(page.Select(i => CaptureListItem.From(i.WithV2Defaults())).ToList(), page.ContinuationToken);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && query.ContinuationToken is not null)
        {
            // The query text is ours, so a 400 with a token comes from the token (the SDK: substatus 20007, malformed continuation token).
            throw new InvalidContinuationTokenException(ex);
        }
    }

    public async Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken) => new(
        (await ReadAllAsync<int>(BuildQuery(scope, query, "SELECT VALUE COUNT(1) FROM c", ""), cancellationToken)).Sum(),
        await GroupAsync(scope, "status", query with { Statuses = [] }, cancellationToken),
        await GroupAsync(scope, "sourceType", query with { SourceTypes = [] }, cancellationToken));

    private async Task<Dictionary<string, int>> GroupAsync(OwnerScope scope, string field, CaptureQuery query, CancellationToken cancellationToken) =>
        (await ReadAllAsync<CountRow>(BuildQuery(scope, query, $"SELECT c.{field} AS k, COUNT(1) AS n FROM c", $" GROUP BY c.{field}"), cancellationToken))
        .ToDictionary(x => x.K!, x => x.N);

    private async Task<List<T>> ReadAllAsync<T>(QueryDefinition definition, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        using var iterator = container.GetItemQueryIterator<T>(definition);
        while (iterator.HasMoreResults)
        {
            rows.AddRange(await iterator.ReadNextAsync(cancellationToken));
        }

        return rows;
    }

    public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) =>
        ReplaceAsync(id, current => InScope(current, scope) ? current.WithUserFields(change(current)) : null, cancellationToken);

    public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken) =>
        ReplaceAsync(id, current => current.WithPipelineFields(change(current)), cancellationToken);

    public async Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            return (await container.ReadItemAsync<CaptureItem>(id, new PartitionKey(id), cancellationToken: cancellationToken)).Resource.WithV2Defaults();
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        var item = await GetAsync(id, cancellationToken);
        return item is not null && InScope(item, scope) ? item : null;
    }

    /// <summary>
    /// Read, change, then replace with the read ETag. When another write came in between, read again.
    /// A replace never creates the item, so an item deleted in between stays deleted. A null from <paramref name="change"/>
    /// (the item is out of scope) stores nothing.
    /// </summary>
    private async Task<CaptureItem?> ReplaceAsync(string id, Func<CaptureItem, CaptureItem?> change, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            ItemResponse<CaptureItem> read;
            try
            {
                read = await container.ReadItemAsync<CaptureItem>(id, new PartitionKey(id), cancellationToken: cancellationToken);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var stored = change(read.Resource.WithV2Defaults());
            if (stored is null)
            {
                return null;
            }

            try
            {
                await container.ReplaceItemAsync(stored, id, new PartitionKey(id), new ItemRequestOptions { IfMatchEtag = read.ETag }, cancellationToken);
                return stored;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed && attempt < ConflictAttempts)
            {
                // Another write changed the item after the read: wait a short random time, then read it again.
                await Task.Delay(Random.Shared.Next(5, 20 * attempt), cancellationToken);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Read, then delete with the read ETag. The pipeline keeps writing to an item while it runs, so a write can land between
    /// the read and the delete: on a 412 the store reads again, checks the scope again and retries the conditional delete,
    /// in a bounded loop like <see cref="ReplaceAsync"/>. A delete never removes a version it never read, and a write in
    /// between never turns the delete into a false (a 404 while the item is still there).
    /// </summary>
    public async Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            // Read first: a delete removes only the items of the scope, so another owner's item stays.
            ItemResponse<CaptureItem> read;
            try
            {
                read = await container.ReadItemAsync<CaptureItem>(id, new PartitionKey(id), cancellationToken: cancellationToken);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }

            if (!InScope(read.Resource, scope))
            {
                return false;
            }

            // The ETag of the read makes the delete conditional (the Postgres adapter puts the owner filter in the DELETE itself).
            try
            {
                using var response = await container.DeleteItemStreamAsync(id, new PartitionKey(id), new ItemRequestOptions { IfMatchEtag = read.ETag }, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return false;
                }

                response.EnsureSuccessStatusCode();
                return true;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed && attempt < ConflictAttempts)
            {
                // A write changed the item after the read (a pipeline progress update, a backfill, another owner):
                // wait a short random time, read again, check the scope again and retry, like ReplaceAsync.
                await Task.Delay(Random.Shared.Next(5, 20 * attempt), cancellationToken);
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The owner-backfill (D98). Azure runs no backfill (D101), but the port is the same: at most <paramref name="max"/> items without an
    /// owner get it. Each assign reads the item again and replaces it only while it still has no owner, so two backfills cannot overwrite
    /// each other's work.
    /// </summary>
    public async Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken)
    {
        var assigned = 0;
        using var iterator = container.GetItemQueryIterator<CaptureItem>(
            new QueryDefinition($"SELECT {ListFields} FROM c WHERE NOT IS_DEFINED(c.ownerProvider) OR IS_NULL(c.ownerProvider)"),
            requestOptions: new QueryRequestOptions { MaxItemCount = Math.Max(max, 1) });
        while (assigned < max && iterator.HasMoreResults)
        {
            foreach (var item in await iterator.ReadNextAsync(cancellationToken))
            {
                if (assigned >= max)
                {
                    break;
                }

                try
                {
                    var read = await container.ReadItemAsync<CaptureItem>(item.Id, new PartitionKey(item.Id), cancellationToken: cancellationToken);
                    if (read.Resource.Owner is not null)
                    {
                        continue; // another backfill filled it in between
                    }

                    await container.ReplaceItemAsync(read.Resource with { Owner = owner }, item.Id, new PartitionKey(item.Id), new ItemRequestOptions { IfMatchEtag = read.ETag }, cancellationToken);
                    assigned++;
                }
                catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed)
                {
                    // The item is gone or changed in between: not this job's to assign.
                }
            }
        }

        return assigned;
    }

    /// <summary>
    /// Reads tags, url and updatedAt of the tagged items in the scope and counts them in process: Cosmos cannot group by an array element and the host rule is .NET code.
    /// Fine for one user's items.
    /// </summary>
    public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken) =>
        ReadTagsAsync(WithOwnerParameters(new QueryDefinition($"{TagSelect} AND ({OwnerClause})"), scope), cancellationToken);

    /// <summary>Unscoped worker read: every tag in use across every item, whatever its owner (the summary prompt).</summary>
    public Task<IReadOnlyList<TagSummary>> ListTagsAsync(CancellationToken cancellationToken) =>
        ReadTagsAsync(new QueryDefinition(TagSelect), cancellationToken);

    private const string TagSelect = "SELECT c.tags, c.url, c.updatedAt, c.receivedAt FROM c WHERE ARRAY_LENGTH(c.tags) > 0";

    private async Task<IReadOnlyList<TagSummary>> ReadTagsAsync(QueryDefinition definition, CancellationToken cancellationToken)
    {
        var tagged = new List<(IReadOnlyList<string>, string, string)>();
        using var iterator = container.GetItemQueryIterator<TaggedItem>(definition);
        while (iterator.HasMoreResults)
        {
            foreach (var item in await iterator.ReadNextAsync(cancellationToken))
            {
                tagged.Add((item.Tags, item.Url, item.UpdatedAt ?? item.ReceivedAt));
            }
        }

        return TagStatistics.Summarize(tagged);
    }

    /// <summary>The list projection (contract v3, BUG-9): every field except text and steps.</summary>
    public const string ListFields =
        "c.id, c.schemaVersion, c.url, c.title, c.note, c.sourceType, c.status, c.capturedAt, c.receivedAt, c.client, c.summary, c.tags, c.archivedAt, c.updatedAt, c.links, c.displayTitle, c.progress";

    /// <summary>
    /// The owner filter (D97, D98) as Cosmos SQL: the items of the scope's owner, and, when the scope includes them, the items stored before
    /// ownership with no owner. Items stored before v8 have neither owner field. Its three parameters go in with <see cref="WithOwnerParameters"/>.
    /// The clause holds a top-level OR: every embedding puts it in parentheses, because AND binds tighter than OR.
    /// </summary>
    public const string OwnerClause =
        "(c.ownerProvider = @ownerProvider AND c.ownerUserId = @ownerUserId) OR (@includeUnowned AND (NOT IS_DEFINED(c.ownerProvider) OR IS_NULL(c.ownerProvider)))";

    /// <summary>Adds the three parameters of <see cref="OwnerClause"/> to a query definition.</summary>
    public static QueryDefinition WithOwnerParameters(QueryDefinition definition, OwnerScope scope) => definition
        .WithParameter("@ownerProvider", scope.Owner.Provider)
        .WithParameter("@ownerUserId", scope.Owner.UserId)
        .WithParameter("@includeUnowned", scope.IncludeUnowned);

    public static QueryDefinition BuildQuery(OwnerScope? scope, CaptureQuery query, string? select = null, string orderBy = " ORDER BY c.capturedAt DESC")
    {
        var filters = new List<string>();
        if (scope is { })
        {
            filters.Add($"({OwnerClause})");
        }

        var parameters = new List<(string Name, object Value)>();
        if (query.Statuses.Count > 0)
        {
            filters.Add("ARRAY_CONTAINS(@statuses, c.status)");
            parameters.Add(("@statuses", query.Statuses.ToArray()));
        }

        if (query.SourceTypes.Count > 0)
        {
            filters.Add("ARRAY_CONTAINS(@sourceTypes, c.sourceType)");
            parameters.Add(("@sourceTypes", query.SourceTypes.ToArray()));
        }

        // CONTAINS with true ignores case. A missing note or title gives undefined, which does not match.
        for (var i = 0; i < query.Terms.Count; i++)
        {
            filters.Add($"(CONTAINS(c.note, @q{i}, true) OR CONTAINS(c.title, @q{i}, true) OR CONTAINS(c.displayTitle, @q{i}, true) OR CONTAINS(c.url, @q{i}, true) OR CONTAINS(c.summary, @q{i}, true) OR EXISTS(SELECT VALUE t FROM t IN c.tags WHERE CONTAINS(t, @q{i}, true)))");
            parameters.Add(($"@q{i}", query.Terms[i]));
        }

        for (var i = 0; i < query.Tags.Count; i++)
        {
            filters.Add($"ARRAY_CONTAINS(c.tags, @tag{i})");
            parameters.Add(($"@tag{i}", query.Tags[i]));
        }

        // Items stored before v2 have no tags and no archivedAt.
        if (query.Untagged)
        {
            filters.Add("(NOT IS_DEFINED(c.tags) OR ARRAY_LENGTH(c.tags) = 0)");
        }

        switch (query.Archived)
        {
            case ArchivedFilter.NotArchived:
                filters.Add("(NOT IS_DEFINED(c.archivedAt) OR IS_NULL(c.archivedAt))");
                break;
            case ArchivedFilter.Archived:
                filters.Add("IS_STRING(c.archivedAt)");
                break;
        }

        var where = filters.Count == 0 ? "" : " WHERE " + string.Join(" AND ", filters);
        var definition = parameters.Aggregate(
            new QueryDefinition($"{select ?? $"SELECT {ListFields} FROM c"}{where}{orderBy}"),
            (query, parameter) => query.WithParameter(parameter.Name, parameter.Value));
        return scope is { } owner ? WithOwnerParameters(definition, owner) : definition;
    }

    /// <summary>
    /// The read-time rule (D97, D98): the items of the scope's owner, and, when the scope includes them, the items stored before ownership with no owner.
    /// </summary>
    private static bool InScope(CaptureItem item, OwnerScope scope) =>
        (item.Owner is { } owner && owner == scope.Owner) || (scope.IncludeUnowned && item.Owner is null);

    private sealed record CountRow(string? K, int N);

    private sealed record TaggedItem(IReadOnlyList<string> Tags, string Url, string? UpdatedAt, string ReceivedAt);
}
