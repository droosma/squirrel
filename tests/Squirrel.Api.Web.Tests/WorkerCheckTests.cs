using Microsoft.Extensions.Diagnostics.HealthChecks;
using Squirrel.Adapters;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The /health worker check (D37, BUG-8): healthy while the heartbeat is fresh, degraded when it is stale or missing.</summary>
public class WorkerCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task<HealthCheckResult> Check(TimeSpan? age)
    {
        var heartbeats = new InMemoryHeartbeatStore();
        if (age is { } a)
        {
            await heartbeats.BeatAsync(WorkerHeartbeat.Pipeline, new Heartbeat(Now - a), CancellationToken.None);
        }

        return await new HostSetup.WorkerCheck(heartbeats, new FixedTime(Now)).CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);
    }

    [Fact]
    public async Task A_beat_up_to_two_minutes_old_is_healthy_with_its_time_and_age()
    {
        var result = await Check(TimeSpan.FromMinutes(2));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("2026-11-29T11:58:00.000Z", result.Data["lastBeatAt"]);
        Assert.Equal(120L, result.Data["ageSeconds"]);
    }

    [Fact]
    public async Task An_older_beat_is_degraded()
    {
        var result = await Check(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(121L, result.Data["ageSeconds"]);
    }

    [Fact]
    public async Task No_beat_is_degraded_without_data()
    {
        var result = await Check(null);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Empty(result.Data);
    }

    [Fact]
    public async Task The_media_state_and_its_reason_follow_the_time_and_age()
    {
        var heartbeats = new InMemoryHeartbeatStore();
        await heartbeats.BeatAsync(WorkerHeartbeat.Pipeline, new Heartbeat(Now, new MediaStatus(MediaState.Failed, "no space")), CancellationToken.None);

        var result = await new HostSetup.WorkerCheck(heartbeats, new FixedTime(Now)).CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        // lastBeatAt stays first: wait_healthy of squirrel.sh reads it there.
        Assert.Equal(["lastBeatAt", "ageSeconds", "media", "mediaReason"], result.Data.Keys);
        Assert.Equal(("failed", "no space"), ((string)result.Data["media"], (string)result.Data["mediaReason"]));
    }
}
