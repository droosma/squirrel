using System.Diagnostics;
using System.Text;

namespace Squirrel.Pipeline;

/// <summary>
/// Runs the Claude Code CLI as a process in a new, empty temporary working directory (D21), so no CLAUDE.md, hooks or MCP config
/// from a project folder load. The directory is deleted afterwards. The process gets the environment of the worker.
/// </summary>
public sealed class ProcessClaudeCli(string path) : IClaudeCli
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public async Task<ClaudeCliResult> RunAsync(IReadOnlyList<string> arguments, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var workingDirectory = Directory.CreateTempSubdirectory("squirrel-claude-");
        try
        {
            var start = new ProcessStartInfo(path)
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
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{path}'.");
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.StandardInput.WriteAsync(stdin.AsMemory(), cancellationToken);
            process.StandardInput.Close();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"Claude Code did not finish within {timeout}.");
            }

            return new ClaudeCliResult(process.ExitCode, await stdout, await stderr);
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
}
