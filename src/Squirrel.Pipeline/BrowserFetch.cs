using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Browser fallback settings (configuration section Browser).</summary>
public sealed class BrowserOptions
{
    /// <summary>The agent-browser binary.</summary>
    public string Path { get; set; } = "agent-browser";

    /// <summary>A hard limit for one run. Then the browser and all its children are killed.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Register the fallback. Off until agent-browser is installed on the host.</summary>
    public bool Enabled { get; set; }
}

/// <summary>Renders a page in a browser. The adapter (<see cref="AgentBrowserDriver"/>) is the only code that starts a process. A fake replaces it in tests.</summary>
public interface IBrowserDriver
{
    /// <summary>The HTML of the page after its scripts ran. Throws <see cref="TimeoutException"/> at the limit. No browser process is left when it returns or throws.</summary>
    Task<string> RenderAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Fetch fallback v1: when the HTTP fetch gives needs-extractor, the page is rendered in a browser (agent-browser) and its HTML is stored
/// as page.html, so the extract steps read it as before. Any site, no terms check and no robots.txt (owner decision 2026-12-11).
/// The step only returns HTML: the untrusted page never goes into a prompt here. A target that is not a public address: failed (SEC-1).
/// </summary>
public sealed class BrowserFetch(IBrowserDriver driver, BrowserOptions options, Func<string, Task<IPAddress[]>>? resolve = null) : IHandler
{
    public string Step => PipelineSteps.Fetch;

    public string Name => "BrowserFetch";

    public string Version => "1";

    public string Configuration => $"timeoutSeconds={options.TimeoutSeconds}";

    public IReadOnlyList<string> Outputs => [Artifacts.Html, Artifacts.Page];

    public bool IsFallback => true;

    public bool CanHandle(CaptureItem item) =>
        Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var url = new Uri(context.Item.Url);
        // The browser opens its own sockets, so only this pre-check and the firewall of the browser user keep it off private addresses.
        // shortcut: a redirect or a script request to a private host is not checked here, rely on the host firewall for the browser user.
        if (!await IsPublicAsync(url))
        {
            return StepOutcome.Stop(StepStatus.Failed, new BlockedAddressException(url.IdnHost, true).Message);
        }

        string html;
        try
        {
            html = await driver.RenderAsync(url, TimeSpan.FromSeconds(options.TimeoutSeconds), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"browser-timeout: {ex.Message}");
        }

        html = html.Replace("\0", "");
        if (string.IsNullOrWhiteSpace(html))
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, "browser-empty: the browser gave no HTML.");
        }

        context.Page = new FetchedPage(url, "text/html", html);
        return StepOutcome.Done(new JsonObject { ["finalUrl"] = url.AbsoluteUri, ["contentType"] = "text/html", ["length"] = html.Length, ["browser"] = true });
    }

    private async Task<bool> IsPublicAsync(Uri url)
    {
        if (IPAddress.TryParse(url.IdnHost, out var literal))
        {
            return PublicAddress.IsPublic(literal);
        }

        var addresses = await (resolve?.Invoke(url.IdnHost) ?? Dns.GetHostAddressesAsync(url.IdnHost));
        return addresses.Length > 0 && addresses.All(a => a.AddressFamily != AddressFamily.InterNetwork || PublicAddress.IsPublic(a));
    }
}

/// <summary>
/// agent-browser as a child process of the browser user. One named session per run. The run ends with <c>close</c>, and every process of
/// the browser user is killed when the run ends, also after a timeout or a cancel. <see cref="KillStale"/> does the same at start-up,
/// after a worker crash (issue #200).
/// </summary>
public sealed class AgentBrowserDriver(BrowserOptions options) : IBrowserDriver
{
    /// <summary>Only one browser run happens at a time (one worker loop, D50), so killing all processes of the browser user hits no other job.</summary>
    public static void KillStale() => ChildUser.KillAll(ChildUser.Browser);

    public async Task<string> RenderAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var folder = Directory.CreateTempSubdirectory("squirrel-browser-");
        var session = "squirrel-" + Guid.NewGuid().ToString("N");
        var limit = DateTime.UtcNow + timeout;
        try
        {
            ChildUser.Share(folder.FullName, ChildUser.Browser);
            await RunAsync(["--session", session, "open", url.AbsoluteUri], folder.FullName, limit, cancellationToken);
            await RunAsync(["--session", session, "wait", "--load", "networkidle"], folder.FullName, limit, cancellationToken);
            var result = await RunAsync(["--session", session, "eval", "document.documentElement.outerHTML"], folder.FullName, limit, cancellationToken);
            return Unquote(result.Stdout);
        }
        finally
        {
            try
            {
                await ChildProcess.RunAsync(options.Path, ["--session", session, "close"], folder.FullName, TimeSpan.FromSeconds(10), CancellationToken.None, runAs: ChildUser.Browser);
            }
            catch (Exception ex) when (ex is TimeoutException or System.ComponentModel.Win32Exception)
            {
                // The kill below ends it.
            }

            KillStale();
            try
            {
                folder.Delete(recursive: true);
            }
            catch (IOException)
            {
                // The OS cleans the temp folder later.
            }
        }
    }

    private async Task<YtDlpResult> RunAsync(string[] arguments, string folder, DateTime limit, CancellationToken cancellationToken)
    {
        var left = limit - DateTime.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            throw new TimeoutException($"agent-browser did not finish within {options.TimeoutSeconds} s.");
        }

        var result = await ChildProcess.RunAsync(options.Path, arguments, folder, left, cancellationToken, runAs: ChildUser.Browser);
        return result.ExitCode == 0 ? result : throw new InvalidOperationException($"agent-browser {arguments[2]} failed: {result.Stderr.Trim()}");
    }

    /// <summary>agent-browser prints a string result as a JSON string.</summary>
    private static string Unquote(string output)
    {
        var text = output.Trim();
        return text.StartsWith('"') ? System.Text.Json.JsonSerializer.Deserialize<string>(text) ?? "" : text;
    }
}
