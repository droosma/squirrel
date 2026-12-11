using System.Diagnostics;
using System.Net;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public sealed class BrowserFetchTests : IDisposable
{
    private static readonly CaptureItem Item = new("a", 2, "https://example.com/app", "Shared", null, null, "web", "captured", "t", "t", "c", null, [], [], null, "t");
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("squirrel-browser-test-");

    public void Dispose() => folder.Delete(recursive: true);

    private sealed class FakeDriver(Func<Task<string>> render) : IBrowserDriver
    {
        public Task<string> RenderAsync(Uri url, TimeSpan timeout, CancellationToken cancellationToken) => render();
    }

    private static BrowserFetch Handler(Func<Task<string>> render) =>
        new(new FakeDriver(render), new BrowserOptions(), _ => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

    [Fact]
    public async Task Rendered_html_is_stored_as_page_html()
    {
        var context = new PipelineContext(Item);

        var outcome = await Handler(() => Task.FromResult("<html><body>Rendered text</body></html>")).RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Contains("Rendered text", context.Get(Artifacts.Html));
        Assert.Equal("https://example.com/app", context.Page!.FinalUrl.AbsoluteUri);
    }

    [Fact]
    public async Task A_timeout_ends_needs_extractor_and_an_empty_page_too()
    {
        var timeout = await Handler(() => throw new TimeoutException("slow")).RunAsync(new PipelineContext(Item), CancellationToken.None);
        var empty = await Handler(() => Task.FromResult(" ")).RunAsync(new PipelineContext(Item), CancellationToken.None);

        Assert.Equal(StepStatus.NeedsExtractor, timeout.Status);
        Assert.Equal(StepStatus.NeedsExtractor, empty.Status);
    }

    [Fact]
    public async Task A_private_target_fails_without_a_browser_run()
    {
        var ran = false;
        var handler = new BrowserFetch(new FakeDriver(() => { ran = true; return Task.FromResult("x"); }), new BrowserOptions(), _ => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }));

        var outcome = await handler.RunAsync(new PipelineContext(Item), CancellationToken.None);

        Assert.Equal(StepStatus.Failed, outcome.Status);
        Assert.False(ran);
    }

    [Fact]
    public void It_is_a_fallback_the_plan_never_picks_and_the_registry_returns_for_the_fetch_step()
    {
        var primary = new FakeHandler(PipelineSteps.Fetch, "Http", _ => StepOutcome.Done([]));
        var browser = Handler(() => Task.FromResult("x"));
        var registry = new HandlerRegistry([browser, primary], [PipelineSteps.Fetch]);

        Assert.Same(primary, registry.Plan(Item).Single().Handler);
        Assert.Same(browser, registry.FallbackFor(PipelineSteps.Fetch, Item));
    }

    private AgentBrowserDriver Script(string body)
    {
        var path = Path.Combine(folder.FullName, "agent-browser");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return new AgentBrowserDriver(new BrowserOptions { Path = path });
    }

    [Fact]
    public async Task The_driver_gives_the_rendered_html()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var driver = Script("""
            for a in "$@"; do last="$a"; done
            if [ "$3" = "eval" ] || [ "$last" = "document.documentElement.outerHTML" ]; then echo '"<html>rendered</html>"'; fi
            exit 0
            """);

        Assert.Equal("<html>rendered</html>", await driver.RenderAsync(new Uri("https://example.com"), TimeSpan.FromSeconds(30), CancellationToken.None));
    }

    [Fact]
    public async Task A_page_that_never_finishes_stops_at_the_timeout_and_no_child_process_is_left()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var marker = "squirrel-test-" + Guid.NewGuid().ToString("N");
        var driver = Script($"sh -c 'sleep 300 # {marker}' & wait");

        await Assert.ThrowsAsync<TimeoutException>(() => driver.RenderAsync(new Uri("https://example.com"), TimeSpan.FromSeconds(2), CancellationToken.None));

        await Task.Delay(500);
        var list = Process.Start(new ProcessStartInfo("ps", ["-eo", "args"]) { RedirectStandardOutput = true })!;
        Assert.DoesNotContain(marker, await list.StandardOutput.ReadToEndAsync());
    }
}
