using Microsoft.Extensions.Diagnostics.HealthChecks;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

public class HealthCacheTests
{
    private sealed class Counting : HealthCheckService
    {
        public int Runs;

        public override Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
        {
            Runs++;
            return Task.FromResult(new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero));
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Calls_inside_the_window_share_one_run_and_a_later_call_runs_again()
    {
        var inner = new Counting();
        var time = new Clock();
        var cache = new HostSetup.HealthCache(inner, time);

        await cache.CheckHealthAsync(null);
        time.Now += TimeSpan.FromSeconds(4);
        await cache.CheckHealthAsync(null);
        Assert.Equal(1, inner.Runs);

        time.Now += TimeSpan.FromSeconds(1);
        await cache.CheckHealthAsync(null);
        Assert.Equal(2, inner.Runs);
    }
}
