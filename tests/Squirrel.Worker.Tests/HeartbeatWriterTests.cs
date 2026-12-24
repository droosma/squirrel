using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The beat carries the server settings report, and reads it again (docs/pipeline-contract.md "Worker heartbeat").</summary>
public class HeartbeatWriterTests
{
    [Fact]
    public async Task The_beat_says_what_the_server_sets_and_follows_a_later_change()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Media:Enabled"] = "true",
            ["Media:AzureSpeech:Key"] = "key",
        }).Build();
        var heartbeats = new InMemoryHeartbeatStore();
        var time = new FakeTimeProvider();
        using var writer = new HeartbeatWriter(heartbeats, new WorkerMedia(false, false, ""),
            new ServerSettingsReport(config, null, "", NullLogger<ServerSettingsReport>.Instance), time, NullLogger<HeartbeatWriter>.Instance);

        async Task<ServerSettings?> Server() =>
            (await heartbeats.LastBeatAsync(WorkerHeartbeat.Pipeline, CancellationToken.None))?.Server;

        await writer.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && await Server() is null; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(new ServerSettings(false, true, false, true), await Server());

        config["CLAUDE_CODE_OAUTH_TOKEN"] = "token";
        for (var i = 0; i < 100 && (await Server())?.ClaudeToken != true; i++)
        {
            time.Advance(HeartbeatWriter.ReportInterval);
            await Task.Delay(20);
        }

        Assert.Equal(new ServerSettings(true, true, false, true), await Server());
        await writer.StopAsync(CancellationToken.None);
    }
}
