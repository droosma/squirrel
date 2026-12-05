using System.Collections;
using System.Diagnostics;
using System.Text;

namespace Squirrel.Pipeline;

/// <summary>
/// Runs the Claude Code CLI as a process in a new, empty temporary working directory (D21), so no CLAUDE.md, hooks or MCP config
/// from a project folder load. The directory is deleted afterwards. The process gets a minimal environment (INST-2): the operating
/// system basics, the Claude Code variables (CLAUDE_CODE_*, ANTHROPIC_*, DISABLE_UPDATES, DISABLE_AUTOUPDATER) and nothing else,
/// so the database connection string and other worker secrets never reach the CLI or the page text it reads. With <c>SQUIRREL_CLAUDE_USER</c>
/// set, the CLI runs as that user through doas (SEC-12-05, D82): the cleared environment alone is no boundary against a same-user read of
/// /proc or worker.env. The launcher <see cref="ChildUser.ClaudeRunner"/> gives it the token and an empty working folder.
/// One timeout covers the whole call, the input write and the output reads included (BUG-2, CQ-7). A CLI that exits before it read its input (broken pipe)
/// still gives its output, so its error message is not lost.
/// </summary>
public sealed class ProcessClaudeCli(string path) : IClaudeCli
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> PassedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USER", "LOGNAME", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "TMPDIR", "TEMP", "TMP",
        "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR", "COMSPEC", "PATHEXT", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
        "DISABLE_UPDATES", "DISABLE_AUTOUPDATER",
    };

    private static readonly string[] PassedPrefixes = ["CLAUDE_CODE_", "ANTHROPIC_"];

    /// <summary>True for a variable the CLI process gets from the worker's environment.</summary>
    public static bool IsPassed(string name) =>
        PassedNames.Contains(name) || PassedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var workingDirectory = Directory.CreateTempSubdirectory("squirrel-claude-");
        try
        {
            var user = ChildUser.Claude;
            var (file, args) = user is null ? (path, arguments) : ChildUser.Wrap(user, ChildUser.ClaudeRunner, [path, .. arguments]);
            var start = new ProcessStartInfo(file)
            {
                WorkingDirectory = workingDirectory.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in args)
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment.Clear();
            foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            {
                if (variable.Key is string name && IsPassed(name))
                {
                    start.Environment[name] = variable.Value as string;
                }
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{path}'.");
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await WriteInputAsync(process, stdin, limit.Token);
                await process.WaitForExitAsync(limit.Token);
                // A child that keeps the pipe open would block these reads for ever (CQ-7), so the same limit applies.
                await Task.WhenAll(stdout, stderr).WaitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                ChildUser.KillAll(user);
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The process already exited (only a background child holds the pipe), or it runs as another user and KillAll ended it.
                }

                await process.WaitForExitAsync(CancellationToken.None);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"Claude Code did not finish within {timeout}.");
            }

            return new ClaudeCliResult(process.ExitCode, stdout.Result, stderr.Result);
        }
        finally
        {
            try
            {
                workingDirectory.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A file can stay locked for a moment after the process ends. The temp folder is cleaned up by the OS later.
            }
        }
    }

    /// <summary>Writes the input and closes the stream. A broken pipe (the CLI exited early) ends the write; the output says why.</summary>
    private static async Task WriteInputAsync(Process process, string stdin, CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Broken pipe: the process does not read any more input.
        }
    }
}
