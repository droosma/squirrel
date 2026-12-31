using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Squirrel.Tests;

public class TryScriptTests
{
    private static string Script()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Squirrel.slnx")))
        {
            folder = folder.Parent!;
        }

        return File.ReadAllText(Path.Combine(folder.FullName, "deploy", "proxmox", "install", "squirrel.sh"));
    }

    private static string Folder()
    {
        var folder = Directory.CreateTempSubdirectory("squirrel-try-").FullName;
        Directory.CreateDirectory(Path.Combine(folder, "current", "worker"));
        Directory.CreateDirectory(Path.Combine(folder, "tmp"));
        File.WriteAllText(Path.Combine(folder, "worker.env"), "Knowledge__Owner='github:42'\n");
        File.WriteAllText(Path.Combine(folder, "articles.choose.md"), "MY PROMPT\n");
        return folder;
    }

    private static async Task<(int Exit, string Output, string Errors)> BashAsync(string folder, int user, string command)
    {
        var function = Regex.Match(Script(), @"^cmd_try\(\) \{\n.*?^\}\n", RegexOptions.Multiline | RegexOptions.Singleline).Value;
        var harness = $$"""
            set -euo pipefail
            ROOT='{{folder}}'
            WORKER_ENV='{{folder}}/worker.env'
            SQUIRREL_TRY_TMP='{{folder}}/tmp'
            SQUIRREL_CASES_DIR='{{folder}}/cases'
            die() { echo "error: $*" >&2; exit 1; }
            id() { echo {{user}}; }
            chown() { echo "chown ${@: -1}"; }
            runuser() {
                echo "as $2 in $PWD with $Knowledge__Owner: ${*:4}"
                echo "cases in $(printenv SQUIRREL_CASES_DIR)"
                while [ $# -gt 0 ]; do
                    case "$1" in
                        --prompt) cat "$2" ;;
                        --json) echo '{"ok":true}' > "$2" ;;
                        --resume) if [ -f "$2" ]; then echo "had $(cat "$2")"; if [ -e '{{folder}}/complete' ]; then rm "$2"; else echo more > "$2"; fi; else echo first > "$2"; fi ;;
                    esac
                    shift
                done
                return 7
            }
            {{function}}
            cd '{{folder}}'
            {{command}}
            """;
        var start = new ProcessStartInfo("bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var bash = Process.Start(start)!;
        bash.StandardInput.Write(harness);
        bash.StandardInput.Close();
        var errors = bash.StandardError.ReadToEndAsync();
        var output = await bash.StandardOutput.ReadToEndAsync();
        await bash.WaitForExitAsync();
        return (bash.ExitCode, output, await errors);
    }

    [Theory]
    [InlineData("missing/out.json", "is missing or not writable")]
    [InlineData("tmp", "is a folder")]
    public async Task A_json_target_that_cannot_be_written_is_refused_before_the_worker_program_runs(string target, string reason)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var folder = Folder();
        var (exit, output, errors) = await BashAsync(folder, 0, $"cmd_try summarise --item a --json {target}");

        Assert.Equal(1, exit);
        Assert.Contains(reason, errors, StringComparison.Ordinal);
        Assert.Empty(output);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(folder, "tmp")));
        Directory.Delete(folder, true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task Root_runs_the_worker_program_as_the_worker_with_copies_of_its_files(int user)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var folder = Folder();
        var (exit, output, errors) = await BashAsync(folder, user, "cmd_try articles --item a --prompt articles.choose.md --json out.json");

        if (user != 0)
        {
            Assert.Equal(1, exit);
            Assert.Contains("only root can run squirrel-try", errors, StringComparison.Ordinal);
            Assert.Empty(output);
        }
        else
        {
            Assert.True(exit == 7, errors + output);
            Assert.Contains($"as squirrel-worker in {folder}/current/worker with github:42: dotnet Squirrel.Worker.dll try articles --item a --prompt {folder}/tmp/squirrel-try.", output, StringComparison.Ordinal);
            Assert.Contains("MY PROMPT", output, StringComparison.Ordinal);
            Assert.Equal("{\"ok\":true}\n", File.ReadAllText(Path.Combine(folder, "out.json")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(folder, "out.json")));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(folder, "tmp")));
        }

        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task The_progress_of_the_cases_goes_to_the_worker_and_comes_back()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var folder = Folder();
        var file = Path.Combine(folder, "progress.out");
        var seen = new List<string>();
        foreach (var complete in new[] { false, false, true })
        {
            if (complete)
            {
                await File.WriteAllTextAsync(Path.Combine(folder, "complete"), "");
            }

            var (exit, output, errors) = await BashAsync(folder, 0, "cmd_try --cases --resume progress.out");
            Assert.True(exit == 7, errors + output);
            seen.Add(File.Exists(file) ? (await File.ReadAllTextAsync(file)).Trim() : "gone");
            if (complete)
            {
                Assert.Contains("had more", output, StringComparison.Ordinal);
            }
        }

        Assert.Equal(["first", "more", "gone"], seen);
        Directory.Delete(folder, true);
    }

    [Theory]
    [InlineData("missing/progress", "is missing or not writable")]
    [InlineData("tmp", "is a folder")]
    public async Task A_resume_file_that_cannot_be_written_is_refused(string target, string reason)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var folder = Folder();
        var (exit, output, errors) = await BashAsync(folder, 0, $"cmd_try --cases --resume {target}");

        Assert.Equal(1, exit);
        Assert.Contains(reason, errors, StringComparison.Ordinal);
        Assert.DoesNotContain("as squirrel-worker", output, StringComparison.Ordinal);
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task The_cases_get_a_folder_of_the_worker_for_their_texts()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var folder = Folder();
        var (exit, output, errors) = await BashAsync(folder, 0, "cmd_try --cases --yes");

        Assert.True(exit == 7, errors + output);
        Assert.Contains($"chown {folder}/cases", output, StringComparison.Ordinal);
        Assert.Contains("dotnet Squirrel.Worker.dll try --cases --yes", output, StringComparison.Ordinal);
        Assert.Contains($"cases in {folder}/cases", output, StringComparison.Ordinal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(folder, "cases")));
        Directory.Delete(folder, true);
    }
}
