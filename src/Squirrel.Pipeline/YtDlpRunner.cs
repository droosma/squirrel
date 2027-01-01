using System.Collections;
using System.Diagnostics;
using System.Text;

namespace Squirrel.Pipeline;

/// <summary>The result of one yt-dlp call.</summary>
public sealed record YtDlpResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Runs yt-dlp (D74, D75). A fake replaces it in tests.</summary>
public interface IYtDlpRunner
{
    /// <summary>Runs yt-dlp with the arguments. Throws <see cref="TimeoutException"/> when it takes longer than <paramref name="timeout"/>.</summary>
    Task<YtDlpResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>The output of <c>yt-dlp --version</c>, read once.</summary>
    Task<string> VersionAsync(CancellationToken cancellationToken);
}

/// <summary>
/// yt-dlp as a child process: a cleared environment (no connection string, no Claude token), a new empty temp folder as working
/// directory that is deleted afterwards, one timeout for the whole call, and a kill of the whole process tree on timeout or cancel.
/// </summary>
public sealed class YtDlpRunner(string path) : IYtDlpRunner
{
    private string? version;

    public async Task<string> VersionAsync(CancellationToken cancellationToken)
    {
        if (version is null)
        {
            var result = await RunAsync(["--version"], TimeSpan.FromSeconds(30), cancellationToken);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"yt-dlp --version failed: {result.Stderr.Trim()}");
            }

            version = result.Stdout.Trim();
        }

        return version;
    }

    public async Task<YtDlpResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var workingDirectory = Directory.CreateTempSubdirectory(WorkFolders.YtDlp);
        try
        {
            ChildUser.Share(workingDirectory.FullName, ChildUser.Media);
            return await ChildProcess.RunAsync(path, arguments, workingDirectory.FullName, timeout, cancellationToken);
        }
        finally
        {
            try
            {
                workingDirectory.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A file can stay locked for a moment after the process ends. A later worker start removes the folder (WorkFolders).
            }
        }
    }
}

/// <summary>
/// Runs a child process with a cleared environment (<paramref name="isPassed"/> picks the variables it gets; default: the operating system basics),
/// one timeout for the whole call (the input write and the output reads included) and a kill of the whole process tree on timeout or cancel.
/// Used for yt-dlp, ffmpeg, whisper.cpp and the Claude Code CLI. A child that exits before it read its input (broken pipe) still gives its output.
/// </summary>
public static class ChildProcess
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> PassedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "TMPDIR", "TEMP", "TMP", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR",
    };

    /// <summary>Throws <see cref="TimeoutException"/> when the process runs longer than <paramref name="timeout"/>.</summary>
    public static async Task<YtDlpResult> RunAsync(string path, IEnumerable<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken,
        string? stdin = null, Func<string, bool>? isPassed = null, bool claude = false, bool browser = false)
    {
        isPassed ??= PassedNames.Contains;
        var user = claude ? ChildUser.Claude : browser ? ChildUser.Browser : ChildUser.Media;
        var (file, args) = claude
            ? user is null ? (path, arguments) : ChildUser.Wrap(user, ChildUser.ClaudeRunner, [path, .. arguments])
            : ChildUser.Wrap(user, path, arguments);
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (stdin is not null)
        {
            start.StandardInputEncoding = Utf8;
        }

        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Clear();
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            if (variable.Key is string name && isPassed(name))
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
            if (stdin is not null)
            {
                await WriteInputAsync(process, stdin, limit.Token);
            }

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
            catch (Exception ex) when (IsKillRace(ex))
            {
                // The process already exited (only a background child holds the pipe), or it runs as another user and KillAll ended it.
            }

            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(path)} did not finish within {timeout}.");
        }

        return new YtDlpResult(process.ExitCode, stdout.Result, stderr.Result);
    }

    /// <summary>Kill(true) on a child of another user (doas) throws an AggregateException that wraps the Win32Exception.</summary>
    internal static bool IsKillRace(Exception ex) =>
        ex is InvalidOperationException or System.ComponentModel.Win32Exception
        || ex is AggregateException agg && agg.InnerExceptions.All(e => e is InvalidOperationException or System.ComponentModel.Win32Exception);

    /// <summary>Writes the input and closes the stream. A broken pipe (the child exited early) ends the write; the output says why.</summary>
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
