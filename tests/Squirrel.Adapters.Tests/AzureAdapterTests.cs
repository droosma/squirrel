using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

public class StorageProcessingQueueTests
{
    private sealed class RecordingQueueClient : QueueClient
    {
        public List<(string Text, TimeSpan? Visibility, TimeSpan? Ttl)> Sent { get; } = [];

        public override Task<Response<SendReceipt>> SendMessageAsync(string messageText, TimeSpan? visibilityTimeout = null, TimeSpan? timeToLive = null, CancellationToken cancellationToken = default)
        {
            Sent.Add((messageText, visibilityTimeout, timeToLive));
            return Task.FromResult<Response<SendReceipt>>(null!);
        }
    }

    [Fact]
    public async Task Sends_plain_camel_case_json_that_never_expires()
    {
        var client = new RecordingQueueClient();

        await new StorageProcessingQueue(client, new RecordingQueueClient()).EnqueueAsync(new ProcessingMessage("abc", "captured"), CancellationToken.None);

        var sent = Assert.Single(client.Sent);
        Assert.Equal("""{"itemId":"abc","reason":"captured"}""", sent.Text);
        Assert.Null(sent.Visibility);
        Assert.Equal(TimeSpan.FromSeconds(-1), sent.Ttl);
    }

    [Fact]
    public async Task Sends_from_step_only_when_it_is_set()
    {
        var client = new RecordingQueueClient();

        await new StorageProcessingQueue(client, new RecordingQueueClient())
            .EnqueueAsync(new ProcessingMessage("abc", "reprocess", "summarise"), CancellationToken.None);

        Assert.Equal("""{"itemId":"abc","reason":"reprocess","fromStep":"summarise"}""", Assert.Single(client.Sent).Text);
    }
}

public class CosmosCaptureStoreOptionsTests
{
    [Theory]
    [InlineData(null, Microsoft.Azure.Cosmos.ConnectionMode.Direct)]
    [InlineData("", Microsoft.Azure.Cosmos.ConnectionMode.Direct)]
    [InlineData("Gateway", Microsoft.Azure.Cosmos.ConnectionMode.Gateway)]
    [InlineData("gateway", Microsoft.Azure.Cosmos.ConnectionMode.Gateway)]
    [InlineData("Direct", Microsoft.Azure.Cosmos.ConnectionMode.Direct)]
    public void Connection_mode_defaults_to_direct(string? setting, Microsoft.Azure.Cosmos.ConnectionMode expected)
    {
        var options = CosmosCaptureStore.ClientOptions(setting);
        Assert.Equal(expected, options.ConnectionMode);
        Assert.Same(SquirrelJson.Options, options.UseSystemTextJsonSerializerWithOptions);
    }

    [Fact]
    public void Unknown_connection_mode_fails()
    {
        Assert.Throws<ArgumentException>(() => CosmosCaptureStore.ClientOptions("Tcp"));
    }
}

public class CosmosCaptureStoreQueryTests
{
    private const string NotArchived = "(NOT IS_DEFINED(c.archivedAt) OR IS_NULL(c.archivedAt))";

    /// <summary>The query scope of these tests; the owner filter is always in the query (D97, D98).</summary>
    private static readonly OwnerScope Scope = new(new ItemOwner("github", "1"), IncludeUnowned: true);

    private static Dictionary<string, object> OwnerParameters() =>
        new() { ["@ownerProvider"] = "github", ["@ownerUserId"] = "1", ["@includeUnowned"] = true };

    private static Dictionary<string, object> With(Dictionary<string, object> owner, params (string, object)[] others)
    {
        var all = new Dictionary<string, object>(owner);
        foreach (var (name, value) in others)
        {
            all[name] = value;
        }

        return all;
    }

    private static Dictionary<string, object> Parameters(Microsoft.Azure.Cosmos.QueryDefinition definition) =>
        definition.GetQueryParameters().ToDictionary(p => p.Name, p => p.Value);

    [Fact]
    public void Default_query_hides_archived_items_and_orders_by_captured_at_descending()
    {
        var definition = CosmosCaptureStore.BuildQuery(Scope, new CaptureQuery([], [], null, 50));
        Assert.Equal($"SELECT {CosmosCaptureStore.ListFields} FROM c WHERE ({CosmosCaptureStore.OwnerClause}) AND {NotArchived} ORDER BY c.capturedAt DESC", definition.QueryText);
        Assert.Equal(OwnerParameters(), Parameters(definition));
    }

