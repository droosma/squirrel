using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Squirrel.Tests;

/// <summary>The reading version of items that are saved already (docs/pipeline-contract.md "Reading version").</summary>
public class ReadingBackfillTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ProcessingMessage Message = new(JobKinds.ReadingBackfill, ProcessingReason.Sweep, Kind: JobKinds.ReadingBackfill);
    private static readonly ReadabilityExtract Extract = new(new ExtractOptions());

    private const string Newer = """{"version":2,"words":0,"blocks":[]}""";

    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue = new();

    private static ReadingBackfillJob Job(ICaptureStore captures, IContentStore content) =>
        new(captures, content, Extract, NullLogger<ReadingBackfillJob>.Instance);

    private ReadingBackfillStarter Starter(WorkerOptions? options = null, ICaptureStore? captures = null) =>
        new(captures ?? store, store, Extract, queue, options ?? new WorkerOptions(),
            NullLogger<ReadingBackfillStarter>.Instance, NullLogger<ReadingBackfillJob>.Instance);

    private static async Task CheckAsync(ReadingBackfillStarter starter)
    {
        await starter.StartAsync(Ct);
        await starter.ExecuteTask!;
    }

    private static async Task SaveAsync(ICaptureStore captures, IContentStore content, CaptureItem item, bool page = true)
    {
        await captures.CreateIfAbsentAsync(item, Ct);
        await content.SaveAsync(item.Id, Artifacts.Text, "The old text.", Ct);
        if (page)
        {
            await content.SaveAsync(item.Id, Artifacts.Html, ReadingPageTests.Page("list"), Ct);
            await content.SaveAsync(item.Id, Artifacts.Page, """{"finalUrl":"https://example.com/a","contentType":"text/html"}""", Ct);
        }
    }

    private static async Task AssertBackfillAsync(ICaptureStore captures, IContentStore content)
    {
        var old = Items.New(Guid.NewGuid().ToString(), status: CaptureStatus.Summarised) with { Summary = "The old summary." };
        var bare = Items.New(Guid.NewGuid().ToString(), status: CaptureStatus.Summarised, url: "https://example.com/b");
        await SaveAsync(captures, content, old);
        await SaveAsync(captures, content, bare, page: false);
        var before = await captures.GetAsync(old.Id, Ct);

        Assert.Equal(KindJobResult.Done, await Job(captures, content).RunAsync(Message, false, Ct));
        var reading = await content.ReadAsync(old.Id, Artifacts.Reading, Ct);
        Assert.Contains("Dibber", reading);
        Assert.Null(await content.ReadAsync(bare.Id, Artifacts.Reading, Ct));
        Assert.False(await Job(captures, content).HasWorkAsync(Ct));

        await content.SaveAsync(old.Id, Artifacts.Html, "<html><body><p>Changed.</p></body></html>", Ct);
        await Job(captures, content).RunAsync(Message, false, Ct);

        Assert.Equal(reading, await content.ReadAsync(old.Id, Artifacts.Reading, Ct));
        Assert.Equal("The old text.", await content.ReadAsync(old.Id, Artifacts.Text, Ct));
        var after = await captures.GetAsync(old.Id, Ct);
        Assert.Equal((before!.Status, before.Summary, before.UpdatedAt), (after!.Status, after.Summary, after.UpdatedAt));
    }

    [Fact]
    public async Task A_saved_item_with_a_page_gets_its_reading_version_once_and_nothing_else_changes() =>
        await AssertBackfillAsync(store, store);

    [Fact]
    public async Task The_backfill_works_on_the_schema_of_the_previous_release()
    {
        var contexts = TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync());
        await using (var db = await contexts.CreateDbContextAsync())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261229175403_VaultProgress");
        }

        await AssertBackfillAsync(new PostgresCaptureStore(contexts), new PostgresContentStore(contexts));
    }

    [Theory]
    [InlineData(CaptureStatus.Captured, "https://example.com/a")]
    [InlineData(CaptureStatus.Processing, "https://example.com/a")]
    [InlineData(CaptureStatus.Summarised, "https://arxiv.org/abs/1")]
    public async Task An_item_that_a_run_will_read_or_that_is_no_web_page_is_left(string status, string url)
    {
        await SaveAsync(store, store, Items.New("a", status: status, url: url));

        await Job(store, store).RunAsync(Message, false, Ct);
        await CheckAsync(Starter());

        Assert.Null(await store.ReadAsync("a", Artifacts.Reading, Ct));
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_page_without_its_address_and_a_failing_save_do_not_stop_the_other_items()
    {
        await SaveAsync(store, store, Items.New("half", status: CaptureStatus.Summarised), page: false);
        await store.SaveAsync("half", Artifacts.Html, ReadingPageTests.Page("list"), Ct);
        await SaveAsync(store, store, Items.New("broken", status: CaptureStatus.Summarised, url: "https://example.com/b"));
        await SaveAsync(store, store, Items.New("fine", status: CaptureStatus.Summarised, url: "https://example.com/c"));

        var result = await Job(store, new FailingSave(store, "broken")).RunAsync(Message, false, Ct);

        Assert.Equal(KindJobResult.Done, result);
        Assert.Null(await store.ReadAsync("half", Artifacts.Reading, Ct));
        Assert.Null(await store.ReadAsync("broken", Artifacts.Reading, Ct));
        Assert.NotNull(await store.ReadAsync("fine", Artifacts.Reading, Ct));
    }

    [Fact]
    public async Task The_start_queues_one_job_only_while_an_item_has_no_reading_version()
    {
        await SaveAsync(store, store, Items.New("a", status: CaptureStatus.Summarised));

        await CheckAsync(Starter(new WorkerOptions { Lanes = "media" }));
        Assert.Empty(queue.Messages);
        await CheckAsync(Starter());
        Assert.Equal((JobKinds.ReadingBackfill, (string?)null), (Assert.Single(queue.Messages).Kind, queue.Messages.Single().Lane));

        await Job(store, store).RunAsync(Message, false, Ct);
        await CheckAsync(Starter());
        Assert.Single(queue.Messages);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public async Task Only_a_reading_version_of_an_older_format_is_made_again(int version, bool again)
    {
        var stored = $"""{"{"}"version":{version},"words":0,"blocks":[]{"}"}""";
        await SaveAsync(store, store, Items.New("a", status: CaptureStatus.Summarised));
        await store.SaveAsync("a", Artifacts.Reading, stored, Ct);

        await CheckAsync(Starter());
        await Job(store, store).RunAsync(Message, false, Ct);

        Assert.Equal(again ? 1 : 0, queue.Messages.Count);
        var reading = await store.ReadAsync("a", Artifacts.Reading, Ct);
        Assert.Equal(again, reading!.Contains("Dibber", StringComparison.Ordinal));
        Assert.Equal(again, reading != stored);
    }

    [Fact]
    public async Task A_failed_check_at_start_does_not_stop_the_worker()
    {
        var log = new Warnings();

        await CheckAsync(new ReadingBackfillStarter(null!, store, Extract, queue, new WorkerOptions(), log, NullLogger<ReadingBackfillJob>.Instance));

        Assert.Equal(1, log.Count);
    }

    [Fact]
    public async Task The_start_does_not_wait_for_the_check()
    {
        await SaveAsync(store, store, Items.New("a", status: CaptureStatus.Summarised));
        var gate = new TaskCompletionSource();
        var starter = new ReadingBackfillStarter(store, new Hooked(store, () => gate.Task), Extract, queue, new WorkerOptions(),
            NullLogger<ReadingBackfillStarter>.Instance, NullLogger<ReadingBackfillJob>.Instance);

        await starter.StartAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(queue.Messages);

        gate.SetResult();
        await starter.ExecuteTask!;
        Assert.Single(queue.Messages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_or_a_newer_reading_version_during_the_parse_is_not_overwritten(bool starts)
    {
        await SaveAsync(store, store, Items.New("a", status: CaptureStatus.Summarised));
        var reads = 0;
        var content = new Hooked(store, async () =>
        {
            // The third read is the first input of the parse.
            if (++reads != 3)
            {
                return;
            }

            if (starts)
            {
                await store.UpdatePipelineAsync("a", i => i with { Status = CaptureStatus.Processing }, Ct);
            }
            else
            {
                await store.SaveAsync("a", Artifacts.Reading, Newer, Ct);
            }
        });

        await Job(store, content).RunAsync(Message, false, Ct);

        Assert.Equal(starts ? null : Newer, await store.ReadAsync("a", Artifacts.Reading, Ct));
    }

    [Fact]
    public async Task An_empty_reading_version_is_made_again_and_a_failed_one_is_logged()
    {
        await SaveAsync(store, store, Items.New("a", status: CaptureStatus.Summarised));
        await store.SaveAsync("a", Artifacts.Reading, "", Ct);
        await SaveAsync(store, store, Items.New("thin", status: CaptureStatus.Summarised, url: "https://example.com/b"));
        await store.SaveAsync("thin", Artifacts.Html, "<html><body><p>Short.</p></body></html>", Ct);
        var log = new JobWarnings();

        await new ReadingBackfillJob(store, store, Extract, log).RunAsync(Message, false, Ct);

        Assert.Contains("Dibber", await store.ReadAsync("a", Artifacts.Reading, Ct));
        Assert.Null(await store.ReadAsync("thin", Artifacts.Reading, Ct));
        Assert.StartsWith("thin: ", Assert.Single(log.Messages));
        Assert.Contains("Thin content", log.Messages[0]);
    }

    [Fact]
    public async Task The_error_of_a_failed_reading_version_is_logged()
    {
        await SaveAsync(store, store, Items.New("a", status: CaptureStatus.Summarised));
        var log = new JobWarnings();
        var broken = new ReadabilityExtract(new ExtractOptions()) { Read = (_, _, _, _, _) => throw new InvalidOperationException("broken parse") };

        await new ReadingBackfillJob(store, store, broken, log).RunAsync(Message, false, Ct);

        Assert.Contains("broken parse", Assert.Single(log.Messages));
    }

    [Fact]
    public async Task An_item_that_is_deleted_during_the_parse_gets_no_reading_version()
    {
        var artifacts = new InMemoryCaptureStore();
        var item = Items.New("a", status: CaptureStatus.Summarised);
        await store.CreateIfAbsentAsync(item, Ct);
        await SaveAsync(artifacts, artifacts, item);
        var reads = 0;
        var content = new Hooked(artifacts, async () =>
        {
            if (++reads == 3)
            {
                Assert.True(await store.DeleteAsync(new OwnerScope(new ItemOwner("", ""), true), "a", Ct));
            }
        });

        await Job(store, content).RunAsync(Message, false, Ct);

        Assert.Null(await artifacts.ReadAsync("a", Artifacts.Reading, Ct));
    }

    private sealed class JobWarnings : ILogger<ReadingBackfillJob>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }

    private sealed class Hooked(IContentStore inner, Func<Task> beforeRead) : IContentStore
    {
        public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken) => inner.SaveAsync(itemId, name, text, cancellationToken);

        public async Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken)
        {
            await beforeRead();
            return await inner.ReadAsync(itemId, name, cancellationToken);
        }
    }

    private sealed class Warnings : ILogger<ReadingBackfillStarter>
    {
        public int Count { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Count += logLevel == LogLevel.Warning ? 1 : 0;
    }

    private sealed class FailingSave(IContentStore inner, string broken) : IContentStore
    {
        public Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken) =>
            itemId == broken ? throw new InvalidOperationException("The store is down.") : inner.SaveAsync(itemId, name, text, cancellationToken);

        public Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken) => inner.ReadAsync(itemId, name, cancellationToken);
    }
}
