using System.Diagnostics;

namespace Squirrel.Pipeline;

/// <summary>
/// agent-browser as a child process. Chrome opens its own sockets, so every request goes through the loopback proxy
/// that checks the address (D75). The browser runs as its own user (D82). At the start and at the end of every run
/// the driver closes the session and kills every process of that user, so a crash of the worker leaves nothing for the next run.
/// </summary>
public sealed class AgentBrowserDriver(BrowserOptions options, PublicAddressProxy proxy) : IBrowserDriver
{
    public async Task<BrowserPage> RenderAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var session = "squirrel-" + Guid.NewGuid().ToString("N")[..12];
        ChildUser.KillAll(ChildUser.Browser);
        var folder = Directory.CreateTempSubdirectory(WorkFolders.Browser);
        var deadline = Stopwatch.StartNew();
        try
        {
            ChildUser.Share(folder.FullName, ChildUser.Browser);
            var mark = proxy.Mark;
            await RunAsync(session, folder.FullName, ["--proxy", $"http://127.0.0.1:{proxy.Port}", "open", url.AbsoluteUri], deadline, timeout, cancellationToken);
            if (proxy.BlockedSince(mark) is [var blocked, ..])
            {
                throw new BlockedAddressException(blocked);
            }

            var finalUrl = (await RunAsync(session, folder.FullName, ["get", "url"], deadline, timeout, cancellationToken)).Trim();
            var html = await RunAsync(session, folder.FullName, ["eval", "document.documentElement.outerHTML"], deadline, timeout, cancellationToken);
            return new BrowserPage(Uri.TryCreate(finalUrl, UriKind.Absolute, out var final) ? final : url, html);
        }
        finally
        {
            try
            {
                await ChildProcess.RunAsync(options.Path, ["--session", session, "close"], folder.FullName, TimeSpan.FromSeconds(5), CancellationToken.None, browser: true);
            }
            catch (Exception ex) when (ex is TimeoutException or System.ComponentModel.Win32Exception)
            {
                // The kill below ends what is left.
            }

            ChildUser.KillAll(ChildUser.Browser);
            try
            {
                folder.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A later worker start removes the folder (WorkFolders).
            }
        }
    }

    /// <summary>One CLI call. The whole run shares one deadline: a call gets the time that is left.</summary>
    private async Task<string> RunAsync(string session, string folder, string[] arguments, Stopwatch deadline, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var left = timeout - deadline.Elapsed;
        if (left <= TimeSpan.Zero)
        {
            throw new TimeoutException($"agent-browser did not finish within {timeout}.");
        }

        var result = await ChildProcess.RunAsync(options.Path, ["--session", session, .. arguments], folder, left, cancellationToken, browser: true);
        return result.ExitCode == 0
            ? result.Stdout
            : throw new InvalidOperationException($"agent-browser {arguments[^2]} failed: {result.Stderr.Trim()}");
    }
}
