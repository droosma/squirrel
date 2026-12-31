using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Worker.Tests;

public class VaultSyncScheduleTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ItemOwner Me = new("github", "1");
    private static readonly ItemOwner Busy = new("github", "2");

    private sealed class Jobs(InMemoryProcessingQueue queue) : IJobQueries
    {
        public bool Fails;
        public int Failed;

        public Task<bool> HasWaitingAsync(string kind, string itemId, CancellationToken cancellationToken)
        {
            if (Fails)
            {
                Interlocked.Increment(ref Failed);
                throw new InvalidOperationException("The queue is out of reach.");
            }

            return queue.HasWaitingAsync(kind, itemId, cancellationToken);
        }

        public Task<bool> IsEmptyExceptAsync(IReadOnlyList<string?> lanes, IReadOnlyCollection<string> exceptKinds, CancellationToken cancellationToken) =>
            queue.IsEmptyExceptAsync(lanes, exceptKinds, cancellationToken);

        public Task<int> CountDueOrLeasedAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) =>
            queue.CountDueOrLeasedAsync(lanes, cancellationToken);
    }

    private readonly FakeTimeProvider time = new();
    private readonly InMemoryVaultStore store = new(_ => Task.FromResult<SettingsCipher?>(new SettingsCipher(new byte[32])));
    private readonly InMemoryProcessingQueue queue;
    private readonly Jobs jobs;

    public VaultSyncScheduleTests()
    {
        queue = new InMemoryProcessingQueue(time);
        jobs = new Jobs(queue);
    }

    private VaultSyncSchedule Schedule(string lanes) =>
        new(store, queue, jobs, new WorkerOptions { Lanes = lanes }, time, NullLogger<VaultSyncSchedule>.Instance);

    private Task<bool> ConnectAsync(ItemOwner owner) => store.SignInAsync(owner, owner.UserId, "", "token", time.GetUtcNow(), Ct);

    private static async Task UntilAsync(Func<bool> met)
    {
        using var limit = new CancellationTokenSource(TestWait.Hang);
        while (!met())
        {
            await Task.Delay(5, limit.Token);
        }
    }

    private async Task DrainAsync()
    {
        while (await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, Ct) is { } job)
        {
            await queue.CompleteAsync(job, Ct);
        }
    }

    [Fact]
    public async Task It_queues_at_start_and_again_after_the_interval_also_after_a_failed_check()
    {
        await ConnectAsync(Me);
        using var schedule = Schedule(QueueLanes.Knowledge);

        await schedule.StartAsync(Ct);
        await UntilAsync(() => queue.Messages.Count == 1);
        await DrainAsync();
        jobs.Fails = true;
        time.Advance(VaultSyncSchedule.Interval);
        await UntilAsync(() => jobs.Failed == 1);
        jobs.Fails = false;
        Assert.Empty(queue.Messages);
        time.Advance(VaultSyncSchedule.Interval);
        await UntilAsync(() => queue.Messages.Count == 1);

        Assert.Equal(JobKinds.VaultSyncMessage(Me), queue.Messages[0]);
        await schedule.StopAsync(Ct);
    }

    [Fact]
    public async Task A_worker_without_the_knowledge_lane_queues_nothing()
    {
        await ConnectAsync(Me);
        using var schedule = Schedule("default");

        await schedule.StartAsync(Ct);
        await schedule.ExecuteTask!.WaitAsync(TestWait.Hang);

        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_busy_connection_is_queued_only_after_its_time()
    {
        await ConnectAsync(Busy);
        await store.SaveRunAsync((await store.GetConnectionAsync(Busy, Ct))!,
            new VaultRunResult(VaultTrouble.Busy, time.GetUtcNow() + TimeSpan.FromMinutes(1), null, null, null, 0), Ct);
        var schedule = Schedule(QueueLanes.Knowledge);

        await schedule.CheckAsync(Ct);
        Assert.Empty(queue.Messages);
        time.Advance(TimeSpan.FromMinutes(1));
        await schedule.CheckAsync(Ct);

        Assert.Equal(JobKinds.VaultSyncMessage(Busy), Assert.Single(queue.Messages));
    }
}
