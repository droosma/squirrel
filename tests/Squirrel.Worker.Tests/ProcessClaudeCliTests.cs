using System.Diagnostics;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The process runner with a shell command in place of the Claude Code CLI (tests never call the real CLI). BUG-2.</summary>
public class ProcessClaudeCliTests
{
    // More than any pipe buffer, so a process that does not read blocks the write.
    private static readonly string LargeInput = new('x', 4_000_000);

    private static (string Path, string[] Arguments) Shell(string windows, string unix) =>
        OperatingSystem.IsWindows() ? ("cmd.exe", ["/c", windows]) : ("/bin/sh", ["-c", unix]);

    [Fact]
    public async Task A_process_that_exits_before_it_reads_its_input_still_gives_its_output_and_exit_code()
    {
        var (path, arguments) = Shell("echo Not logged in 1>&2 & exit 3", "echo 'Not logged in' >&2; exit 3");

        var result = await new ProcessClaudeCli(path).RunAsync(arguments, LargeInput, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("Not logged in", result.Stderr);
    }

    [Fact]
    public async Task The_timeout_also_covers_the_input_write_of_a_process_that_does_not_read()
    {
        var (path, arguments) = Shell("ping -n 30 127.0.0.1 >nul", "sleep 30");
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            new ProcessClaudeCli(path).RunAsync(arguments, LargeInput, TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task A_child_that_keeps_the_output_pipe_open_after_the_process_exits_ends_in_a_timeout()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The shell background job syntax below is POSIX only.
        }

        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            new ProcessClaudeCli("/bin/sh").RunAsync(["-c", "sleep 20 & exit 0"], "", TimeSpan.FromSeconds(1), CancellationToken.None));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task The_process_gets_the_claude_variables_but_not_the_other_worker_variables()
    {
        var suffix = Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("CLAUDE_CODE_TEST_" + suffix, "token");
        Environment.SetEnvironmentVariable("Postgres__ConnectionString_" + suffix, "secret");
        try
        {
            var (path, arguments) = Shell("set", "env");

            var result = await new ProcessClaudeCli(path).RunAsync(arguments, "", TimeSpan.FromSeconds(30), CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("CLAUDE_CODE_TEST_" + suffix + "=token", result.Stdout, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Postgres__ConnectionString_" + suffix, result.Stdout, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PATH=", result.Stdout, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CODE_TEST_" + suffix, null);
            Environment.SetEnvironmentVariable("Postgres__ConnectionString_" + suffix, null);
        }
    }

    [Theory]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN", true)]
    [InlineData("ANTHROPIC_API_KEY", true)]
    [InlineData("DISABLE_UPDATES", true)]
    [InlineData("PATH", true)]
    [InlineData("HOME", true)]
    [InlineData("USER", true)]
    [InlineData("LOGNAME", true)]
    [InlineData("LANG", true)]
    [InlineData("LC_ALL", true)]
    [InlineData("LC_CTYPE", true)]
    [InlineData("TZ", true)]
    [InlineData("TMPDIR", true)]
    [InlineData("TEMP", true)]
    [InlineData("TMP", true)]
    [InlineData("SYSTEMROOT", true)]
    [InlineData("SYSTEMDRIVE", true)]
    [InlineData("WINDIR", true)]
    [InlineData("COMSPEC", true)]
    [InlineData("PATHEXT", true)]
    [InlineData("USERPROFILE", true)]
    [InlineData("APPDATA", true)]
    [InlineData("LOCALAPPDATA", true)]
    [InlineData("DISABLE_AUTOUPDATER", true)]
    [InlineData("path", true)]
    [InlineData("Postgres__ConnectionString", false)]
    [InlineData("Auth__GitHub__ClientSecret", false)]
    [InlineData("CLAUDE", false)]
    [InlineData("DOTNET_ENVIRONMENT", false)]
    public void Only_the_system_basics_and_the_claude_variables_pass(string name, bool passed)
    {
        Assert.Equal(passed, ProcessClaudeCli.IsPassed(name));
    }

    [Fact]
    public async Task A_process_that_reads_its_input_gives_its_output()
    {
        var (path, arguments) = Shell("findstr x", "cat");

        var result = await new ProcessClaudeCli(path).RunAsync(arguments, "x1\nx2\n", TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["x1", "x2"], result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
