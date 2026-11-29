using System.Collections.Concurrent;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The shared ProcessingQueue suite (D28, D29). Every queue adapter has one subclass, and every subclass must pass every case.
/// Leases are whole seconds, because Storage Queue visibility timeouts are whole seconds.
/// </summary>
public abstract class ProcessingQueueContract
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShortLease = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PastShortLease = TimeSpan.FromSeconds(2.5);

    /// <summary>A queue with no jobs and an empty poison store.</summary>
    protected abstract Task<IProcessingQueue> EmptyQueueAsync();

    /// <summary>The messages in the poison store of the last queue from <see cref="EmptyQueueAsync"/>.</summary>
    protected abstract Task<IReadOnlyList<ProcessingMessage>> PoisonMessagesAsync();

    private static ProcessingMessage Message(string itemId) => new(itemId, ProcessingReason.Captured);

    [Fact]
    public async Task Claim_on_an_empty_queue_returns_null()
    {
        var queue = await EmptyQueueAsync();
        Assert.Null(await queue.ClaimAsync(Lease, CancellationToken.None));
    }

    [Fact]
    public async Task Claim_returns_the_message_once_with_one_attempt()
    {
        var queue = await EmptyQueueAsync();
        await queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Sweep), CancellationToken.None);

        var job = await queue.ClaimAsync(Lease, CancellationToken.None);

        Assert.NotNull(job);
        Assert.Equal(new ProcessingMessage("a", "sweep"), job.Message);
        Assert.Equal(1, job.Attempts);
        Assert.NotEmpty(job.Id);
        Assert.NotEmpty(job.LeaseToken);
        Assert.Null(await queue.ClaimAsync(Lease, CancellationToken.None));
    }

    [Fact]
    public async Task Claim_returns_from_step_of_a_reprocess_message_and_null_when_absent()
    {
        var queue = await EmptyQueueAsync();
        await queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Reprocess, PipelineSteps.Summarise), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("b", ProcessingReason.Reprocess), CancellationToken.None);

        var first = await queue.ClaimAsync(Lease, CancellationToken.None);
        var second = await queue.ClaimAsync(Lease, CancellationToken.None);

        Assert.Equal(new ProcessingMessage("a", "reprocess", "summarise"), first!.Message);
        Assert.Equal(new ProcessingMessage("b", "reprocess"), second!.Message);
    }

    [Fact]
    public async Task Complete_deletes_the_job()
    {
        var queue = await EmptyQueueAsync();
        await queue.EnqueueAsync(Message("a"), CancellationToken.None);
        var job = (await queue.ClaimAsync(ShortLease, CancellationToken.None))!;

        Assert.True(await queue.CompleteAsync(job, CancellationToken.None));

        await Task.Delay(PastShortLease);
        Assert.Null(await queue.ClaimAsync(Lease, CancellationToken.None));
        Assert.False(await queue.CompleteAsync(job, CancellationToken.None));
    }

    [Fact]
    public async Task An_expired_lease_makes_the_job_visible_again_with_one_more_attempt_and_the_old_lease_is_lost()
    {
        var queue = await EmptyQueueAsync();
        await queue.EnqueueAsync(Message("a"), CancellationToken.None);
        var first = (await queue.ClaimAsync(ShortLease, CancellationToken.None))!;
        Assert.Null(await queue.ClaimAsync(Lease, CancellationToken.None));

        await Task.Delay(PastShortLease);
        var second = await queue.ClaimAsync(Lease, CancellationToken.None);

        Assert.NotNull(second);
        Assert.Equal((first.Id, first.Message, 2), (second.Id, second.Message, second.Attempts));
        Assert.NotEqual(first.LeaseToken, second.LeaseToken);
        Assert.False(await queue.CompleteAsync(first, CancellationToken.None));
        Assert.False(await queue.AbandonAsync(first, TimeSpan.Zero, CancellationToken.None));
        Assert.False(await queue.PoisonAsync(first, CancellationToken.None));
        Assert.Null(await queue.ClaimAsync(Lease, CancellationToken.None));
        Assert.Empty(await PoisonMessagesAsync());
        Assert.True(await queue.CompleteAsync(second, CancellationToken.None));
    }

    [Fact]
    public async Task Abandon_makes_the_job_visible_at_once_and_ends_the_lease()
    {
        var queue = await EmptyQueueAsync();
        await queue.EnqueueAsync(Message("a"), CancellationToken.None);
        var first = (await queue.ClaimAsync(Lease, CancellationToken.None))!;

        Assert.True(await queue.AbandonAsync(first, TimeSpan.Zero, CancellationToken.None));
        var second = await queue.ClaimAsync(Lease, CancellationToken.None);

        Assert.NotNull(second);
        Assert.Equal((first.Id, 2), (second.Id, second.Attempts));
        Assert.False(await queue.CompleteAsync(first, CancellationToken.None));
        Assert.True(await queue.CompleteAsync(second, CancellationToken.None));
    }

    [Fact]
    public async Task Abandon_with_a_delay_hides_the_job_until_the_delay_ends()
    {
        var queue = await EmptyQueueAsync();
        await queue.EnqueueAsync(Message("a"), CancellationToken.None);
        var first = (await queue.ClaimAsync(Lease, CancellationToken.None))!;

        Assert.True(await queue.AbandonAsync(first, ShortLease, CancellationToken.None));
        Assert.Null(await queue.ClaimAsync(Lease, CancellationToken.None));

        await Task.Delay(PastShortLease);
        Assert.Equal(2, (await queue.ClaimAsync(Lease, CancellationToken.None))?.Attempts);
    }

    [Fact]
    public async Task A_job_above_the_maximum_attempts_goes_to_poison_and_no_claim_returns_it()
    {
        const int maxAttempts = 3;
        var queue = await EmptyQueueAsync();
        await queue.EnqueueAsync(Message("bad"), CancellationToken.None);
        await queue.EnqueueAsync(Message("good"), CancellationToken.None);

        var attempts = new List<int>();
        for (var claims = 0; claims < 20 && await queue.ClaimAsync(Lease, CancellationToken.None) is { } job; claims++)
        {
            if (job.Message.ItemId == "good")
            {
                Assert.True(await queue.CompleteAsync(job, CancellationToken.None));
            }
            else if (job.Attempts > maxAttempts)
            {
                Assert.True(await queue.PoisonAsync(job, CancellationToken.None));
            }
            else
            {
                attempts.Add(job.Attempts);
                Assert.True(await queue.AbandonAsync(job, TimeSpan.Zero, CancellationToken.None));
            }
        }

        Assert.Equal([1, 2, 3], attempts);
        Assert.Null(await queue.ClaimAsync(Lease, CancellationToken.None));
        Assert.Equal([Message("bad")], await PoisonMessagesAsync());
    }

    [Fact]
    public async Task Concurrent_claims_never_return_the_same_job_twice()
    {
        var queue = await EmptyQueueAsync();
        for (var i = 0; i < 20; i++)
        {
            await queue.EnqueueAsync(Message(i.ToString("D2")), CancellationToken.None);
        }

        var claimed = new ConcurrentBag<QueueJob>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            while (await queue.ClaimAsync(Lease, CancellationToken.None) is { } job)
            {
                claimed.Add(job);
            }
        })));

        Assert.Equal(20, claimed.Count);
        Assert.Equal(20, claimed.Select(j => j.Message.ItemId).Distinct().Count());
        Assert.All(claimed, j => Assert.Equal(1, j.Attempts));
    }
}
