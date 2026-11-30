using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureServiceTests
{
    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue queue = new();
    private readonly ListLogger<CaptureService> logger = new();
    private readonly CaptureService service;

    public CaptureServiceTests()
    {
        service = new CaptureService(store, queue, new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero)), logger);
    }

    [Fact]
    public async Task New_item_is_stored_then_queued_and_reported_created()
    {
        var result = await service.CaptureAsync(CaptureValidatorTests.Valid(), CancellationToken.None);

        Assert.Equal(CaptureOutcome.Created, result.Outcome);
        Assert.Equal(new CaptureResponse(CaptureValidatorTests.Id, "captured"), result.Response);
        Assert.Null(result.Error);
        var stored = Assert.Single(store.Items.Values);
        Assert.Equal("captured", stored.Status);
        Assert.Equal("2026-11-27T21:00:00.000Z", stored.ReceivedAt);
        Assert.Equal(new ProcessingMessage(CaptureValidatorTests.Id, "captured"), Assert.Single(queue.Messages));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Duplicate_id_returns_existing_status_and_does_not_enqueue()
    {
        await service.CaptureAsync(CaptureValidatorTests.Valid(), CancellationToken.None);
        store.Items[CaptureValidatorTests.Id] = store.Items[CaptureValidatorTests.Id] with { Status = "summarised" };
        queue.Messages.Clear();

        var result = await service.CaptureAsync(CaptureValidatorTests.Valid() with { Note = "changed" }, CancellationToken.None);

        Assert.Equal(CaptureOutcome.Existing, result.Outcome);
        Assert.Equal(new CaptureResponse(CaptureValidatorTests.Id, "summarised"), result.Response);
        Assert.Empty(queue.Messages);
        Assert.Equal("my note", store.Items[CaptureValidatorTests.Id].Note);
    }

    [Fact]
    public async Task Enqueue_failure_still_reports_created_and_logs_an_error()
    {
        var failure = new InvalidOperationException("queue down");
        queue.FailWith = failure;

        var result = await service.CaptureAsync(CaptureValidatorTests.Valid(), CancellationToken.None);

        Assert.Equal(CaptureOutcome.Created, result.Outcome);
        Assert.Equal(new CaptureResponse(CaptureValidatorTests.Id, "captured"), result.Response);
        Assert.Single(store.Items);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(failure, entry.Exception);
        Assert.Contains(CaptureValidatorTests.Id, entry.Message);
    }

    [Fact]
    public async Task Invalid_request_stores_and_queues_nothing()
    {
        var result = await service.CaptureAsync(CaptureValidatorTests.Valid() with { SchemaVersion = 3 }, CancellationToken.None);

        Assert.Equal(CaptureOutcome.Invalid, result.Outcome);
        Assert.Null(result.Response);
        Assert.Equal("unsupported-schema-version", result.Error!.Error);
        Assert.Empty(store.Items);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task List_returns_the_store_page_and_token()
    {
        foreach (var (id, at) in new[] { ("00000000-0000-0000-0000-000000000001", "2026-11-01T00:00:00Z"), ("00000000-0000-0000-0000-000000000002", "2026-11-03T00:00:00Z"), ("00000000-0000-0000-0000-000000000003", "2026-11-02T00:00:00Z") })
        {
            await service.CaptureAsync(CaptureValidatorTests.Valid() with { Id = id, CapturedAt = at }, CancellationToken.None);
        }

        var first = await service.ListAsync(new CaptureQuery(null, null, null, 2), CancellationToken.None);
        Assert.Equal(["00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000003"], first.Items.Select(i => i.Id));
        Assert.NotNull(first.ContinuationToken);

        var second = await service.ListAsync(new CaptureQuery(null, null, first.ContinuationToken, 2), CancellationToken.None);
        Assert.Equal(["00000000-0000-0000-0000-000000000001"], second.Items.Select(i => i.Id));
        Assert.Null(second.ContinuationToken);
    }
}
