using System.Diagnostics;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class BrowserFetchTests
{
    private sealed class FakeDriver(Func<Uri, Task<BrowserPage>> render) : IBrowserDriver
    {
        public int Calls { get; private set; }

        public Task<BrowserPage> RenderAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            return render(url);
        }
    }

    private static PipelineContext Context(string url = "https://example.com/a") => new(Items.New("a", url: url));

    private static readonly FetchOptions Fast = new() { MinInterval = TimeSpan.Zero };

    private static GenericHttpFetch Http(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpClient(new StubHttp(respond)), Fast, TimeProvider.System);

    [Fact]
    public async Task Stores_the_rendered_html()
    {
        var driver = new FakeDriver(url => Task.FromResult(new BrowserPage(url, "<p>rendered by script</p>")));
        var context = Context();

        var outcome = await new BrowserFetch(driver, new BrowserOptions()).RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("<p>rendered by script</p>", context.Get(Artifacts.Html));
        Assert.NotNull(context.Get(Artifacts.Page));
    }

    [Fact]
    public async Task A_driver_timeout_is_needs_extractor()
    {
        var driver = new FakeDriver(_ => throw new TimeoutException("too slow"));

        var outcome = await new BrowserFetch(driver, new BrowserOptions()).RunAsync(Context(), CancellationToken.None);

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("browser-timeout", outcome.Error);
    }

    [Fact]
    public async Task A_blocked_address_fails_the_step()
    {
        var driver = new FakeDriver(_ => throw new BlockedAddressException("10.0.0.1", true));

        var outcome = await new BrowserFetch(driver, new BrowserOptions()).RunAsync(Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Failed, outcome.Status);
    }

    [Fact]
    public async Task The_fallback_runs_the_browser_only_after_needs_extractor()
    {
        var driver = new FakeDriver(url => Task.FromResult(new BrowserPage(url, "<p>js</p>")));
        var browser = new BrowserFetch(driver, new BrowserOptions());

        var ok = await new FetchWithBrowserFallback(Http(_ => StubHttp.Html("<p>plain</p>")), browser).RunAsync(Context(), CancellationToken.None);
        Assert.Equal(StepStatus.Done, ok.Status);
        Assert.Equal(0, driver.Calls);

        var context = Context();
        var blocked = await new FetchWithBrowserFallback(Http(_ => new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)), browser).RunAsync(context, CancellationToken.None);
        Assert.Equal(StepStatus.Done, blocked.Status);
        Assert.Equal(1, driver.Calls);
        Assert.Equal("<p>js</p>", context.Get(Artifacts.Html));
    }

    [Fact]
    public async Task A_missing_page_is_not_retried_in_the_browser()
    {
        var driver = new FakeDriver(url => Task.FromResult(new BrowserPage(url, "x")));

        var outcome = await new FetchWithBrowserFallback(Http(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)), new BrowserFetch(driver, new BrowserOptions()))
            .RunAsync(Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.Equal(0, driver.Calls);
    }

    [Fact]
    public async Task A_browser_run_that_never_finishes_stops_at_the_timeout_and_leaves_no_process()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var script = Path.Combine(Directory.CreateTempSubdirectory("squirrel-fake-browser-").FullName, "agent-browser");
        // A fake CLI that starts a background child and then hangs, like a browser daemon.
        // The duration is unique to this run: the process search sees the whole machine, so also other test runs.
        var duration = $"4321.{Random.Shared.Next(100_000_000, 1_000_000_000)}";
        await File.WriteAllTextAsync(script, $"#!/bin/sh\ncase \"$*\" in *close*) exit 0;; esac\nsleep {duration} &\nsleep {duration}\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var proxy = new PublicAddressProxy(SafeConnect.For(Fast));
        var driver = new AgentBrowserDriver(new BrowserOptions { Path = script }, proxy);

        await Assert.ThrowsAsync<TimeoutException>(() => driver.RenderAsync(new Uri("https://example.com/"), TimeSpan.FromSeconds(1), CancellationToken.None));

        // A killed process can take a while to go on a busy machine; a survivor would sleep for more than an hour.
        bool Alive() => Process.GetProcessesByName("sleep").Any(p => ArgsOf(p).Contains(duration));
        for (var wait = Stopwatch.StartNew(); Alive() && wait.Elapsed < TimeSpan.FromSeconds(30);)
        {
            await Task.Delay(100);
        }

        Assert.False(Alive(), "a child of the browser survived the kill");
    }

    private static string ArgsOf(Process p)
    {
        try
        {
            return File.ReadAllText($"/proc/{p.Id}/cmdline");
        }
        catch (IOException)
        {
            return "";
        }
    }
}
