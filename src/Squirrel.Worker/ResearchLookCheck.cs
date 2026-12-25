using Squirrel.Core;

namespace Squirrel.Worker;

/// <summary>
/// The weekly check for new sources (D824; docs/pipeline-contract.md "New sources"): at start and once an hour, a worker that serves lane
/// <c>knowledge</c> queues a look for at most <see cref="PerCheck"/> research that is due, so the looks are spread over the day.
/// </summary>
public sealed class ResearchLookCheck(IResearchStore research, IProcessingQueue queue, WorkerOptions options, TimeProvider time,
    ILogger<ResearchLookCheck> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    public static readonly TimeSpan Every = TimeSpan.FromDays(7);
    public const int PerCheck = 2;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!QueueLanes.Parse(options.Lanes).Contains(QueueLanes.Knowledge))
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "The check for new sources failed; trying again in {Interval}.", Interval);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        foreach (var id in await research.DueForLookAsync(time.GetUtcNow(), PerCheck, ct))
        {
            // First, so the next check does not queue a second look.
            await research.ScheduleLookAsync(id, time.GetUtcNow() + Every, ct);
            try
            {
                await queue.EnqueueAsync(ResearchJobs.Look(id), ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Research {ResearchId}: the look could not be queued.", id);
                await research.ScheduleLookAsync(id, time.GetUtcNow(), CancellationToken.None);
            }
        }
    }
}
