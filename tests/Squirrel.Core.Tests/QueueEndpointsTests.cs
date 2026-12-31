using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The reading queue routes and the queue writes of capture and archive (capture contract v10).</summary>
public class QueueEndpointsTests
{
    private static readonly CallerIdentity A = new("github", "11111111", "instance owner");
    private static readonly CallerIdentity B = new("github", "22222222", "second user");
    private static readonly ItemOwner OwnerA = new("github", "11111111");

    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue processing = new();
    private readonly FakeReadingQueueStore queue;
    private readonly ListLogger<CaptureService> logger = new();
    private readonly CaptureEndpoints captures;
    private readonly QueueEndpoints endpoints;

    public QueueEndpointsTests()
    {
        queue = new FakeReadingQueueStore(store, processing);
        var allowList = AllowList.Parse("github:11111111,github:22222222");
        var owners = OwnerPolicy.FromConfiguration("github:11111111", null);
        var service = new CaptureService(store, processing, new FixedTimeProvider(DateTimeOffset.UnixEpoch), logger, store, queue, store);
        captures = new CaptureEndpoints(service, allowList, owners, new ListLogger<CaptureEndpoints>());
        endpoints = new QueueEndpoints(queue, store, allowList, owners, new ListLogger<QueueEndpoints>(), store);
    }

    /// <summary>One entry per owner and item; lists unread entries of existing items and records the queries.</summary>
    private sealed class FakeReadingQueueStore(InMemoryCaptureStore items, FakeProcessingQueue processing) : IReadingQueueStore
    {
        /// <summary>The value is true when the entry is done.</summary>
        public Dictionary<(ItemOwner Owner, string ItemId), bool> Entries { get; } = [];

        public List<(ItemOwner Owner, QueueQuery Query)> Queries { get; } = [];

        /// <summary>The number of pipeline messages at the time of each add.</summary>
        public List<int> MessagesAtAdd { get; } = [];

        public Exception? FailAddWith { get; set; }

        public Task<bool> AddAsync(ItemOwner owner, string itemId, CancellationToken ct)
        {
            MessagesAtAdd.Add(processing.Messages.Count);
            ct.ThrowIfCancellationRequested();
            if (FailAddWith is not null)
            {
                throw FailAddWith;
            }

            if (!items.Items.ContainsKey(itemId))
            {
                return Task.FromResult(false);
            }

            Entries[(owner, itemId)] = false;
            return Task.FromResult(true);
        }

        public Task<bool> AddIfMissingAsync(ItemOwner owner, string itemId, CancellationToken ct) =>
            FailAddWith is not null ? throw FailAddWith : Task.FromResult(items.Items.ContainsKey(itemId) && Entries.TryAdd((owner, itemId), false));

        public Task<bool> MarkDoneAsync(ItemOwner owner, string itemId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var unread = Entries.TryGetValue((owner, itemId), out var done) && !done;
            if (unread)
            {
                Entries[(owner, itemId)] = true;
            }

            return Task.FromResult(unread);
        }

        public Task<QueuePage> ListAsync(ItemOwner owner, QueueQuery query, CancellationToken ct)
        {
            Queries.Add((owner, query));
            if (query.ContinuationToken is not null)
            {
                throw new InvalidContinuationTokenException();
            }

            var views = Entries.Where(e => e.Key.Owner == owner && !e.Value && items.Items.ContainsKey(e.Key.ItemId))
                .Select(e => new QueueEntryView(e.Key.ItemId, null, null, "web", null, [], "2026-12-01T00:00:00.000Z", null))
                .ToList();
            return Task.FromResult(new QueuePage(views, null, views.Count));
        }

        public Dictionary<string, ReadingEstimate> Estimates { get; } = [];

        public Task<IReadOnlyDictionary<string, QueueState>> StatesAsync(ItemOwner owner, IReadOnlyCollection<string> itemIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, QueueState>>(new Dictionary<string, QueueState>());

        public Task<int> SetEstimateAsync(string itemId, ReadingEstimate estimate, CancellationToken ct)
        {
            if (FailEstimateWith is not null)
            {
                throw FailEstimateWith;
            }

            Estimates[itemId] = estimate;
            return Task.FromResult(1);
        }

        public Exception? FailEstimateWith { get; set; }
    }

