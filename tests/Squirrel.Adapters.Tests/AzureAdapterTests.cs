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
    private static Dictionary<string, object> Parameters(Microsoft.Azure.Cosmos.QueryDefinition definition) =>
        definition.GetQueryParameters().ToDictionary(p => p.Name, p => p.Value);

    [Fact]
    public void No_filters_orders_by_captured_at_descending()
    {
        var definition = CosmosCaptureStore.BuildQuery(new CaptureQuery(null, null, null, 50));
        Assert.Equal("SELECT * FROM c ORDER BY c.capturedAt DESC", definition.QueryText);
        Assert.Empty(Parameters(definition));
    }

    [Fact]
    public void Status_filter_uses_a_parameter()
    {
        var definition = CosmosCaptureStore.BuildQuery(new CaptureQuery("captured", null, null, 50));
        Assert.Equal("SELECT * FROM c WHERE c.status = @status ORDER BY c.capturedAt DESC", definition.QueryText);
        Assert.Equal(new Dictionary<string, object> { ["@status"] = "captured" }, Parameters(definition));
    }

    [Fact]
    public void Source_type_filter_uses_a_parameter()
    {
        var definition = CosmosCaptureStore.BuildQuery(new CaptureQuery(null, "github", null, 50));
        Assert.Equal("SELECT * FROM c WHERE c.sourceType = @sourceType ORDER BY c.capturedAt DESC", definition.QueryText);
        Assert.Equal(new Dictionary<string, object> { ["@sourceType"] = "github" }, Parameters(definition));
    }

    [Fact]
    public void Both_filters_are_combined_with_and()
    {
        var definition = CosmosCaptureStore.BuildQuery(new CaptureQuery("failed", "web", null, 50));
        Assert.Equal("SELECT * FROM c WHERE c.status = @status AND c.sourceType = @sourceType ORDER BY c.capturedAt DESC", definition.QueryText);
        Assert.Equal(new Dictionary<string, object> { ["@status"] = "failed", ["@sourceType"] = "web" }, Parameters(definition));
    }
}