    [Fact]
    public void Archived_all_has_no_other_filter()
    {
        var definition = CosmosCaptureStore.BuildQuery(Scope, new CaptureQuery([], [], null, 50) { Archived = ArchivedFilter.All });
        Assert.Equal($"SELECT {CosmosCaptureStore.ListFields} FROM c WHERE ({CosmosCaptureStore.OwnerClause}) ORDER BY c.capturedAt DESC", definition.QueryText);
    }

    [Fact]
    public void Archived_true_needs_a_string_archived_at()
    {
        var definition = CosmosCaptureStore.BuildQuery(Scope, new CaptureQuery([], [], null, 50) { Archived = ArchivedFilter.Archived });
        Assert.Equal($"SELECT {CosmosCaptureStore.ListFields} FROM c WHERE ({CosmosCaptureStore.OwnerClause}) AND IS_STRING(c.archivedAt) ORDER BY c.capturedAt DESC", definition.QueryText);
    }

    [Fact]
    public void Status_and_source_type_filters_use_parameters_and_combine_with_and()
    {
        var definition = CosmosCaptureStore.BuildQuery(Scope, new CaptureQuery(["failed"], ["web"], null, 50) { Archived = ArchivedFilter.All });
        Assert.Equal($"SELECT {CosmosCaptureStore.ListFields} FROM c WHERE ({CosmosCaptureStore.OwnerClause}) AND ARRAY_CONTAINS(@statuses, c.status) AND ARRAY_CONTAINS(@sourceTypes, c.sourceType) ORDER BY c.capturedAt DESC", definition.QueryText);
        Assert.Equal(With(OwnerParameters(), ("@statuses", new[] { "failed" }), ("@sourceTypes", new[] { "web" })), Parameters(definition));
    }

    [Fact]
    public void Terms_tags_and_untagged_use_one_clause_each()
    {
        var definition = CosmosCaptureStore.BuildQuery(Scope, new CaptureQuery([], [], null, 50) { Terms = ["a", "b"], Tags = ["x", "y"], Untagged = true });
        Assert.Equal(
            $"SELECT {CosmosCaptureStore.ListFields} FROM c WHERE "
            + "(" + CosmosCaptureStore.OwnerClause + ")" + " AND "
            + "(CONTAINS(c.note, @q0, true) OR CONTAINS(c.title, @q0, true) OR CONTAINS(c.displayTitle, @q0, true) OR CONTAINS(c.url, @q0, true) OR CONTAINS(c.summary, @q0, true) OR EXISTS(SELECT VALUE t FROM t IN c.tags WHERE CONTAINS(t, @q0, true))) AND "
            + "(CONTAINS(c.note, @q1, true) OR CONTAINS(c.title, @q1, true) OR CONTAINS(c.displayTitle, @q1, true) OR CONTAINS(c.url, @q1, true) OR CONTAINS(c.summary, @q1, true) OR EXISTS(SELECT VALUE t FROM t IN c.tags WHERE CONTAINS(t, @q1, true))) AND "
            + "ARRAY_CONTAINS(c.tags, @tag0) AND ARRAY_CONTAINS(c.tags, @tag1) AND "
            + "(NOT IS_DEFINED(c.tags) OR ARRAY_LENGTH(c.tags) = 0) AND "
            + NotArchived
            + " ORDER BY c.capturedAt DESC",
            definition.QueryText);
        Assert.Equal(With(OwnerParameters(), ("@q0", "a"), ("@q1", "b"), ("@tag0", "x"), ("@tag1", "y")), Parameters(definition));
    }

    [Fact]
    public void The_owner_filter_is_always_in_the_query_and_its_three_values_are_parameters()
    {
        var definition = CosmosCaptureStore.BuildQuery(new OwnerScope(new ItemOwner("github", "1"), IncludeUnowned: false), new CaptureQuery([], [], null, 50) { Archived = ArchivedFilter.All });
        Assert.Equal($"SELECT {CosmosCaptureStore.ListFields} FROM c WHERE ({CosmosCaptureStore.OwnerClause}) ORDER BY c.capturedAt DESC", definition.QueryText);
        Assert.Equal(new Dictionary<string, object> { ["@ownerProvider"] = "github", ["@ownerUserId"] = "1", ["@includeUnowned"] = false }, Parameters(definition));
    }
}