    private static string Body(string id, string extra = "", int version = 2) =>
        $$"""{"schemaVersion":{{version}},"id":"{{id}}","url":"https://example.com/a","capturedAt":"2026-12-01T00:00:00Z","client":"pwa/1"{{extra}}}""";

    private async Task<string> Capture(CallerIdentity caller, string extra = "", int version = 2)
    {
        var id = Guid.NewGuid().ToString();
        Assert.Equal(201, (await captures.PostAsync(caller, Body(id, extra, version), default)).StatusCode);
        return id;
    }

    private Task<EndpointResult> List(CallerIdentity? caller, params (string Name, string Value)[] query) =>
        endpoints.ListAsync(caller, name => query.Where(p => p.Name == name).Select(p => p.Value).ToArray(), default);

    private async Task<string[]> Ids(CallerIdentity caller) =>
        ((QueuePage)(await List(caller)).Body!).Items.Select(i => i.Id).ToArray();

    private static string Code(EndpointResult result) => Assert.IsType<ErrorResponse>(result.Body).Error;

    [Theory]
    [InlineData("", 2)]
    [InlineData(""","queue":true""", 2)]
    [InlineData(""","queue":null""", 2)]
    [InlineData("", 1)]
    public async Task A_capture_is_queued_for_the_caller_before_the_pipeline_message(string extra, int version)
    {
        var id = await Capture(B, extra, version);

        Assert.Equal([id], await Ids(B));
        Assert.Empty(await Ids(A));
        Assert.Equal([0], queue.MessagesAtAdd);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_capture_with_queue_false_is_not_queued(int version)
    {
        await Capture(A, ""","queue":false""", version);

        Assert.Empty(queue.Entries);
    }

    [Fact]
    public async Task A_queue_value_of_another_type_gives_400_invalid_body()
    {
        var result = await captures.PostAsync(A, Body(Guid.NewGuid().ToString(), ""","queue":"false" """), default);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-body", Code(result));
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task A_retry_with_the_same_id_keeps_one_entry_and_does_not_make_a_done_entry_unread()
    {
        var id = await Capture(A);
        Assert.Equal(204, (await endpoints.DoneAsync(A, id, default)).StatusCode);

        Assert.Equal(200, (await captures.PostAsync(A, Body(id), default)).StatusCode);

        Assert.True(Assert.Single(queue.Entries).Value);
    }

    [Fact]
    public async Task A_failed_queue_write_is_logged_and_the_capture_still_gives_201_and_runs()
    {
        queue.FailAddWith = new InvalidOperationException("down");

        await Capture(A);

        Assert.Single(processing.Messages);
        Assert.Equal(LogLevel.Error, Assert.Single(logger.Entries).Level);
    }

    [Fact]
    public async Task A_retry_after_a_failed_queue_write_adds_the_entry()
    {
        var id = Guid.NewGuid().ToString();
        queue.FailAddWith = new InvalidOperationException("down");
        Assert.Equal(201, (await captures.PostAsync(A, Body(id), default)).StatusCode);
        Assert.Empty(await Ids(A));
        queue.FailAddWith = null;

        Assert.Equal(200, (await captures.PostAsync(A, Body(id), default)).StatusCode);

        Assert.Equal([id], await Ids(A));
    }

    [Fact]
    public async Task A_failed_queue_write_on_a_retry_is_logged_and_still_gives_200()
    {
        var id = await Capture(A);
        queue.FailAddWith = new InvalidOperationException("down");

        Assert.Equal(200, (await captures.PostAsync(A, Body(id), default)).StatusCode);

        Assert.Equal(LogLevel.Error, Assert.Single(logger.Entries).Level);
    }

    [Fact]
    public async Task A_retry_with_queue_false_adds_no_entry()
    {
        var id = Guid.NewGuid().ToString();
        await captures.PostAsync(A, Body(id, ""","queue":false"""), default);

        await captures.PostAsync(A, Body(id, ""","queue":false"""), default);

        Assert.Empty(await Ids(A));
    }

    [Fact]
    public async Task A_client_that_disconnects_after_the_item_is_stored_still_gets_the_entry()
    {
        var id = Guid.NewGuid().ToString();

        await captures.PostAsync(A, Body(id), new CancellationToken(canceled: true));

        Assert.Equal([id], await Ids(A));
    }

    [Fact]
    public async Task Archive_marks_done_also_when_the_item_was_already_archived_and_unarchive_does_not_queue_again()
    {
        var id = await Capture(A);
        await captures.PatchAsync(A, id, """{"note":"n","archived":false}""", default);
        Assert.Equal([id], await Ids(A));

        await captures.PatchAsync(A, id, """{"archived":true}""", default);
        Assert.Empty(await Ids(A));

        await captures.PatchAsync(A, id, """{"archived":false}""", default);
        Assert.Empty(await Ids(A));

        await captures.PatchAsync(A, id, """{"archived":true}""", default);
        Assert.Equal(204, (await endpoints.AddAsync(A, id, default)).StatusCode);
        await captures.PatchAsync(A, id, """{"archived":true}""", default);
        Assert.Empty(await Ids(A));
    }

    [Fact]
    public async Task A_client_that_disconnects_after_the_item_is_archived_still_gets_the_entry_done()
    {
        var id = await Capture(A);

        await captures.PatchAsync(A, id, """{"archived":true}""", new CancellationToken(canceled: true));

        Assert.Empty(await Ids(A));
    }

    [Fact]
    public async Task A_deleted_item_is_gone_from_the_queue()
    {
        var id = await Capture(A);

        await captures.DeleteAsync(A, id, default);

        Assert.Empty(await Ids(A));
        Assert.Equal(404, (await endpoints.AddAsync(A, id, default)).StatusCode);
    }

    [Fact]
    public async Task Add_and_done_give_204_and_a_second_done_404()
    {
        var id = await Capture(A, ""","queue":false""");

        Assert.Equal(new EndpointResult(204, null), await endpoints.AddAsync(A, id, default));
        Assert.Equal([id], await Ids(A));
        Assert.Equal(new EndpointResult(204, null), await endpoints.DoneAsync(A, id, default));
        var again = await endpoints.DoneAsync(A, id, default);

        Assert.Equal(404, again.StatusCode);
        Assert.Equal("not-found", Code(again));
    }

    [Fact]
    public async Task A_cannot_add_or_finish_the_item_of_B()
    {
        var id = await Capture(B);
        queue.MessagesAtAdd.Clear();

        var add = await endpoints.AddAsync(A, id, default);
        var done = await endpoints.DoneAsync(A, id, default);
        await captures.PatchAsync(A, id, """{"archived":true}""", default);

        Assert.Equal((404, "not-found"), (add.StatusCode, Code(add)));
        Assert.Equal((404, "not-found"), (done.StatusCode, Code(done)));
        Assert.Empty(queue.MessagesAtAdd);
        Assert.False(Assert.Single(queue.Entries).Value);
    }

    /// <summary>A capture with 2300 characters of page text, that is 100 seconds of reading.</summary>
    private async Task<string> CaptureWithText(string status, string extra = "")
    {
        var id = await Capture(A, extra);
        Assert.True(await store.SaveAsync(id, Artifacts.Text, new string('x', 2300), default));
        await store.UpdatePipelineAsync(id, item => item with { Status = status }, default);
        return id;
    }

    [Theory]
    [InlineData(CaptureStatus.Summarised)]
    [InlineData(CaptureStatus.Failed)]
    public async Task Adding_a_settled_item_writes_its_estimate(string status)
    {
        var id = await CaptureWithText(status, ""","queue":false""");

        Assert.Equal(204, (await endpoints.AddAsync(A, id, default)).StatusCode);

        Assert.Equal(new ReadingEstimate(100, "read"), queue.Estimates[id]);
    }

    [Theory]
    [InlineData(CaptureStatus.Captured)]
    [InlineData(CaptureStatus.Processing)]
    public async Task Adding_an_item_that_is_not_settled_writes_no_estimate(string status)
    {
        var id = await CaptureWithText(status);

        Assert.Equal(204, (await endpoints.AddAsync(A, id, default)).StatusCode);

        Assert.Empty(queue.Estimates);
    }

    [Fact]
    public async Task Adding_a_settled_item_with_nothing_to_measure_writes_no_estimate()
    {
        var id = await Capture(A);
        await store.UpdatePipelineAsync(id, item => item with { Status = CaptureStatus.Summarised }, default);

        Assert.Equal(204, (await endpoints.AddAsync(A, id, default)).StatusCode);

        Assert.Empty(queue.Estimates);
    }

    [Fact]
    public async Task A_failed_estimate_write_does_not_fail_the_add()
    {
        var id = await CaptureWithText(CaptureStatus.Summarised);
        queue.FailEstimateWith = new InvalidOperationException("down");

        Assert.Equal(204, (await endpoints.AddAsync(A, id, default)).StatusCode);
    }

    [Fact]
    public async Task A_retry_that_adds_the_entry_of_a_settled_item_writes_its_estimate()
    {
        var id = await CaptureWithText(CaptureStatus.Summarised, ""","queue":false""");

        Assert.Equal(200, (await captures.PostAsync(A, Body(id), default)).StatusCode);

        Assert.Equal(new ReadingEstimate(100, "read"), queue.Estimates[id]);
    }

    [Fact]
    public async Task A_retry_that_finds_the_entry_writes_no_estimate()
    {
        var id = await CaptureWithText(CaptureStatus.Summarised);

        Assert.Equal(200, (await captures.PostAsync(A, Body(id), default)).StatusCode);

        Assert.Empty(queue.Estimates);
    }

    [Fact]
    public async Task No_login_gives_401_and_an_unlisted_user_403_on_every_route()
    {
        var stranger = new CallerIdentity("github", "3", null);
        foreach (var (caller, status) in new[] { ((CallerIdentity?)null, 401), (stranger, 403) })
        {
            Assert.Equal(new EndpointResult(status, null), await List(caller));
            Assert.Equal(new EndpointResult(status, null), await endpoints.AddAsync(caller, "x", default));
            Assert.Equal(new EndpointResult(status, null), await endpoints.DoneAsync(caller, "x", default));
        }

        Assert.Empty(queue.Queries);
    }

    [Fact]
    public async Task The_list_passes_the_defaults_and_reads_empty_values_as_absent()
    {
        await List(A, ("sort", ""), ("topic", ""), ("pageSize", ""), ("continuationToken", ""));

        Assert.Equal((OwnerA, new QueueQuery("newest", null, null, null, 50)), Assert.Single(queue.Queries));
    }

    [Theory]
    [InlineData("101", 100)]
    [InlineData("99999999999999999999", 100)]
    [InlineData("7", 7)]
    public async Task The_list_passes_the_filters_and_caps_the_page_size(string pageSize, int expected)
    {
        await List(A, ("sort", "oldest"), ("topic", "t\u00001"), ("tag", "#My Tag"), ("pageSize", pageSize));

        Assert.Equal(new QueueQuery("oldest", "t1", "my-tag", null, expected), Assert.Single(queue.Queries).Query);
    }

    [Theory]
    [InlineData("sort", "sideways", "invalid-filter")]
    [InlineData("tag", "", "invalid-filter")]
    [InlineData("tag", "!!", "invalid-filter")]
    [InlineData("pageSize", "0", "invalid-page-size")]
    [InlineData("pageSize", "-1", "invalid-page-size")]
    [InlineData("pageSize", "abc", "invalid-page-size")]
    [InlineData("continuationToken", "nope", "invalid-continuation-token")]
    public async Task An_invalid_parameter_gives_400(string name, string value, string code)
    {
        var result = await List(A, (name, value));

        Assert.Equal(400, result.StatusCode);
        Assert.Equal(code, Code(result));
    }

    [Fact]
    public async Task A_second_tag_gives_400_invalid_filter()
    {
        var result = await List(A, ("tag", "a"), ("tag", "b"));

        Assert.Equal((400, "invalid-filter"), (result.StatusCode, Code(result)));
    }

    [Fact]
    public async Task The_response_has_the_contract_shape()
    {
        await Capture(A);

        var json = JsonSerializer.SerializeToElement((await List(A)).Body, SquirrelJson.Options);

        Assert.Equal(["items", "continuationToken", "unreadCount"], json.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["id", "title", "displayTitle", "sourceType", "summary", "tags", "queuedAt", "estimate", "hasText"],
            json.GetProperty("items")[0].EnumerateObject().Select(p => p.Name));
    }
}
