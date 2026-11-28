using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

public class InMemoryCaptureStoreTests : CaptureStoreContract
{
    protected override Task<ICaptureStore> EmptyStoreAsync() => Task.FromResult<ICaptureStore>(new InMemoryCaptureStore());
}

public class InMemoryProcessingQueueTests : ProcessingQueueContract
{
    private InMemoryProcessingQueue queue = new();

    protected override Task<IProcessingQueue> EmptyQueueAsync() => Task.FromResult<IProcessingQueue>(queue = new InMemoryProcessingQueue());

    protected override Task<IReadOnlyList<ProcessingMessage>> PoisonMessagesAsync() => Task.FromResult(queue.PoisonMessages);

    [Fact]
    public async Task Messages_lists_open_jobs_in_order()
    {
        await queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Captured), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("b", ProcessingReason.Sweep), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("c", ProcessingReason.Reprocess), CancellationToken.None);
        await queue.CompleteAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!, CancellationToken.None);
        await queue.PoisonAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!, CancellationToken.None);

        Assert.Equal([new ProcessingMessage("c", "reprocess")], queue.Messages);
    }
}
