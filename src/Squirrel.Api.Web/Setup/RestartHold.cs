namespace Squirrel.Api.Web;

/// <summary>
/// Holds the restart of the web host after a settings change (D120) while the setup steps are saved one at a time.
/// <c>POST /setup/apply</c> and <c>PUT /api/settings</c> release it.
/// </summary>
public sealed class RestartHold
{
    private TaskCompletionSource? held;

    public void Hold() => Interlocked.CompareExchange(ref held, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);

    public void Release() => Interlocked.Exchange(ref held, null)?.TrySetResult();

    /// <summary>Ends when the restart is not held. The settings watcher waits for it.</summary>
    public Task WaitAsync() => Volatile.Read(ref held)?.Task ?? Task.CompletedTask;
}
