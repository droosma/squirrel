using Squirrel.Core;

namespace Squirrel.Tests;

public abstract class JobQueriesContract
{
    protected abstract Task<(IProcessingQueue Queue, IJobQueries Jobs)> EmptyAsync();

    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly string[] Lanes = ["knowledge"];

    private static ProcessingMessage Sync(string user) => new(user, "vault-sync", Kind: "vault-sync", Lane: "knowledge");

    [Fact]
    public async Task A_job_waits_until_it_is_claimed_and_again_after_an_abandon()
    {
        var (queue, jobs) = await EmptyAsync();
        Assert.False(await jobs.HasWaitingAsync("vault-sync", "a", Ct));

        await queue.EnqueueAsync(Sync("a"), Ct);

        Assert.True(await jobs.HasWaitingAsync("vault-sync", "a", Ct));
        Assert.False(await jobs.HasWaitingAsync("vault-sync", "b", Ct));
        Assert.False(await jobs.HasWaitingAsync("other", "a", Ct));
        var job = (await queue.ClaimAsync(Lease, "knowledge", Ct))!;
        Assert.False(await jobs.HasWaitingAsync("vault-sync", "a", Ct));
        Assert.True(await queue.AbandonAsync(job, TimeSpan.FromMinutes(1), Ct));
        Assert.True(await jobs.HasWaitingAsync("vault-sync", "a", Ct));
    }

    [Fact]
    public async Task A_job_whose_lease_ended_waits()
    {
        var (queue, jobs) = await EmptyAsync();
        await queue.EnqueueAsync(Sync("a"), Ct);
        Assert.NotNull(await queue.ClaimAsync(TimeSpan.Zero, "knowledge", Ct));

        Assert.True(await jobs.HasWaitingAsync("vault-sync", "a", Ct));
    }

    [Fact]
    public async Task A_poisoned_job_does_not_wait()
    {
        var (queue, jobs) = await EmptyAsync();
        await queue.EnqueueAsync(Sync("a"), Ct);
        Assert.True(await queue.PoisonAsync((await queue.ClaimAsync(Lease, "knowledge", Ct))!, Ct));

        Assert.False(await jobs.HasWaitingAsync("vault-sync", "a", Ct));
        Assert.True(await jobs.IsEmptyExceptAsync(Lanes, ["other"], Ct));
    }

    [Fact]
    public async Task Is_empty_except_a_kind_does_not_count_that_kind()
    {
        var (queue, jobs) = await EmptyAsync();
        await queue.EnqueueAsync(Sync("a"), Ct);

        Assert.True(await jobs.IsEmptyExceptAsync(Lanes, ["vault-sync"], Ct));
        Assert.False(await jobs.IsEmptyExceptAsync(Lanes, ["other"], Ct));

        await queue.EnqueueAsync(new ProcessingMessage("item", ProcessingReason.Captured, Lane: "knowledge"), Ct);

        Assert.False(await jobs.IsEmptyExceptAsync(Lanes, ["vault-sync"], Ct));
        Assert.True(await jobs.IsEmptyExceptAsync([null], ["vault-sync"], Ct));
    }
}
