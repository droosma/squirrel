using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Browser fallback settings (configuration section Browser).</summary>
public sealed class BrowserOptions
{
    /// <summary>Off by default: the host needs agent-browser and a browser user first.</summary>
    public bool Enabled { get; set; }

    /// <summary>The hard limit of one run, the browser start included.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    public string Path { get; set; } = "agent-browser";
}

/// <summary>The page after the scripts ran.</summary>
public sealed record BrowserPage(Uri FinalUrl, string Html);

/// <summary>Port of the headless browser. The adapter is the only code that starts a process. A fake replaces it in tests.</summary>
public interface IBrowserDriver
{
    /// <summary>
    /// Opens the URL and returns the rendered HTML. Throws <see cref="TimeoutException"/> after <paramref name="timeout"/>.
    /// No browser process of the run exists any more when it returns or throws.
    /// </summary>
    Task<BrowserPage> RenderAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Fetch through a headless browser, for a page that needs JavaScript. Any site: no terms check and no robots.txt (owner decision 2026-12-11).
/// It only returns HTML (page.html, page.json). The page never goes into a prompt here.
/// </summary>
public sealed class BrowserFetch(IBrowserDriver driver, BrowserOptions options) : IHandler
{
    public string Step => PipelineSteps.Fetch;

    public string Name => "BrowserFetch";

    public string Version => "1";

    public string Configuration => $"timeoutSeconds={options.TimeoutSeconds}";

    public IReadOnlyList<string> Outputs => [Artifacts.Html, Artifacts.Page];

    public bool CanHandle(CaptureItem item) => true;

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var url = new Uri(context.Item.Url);
        BrowserPage page;
        try
        {
            page = await driver.RenderAsync(url, TimeSpan.FromSeconds(options.TimeoutSeconds), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"browser-timeout: {ex.Message}");
        }
        catch (BlockedAddressException blocked)
        {
            return StepOutcome.Stop(StepStatus.Failed, blocked.Message);
        }

        var html = page.Html.Replace("\0", "");
        context.Page = new FetchedPage(page.FinalUrl, "text/html", html);
        return StepOutcome.Done(new JsonObject { ["finalUrl"] = page.FinalUrl.AbsoluteUri, ["length"] = html.Length, ["browser"] = true });
    }
}

/// <summary>
/// The fetch step with the browser as fallback. The registry runs one handler per step (first CanHandle wins),
/// so this one runs the HTTP fetch and retries through <see cref="BrowserFetch"/> only when the outcome is needs-extractor.
/// </summary>
public sealed class FetchWithBrowserFallback(GenericHttpFetch http, BrowserFetch browser) : IHandler
{
    public string Step => PipelineSteps.Fetch;

    public string Name => http.Name;

    public string Version => http.Version;

    public string Configuration => $"{http.Configuration}\nbrowser={browser.Name}/{browser.Version}/{browser.Configuration}";

    public IReadOnlyList<string> Outputs => http.Outputs;

    public bool CanHandle(CaptureItem item) => http.CanHandle(item);

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var outcome = await http.RunAsync(context, cancellationToken);
        return outcome.Status == StepStatus.NeedsExtractor ? await browser.RunAsync(context, cancellationToken) : outcome;
    }
}
