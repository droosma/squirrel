using System.Diagnostics;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The runner with a shell script in place of yt-dlp (POSIX only; tests never call the real binary).</summary>
public sealed class YtDlpRunnerTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("squirrel-ytdlp-test-");

    public void Dispose() => folder.Delete(recursive: true);

    private YtDlpRunner Script(string body)
    {
        var path = Path.Combine(folder.FullName, "yt-dlp");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return new YtDlpRunner(path);
    }

    [Fact]
    public void A_kill_failure_of_a_child_of_another_user_counts_as_a_kill_race()
    {
        Assert.True(ChildProcess.IsKillRace(new System.ComponentModel.Win32Exception(1)));
        Assert.True(ChildProcess.IsKillRace(new AggregateException(new System.ComponentModel.Win32Exception(1))));
        Assert.False(ChildProcess.IsKillRace(new AggregateException(new IOException())));
        Assert.False(ChildProcess.IsKillRace(new IOException()));
    }

    [Fact]
    public async Task The_runner_gives_output_exit_code_and_arguments_and_the_version_is_read_once()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var runner = Script("""
            if [ "$1" = "--version" ]; then echo "2026.11.23 $$"; exit 0; fi
            echo "out:$*"; echo "err" >&2; exit 2
            """);

        var result = await runner.RunAsync(["a", "b c"], TimeSpan.FromSeconds(30), CancellationToken.None);
        var first = await runner.VersionAsync(CancellationToken.None);
        var second = await runner.VersionAsync(CancellationToken.None);

        Assert.Equal((2, "out:a b c\n", "err\n"), (result.ExitCode, result.Stdout, result.Stderr));
        Assert.StartsWith("2026.11.23 ", first);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task The_child_gets_a_cleared_environment_and_a_temp_folder_that_is_deleted()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "Postgres__ConnectionString_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, "secret");
        try
        {
            var result = await Script("env; pwd").RunAsync([], TimeSpan.FromSeconds(30), CancellationToken.None);

            Assert.DoesNotContain(name, result.Stdout);
            Assert.Contains("PATH=", result.Stdout);
            var cwd = result.Stdout.Trim().Split('\n')[^1];
            Assert.Contains("squirrel-ytdlp-", cwd);
            Assert.False(Directory.Exists(cwd));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task A_timeout_kills_the_process_tree()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var pidFile = Path.Combine(folder.FullName, "grandchild");
        var runner = Script($"sh -c 'echo $$ > {pidFile}; exec sleep 60' & wait");
        var clock = Stopwatch.StartNew();

        await Assert.ThrowsAsync<TimeoutException>(() => runner.RunAsync([], TimeSpan.FromSeconds(4), CancellationToken.None));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
        // The process itself is checked, not the time it needs: a loaded machine can run the kill seconds late.
        var stat = $"/proc/{(await File.ReadAllTextAsync(pidFile)).Trim()}/stat";
        var wait = Stopwatch.StartNew();
        while (IsRunning(stat) && wait.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50);
        }

        Assert.False(IsRunning(stat), "the grandchild survived the kill");
    }

    /// <summary>A killed process is gone, or a zombie ("Z" after the name) until its new parent reads its exit status.</summary>
    private static bool IsRunning(string stat)
    {
        try
        {
            var text = File.ReadAllText(stat);
            return text[text.LastIndexOf(')') + 2] != 'Z';
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Fact]
    public async Task A_failing_version_call_throws()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => Script("echo bad >&2; exit 1").VersionAsync(CancellationToken.None));
    }
}
