using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Core;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>What the heartbeat says of the server configuration of the worker (docs/pipeline-contract.md "Worker heartbeat").</summary>
public class ServerSettingsReportTests
{
    private static Task<ServerSettings> Read(string? claudeUser, params (string Key, string Value)[] config) =>
        new ServerSettingsReport(
            new ConfigurationBuilder().AddInMemoryCollection(config.ToDictionary(c => c.Key, c => (string?)c.Value)).Build(),
            claudeUser, "/nonexistent/squirrel-claude-run.sh", NullLogger<ServerSettingsReport>.Instance).ReadAsync(CancellationToken.None);

    [Fact]
    public async Task Without_values_nothing_is_set() =>
        Assert.Equal(new ServerSettings(false, false, false, false), await Read(null, ("Media:AzureSpeech:Key", "")));

    [Fact]
    public async Task A_value_is_set_also_under_the_older_media_keys() =>
        Assert.Equal(new ServerSettings(true, true, true, true), await Read(null,
            ("CLAUDE_CODE_OAUTH_TOKEN", "token"), ("Media:Enabled", "false"),
            ("YouTube:AzureSpeech:Endpoint", "https://speech.example.com"), ("Media:AzureSpeech:Key", "key")));

    [Fact]
    public async Task A_claude_check_that_cannot_run_leaves_the_token_unknown() =>
        // With a claude user the token of the worker configuration does not count: only the launcher knows.
        Assert.Null((await Read("squirrel-claude", ("CLAUDE_CODE_OAUTH_TOKEN", "token"))).ClaudeToken);

    [Theory]
    [InlineData("echo set", true)]
    [InlineData("echo 'not set'", false)]
    [InlineData("echo set; exit 1", null)]
    [InlineData("echo something", null)]
    [InlineData("exec sleep 30", null)]
    public async Task The_check_takes_only_set_or_not_set_of_a_command_that_ends_well(string script, bool? expected)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var timeout = script.StartsWith("exec", StringComparison.Ordinal) ? TimeSpan.FromSeconds(0.5) : TestWait.Hang;

        Assert.Equal(expected, await ServerSettingsReport.RunAsync("/bin/sh", ["-c", script], timeout, CancellationToken.None));
    }
}
