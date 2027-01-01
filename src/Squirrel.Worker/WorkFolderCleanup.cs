using Squirrel.Pipeline;

namespace Squirrel.Worker;

/// <summary>Removes the work folders of a stopped run before any hosted service starts, so before the first job.</summary>
public sealed class WorkFolderCleanup(MediaOptions media, ILogger<WorkFolderCleanup> logger) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        WorkFolders.CleanStale([Path.GetTempPath(), media.TempRoot], logger);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
