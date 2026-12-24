using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>D122: the file of a stored Claude token, and the items in blocked-auth after a new token.</summary>
public sealed class ClaudeTokenFileTests : IDisposable
{
    private const string Token = "sk-ant-oat01-a'b\"c$HOME`x`\\n-end";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("squirrel-token-");
    private readonly InMemoryCaptureStore store = new();
    private readonly InMemoryProcessingQueue queue = new(TimeProvider.System);

    private string TokenPath => Path.Combine(folder.FullName, "token");

    public void Dispose() => folder.Delete(recursive: true);

    private Task StartAsync(string? token, string? path = null, IProcessingQueue? requeueTo = null) =>
        new ClaudeTokenFile(path ?? TokenPath, token, store, store, requeueTo ?? queue, NullLogger<ClaudeTokenFile>.Instance).StartAsync(Ct);

    [Fact]
    public async Task A_token_is_written_unchanged_for_the_owner_and_the_group_only()
    {
        await StartAsync(Token);

        Assert.Equal(Token + "\n", await File.ReadAllTextAsync(TokenPath));
        Assert.Equal([TokenPath], Directory.GetFiles(folder.FullName));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(TokenPath));
        }
    }

    [Fact]
    public async Task The_file_is_removed_when_no_token_is_stored()
    {
        await StartAsync(Token);

        await StartAsync(null);

        Assert.False(File.Exists(TokenPath));
    }

    [Fact]
    public async Task Without_the_folder_nothing_is_written()
    {
        var path = Path.Combine(folder.FullName, "missing", "token");

        await StartAsync(Token, path);

        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public async Task A_blocked_auth_item_is_processed_after_a_new_token()
    {
        // More than one page, so every page is queued.
        for (var i = 0; i <= CaptureQuery.DefaultPageSize; i++)
        {
            await store.CreateIfAbsentAsync(Items.New($"item{i:00}") with { Status = CaptureStatus.BlockedAuth }, Ct);
        }

        await store.CreateIfAbsentAsync(Items.New("other") with { Status = CaptureStatus.Failed }, Ct);
        var summarise = new FakeHandler(PipelineSteps.Summarise, "Claude", _ => StepOutcome.Done([]));
        var runner = new PipelineRunner(new HandlerRegistry([summarise], [PipelineSteps.Summarise]), store, store, store, TimeProvider.System,
            NullLogger<PipelineRunner>.Instance);
        var processor = new JobProcessor(queue, store, store, runner, new WorkerOptions(), TimeProvider.System, NullLogger<JobProcessor>.Instance);

        await StartAsync(Token);
        var processed = 0;
        while (await processor.ProcessNextAsync(Ct))
        {
            processed++;
        }

        Assert.Equal(CaptureQuery.DefaultPageSize + 1, processed);
        Assert.NotEqual(CaptureStatus.BlockedAuth, (await store.GetAsync("item00", Ct))!.Status);
        Assert.Equal(CaptureStatus.Failed, (await store.GetAsync("other", Ct))!.Status);
    }

    [Theory]
    [InlineData(PipelineSteps.Distil)]
    [InlineData(PipelineSteps.Repos)]
    public async Task The_same_token_queues_nothing_again_and_a_new_one_starts_at_the_blocked_step(string step)
    {
        await StartAsync(Token);
        await store.CreateIfAbsentAsync(Items.New("blocked") with { Status = CaptureStatus.BlockedAuth }, Ct);
        await store.AddAsync("blocked", new CaptureStep(step, "Handler", "1", StepStatus.BlockedAuth, null, null, null, "Not logged in"), Ct);

        await StartAsync(Token);
        Assert.Null(await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct));

        await StartAsync(Token + "2");
        var job = await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct);
        Assert.Equal(("blocked", ProcessingReason.Reprocess, step), (job!.Message.ItemId, job.Message.Reason, job.Message.FromStep));
    }

    [Fact]
    public async Task A_failed_requeue_is_done_at_the_next_start_with_the_same_token()
    {
        await store.CreateIfAbsentAsync(Items.New("blocked") with { Status = CaptureStatus.BlockedAuth }, Ct);

        await StartAsync(Token, requeueTo: new FailingEnqueueQueue());
        await StartAsync(Token);

        Assert.Equal("blocked", (await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, Ct))!.Message.ItemId);
        Assert.Equal([TokenPath], Directory.GetFiles(folder.FullName));
    }

    [Fact]
    public void A_token_of_another_configuration_source_is_not_a_stored_token()
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["CLAUDE_CODE_OAUTH_TOKEN"] = Token });

        Assert.True(config.TryGetStoredValue("CLAUDE_CODE_OAUTH_TOKEN", out var stored));
        Assert.Null(stored);
    }

    [Fact]
    public async Task Unreadable_stored_settings_do_not_say_that_no_token_is_stored()
    {
        var keyFile = Path.Combine(folder.FullName, "settings.key");
        await File.WriteAllBytesAsync(keyFile, new byte[32]);
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "Postgres",
            ["Postgres:ConnectionString"] = "Host=127.0.0.1;Port=1;Username=nobody;Password=x;Timeout=2",
            ["Settings:KeyFile"] = keyFile,
        });

        await config.AddStoredSettingsAsync(Ct);

        Assert.False(config.TryGetStoredValue("CLAUDE_CODE_OAUTH_TOKEN", out _));
    }

    /// <summary>A queue whose database is down when a job is added.</summary>
    private sealed class FailingEnqueueQueue : IProcessingQueue
    {
        public Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken) => throw new InvalidOperationException("database down");

        public Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
