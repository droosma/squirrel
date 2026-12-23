using Squirrel.Core;

namespace Squirrel.Worker;

/// <summary>
/// The media of this worker process, fixed at start (D129). <paramref name="ModelMissing"/>: media is on but runs only after a restart,
/// because the speech model at <paramref name="ModelPath"/> is not there yet.
/// </summary>
public sealed record WorkerMedia(bool Enabled, bool ModelMissing, string ModelPath)
{
    private const int MaxReasonLength = 300;

    /// <summary>The state for the heartbeat. The action <c>whisper-model</c> writes why a download failed next to the model.</summary>
    public MediaStatus Status()
    {
        if (!Enabled)
        {
            return new MediaStatus(MediaState.Off);
        }

        if (!ModelMissing)
        {
            return new MediaStatus(MediaState.Ready);
        }

        try
        {
            var reason = File.ReadAllText(ModelPath + ".failed").Trim();
            return new MediaStatus(MediaState.Failed, reason.Length > MaxReasonLength ? reason[..MaxReasonLength] : reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MediaStatus(MediaState.Downloading);
        }
    }
}

/// <summary>
/// Logs the media state at start. While the speech model is missing, it looks for it every <see cref="Interval"/>; when the file is
/// there, it waits for the current job and stops the process, so that systemd starts it again with media.
/// </summary>
public sealed class MediaModelWatcher(WorkerMedia media, PipelineWorker worker, IHostApplicationLifetime app, ILogger<MediaModelWatcher> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!media.ModelMissing)
        {
            logger.LogInformation("Media is ready.");
            return;
        }

        var status = media.Status();
        logger.LogInformation(
            "Media is on, but the speech model {Path} is missing: the worker runs without media ({State}{Reason}) and restarts when the model is there.",
            media.ModelPath, status.State.ToString().ToLowerInvariant(), status.Reason is null ? "" : ": " + status.Reason);
        using var timer = new PeriodicTimer(Interval);
        while (!File.Exists(media.ModelPath))
        {
            await timer.WaitForNextTickAsync(stoppingToken);
        }

        logger.LogInformation("The speech model is there. The worker restarts when it is idle, with media.");
        await worker.DrainAsync().WaitAsync(stoppingToken);
        app.StopApplication();
    }
}
