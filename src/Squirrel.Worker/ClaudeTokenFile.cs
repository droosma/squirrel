using Squirrel.Core;

namespace Squirrel.Worker;

/// <summary>
/// Hands a stored Claude token to the Claude user (D122, docs/pipeline-contract.md "Stored settings and restart"): at start it writes
/// the token to a file that <c>squirrel-claude-run.sh</c> reads, or removes the file when no token is stored. The folder is made by the
/// service unit (setgid squirrel-claude, so the file gets that group); without it (a dev PC) there is no launcher and nothing is written.
/// When the file changes, the items in <c>blocked-auth</c> are queued again; a marker file next to it makes a later start repeat that
/// until it is complete. A failure is logged, never with the token, and the worker
/// starts anyway.
/// </summary>
public sealed class ClaudeTokenFile(string path, string? token, ICaptureStore store, IStepStore steps, IProcessingQueue queue,
    ILogger<ClaudeTokenFile> logger) : IHostedService
{
    public const string DefaultPath = "/run/squirrel-claude/token";

    private string PendingRequeue => path + ".requeue";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await WriteAsync(cancellationToken) && !File.Exists(PendingRequeue))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The Claude token file {Path} cannot be updated; Claude Code may run with an old token.", path);
            return;
        }

        try
        {
            await RequeueBlockedAsync(cancellationToken);
            File.Delete(PendingRequeue);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The items in blocked-auth could not all be queued again; the next start of the worker tries again.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Makes the file match the stored token. True when the file changed.</summary>
    private async Task<bool> WriteAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.GetDirectoryName(path)))
        {
            if (token is not null)
            {
                logger.LogWarning("The stored Claude token is not used: the folder of {Path} does not exist.", path);
            }

            return false;
        }

        var content = token is null ? null : token + "\n";
        if (content == (File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : null))
        {
            return false;
        }

        // Before the file changes: after that, only this marker says that the requeue is still to do.
        await File.WriteAllBytesAsync(PendingRequeue, [], cancellationToken);

        if (content is null)
        {
            File.Delete(path);
            return true;
        }

        // A new file and a rename, so the launcher never reads a part of a token.
        var temporary = path + ".new";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using (var writer = new StreamWriter(temporary, options))
        {
            await writer.WriteAsync(content.AsMemory(), cancellationToken);
        }

        if (!OperatingSystem.IsWindows())
        {
            // Set after the create, so the umask of the service cannot take the group read away.
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        }

        File.Move(temporary, path, overwrite: true);
        return true;
    }

    private async Task RequeueBlockedAsync(CancellationToken cancellationToken)
    {
        var query = new CaptureQuery([CaptureStatus.BlockedAuth], [], null, CaptureQuery.DefaultPageSize) { Archived = ArchivedFilter.All };
        var queued = 0;
        do
        {
            var page = await store.ListAsync(query, cancellationToken);
            var problems = await steps.LatestProblemStepsAsync(page.Items.Select(i => i.Id).ToList(), cancellationToken);
            foreach (var item in page.Items)
            {
                var fromStep = problems.GetValueOrDefault(item.Id)?.Step;
                var lane = fromStep is PipelineSteps.Follow or PipelineSteps.Distil or PipelineSteps.Repos or PipelineSteps.Confirm
                    ? QueueLanes.Knowledge
                    : QueueLanes.For(item.SourceType, item.Url);
                await queue.EnqueueAsync(new ProcessingMessage(item.Id, ProcessingReason.Reprocess, fromStep, Lane: lane), cancellationToken);
                queued++;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);

        if (queued > 0)
        {
            logger.LogInformation("The Claude token changed; queued {Count} items in blocked-auth again.", queued);
        }
    }
}
