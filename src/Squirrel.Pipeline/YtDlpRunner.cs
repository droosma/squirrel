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
        var workingDirectory = Directory.CreateTempSubdirectory("squirrel-ytdlp-");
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
                // A file can stay locked for a moment after the process ends. The OS cleans the temp folder later.
            }
        }
    }
}

/// <summary>
/// Runs a child process with a cleared environment (only <see cref="PassedNames"/>), one timeout for the whole call and a kill of the
/// whole process tree on timeout or cancel. Used for yt-dlp, ffmpeg and whisper.cpp.
/// </summary>
public static class ChildProcess
{
    private static readonly HashSet<string> PassedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "TMPDIR", "TEMP", "TMP", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR",
    };

    /// <summary>Throws <see cref="TimeoutException"/> when the process runs longer than <paramref name="timeout"/>.</summary>
    public static async Task<YtDlpResult> RunAsync(string path, IEnumerable<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var user = ChildUser.Media;
        var (file, args) = ChildUser.Wrap(user, path, arguments);
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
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
            if (variable.Key is string name && PassedNames.Contains(name))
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
            await process.WaitForExitAsync(limit.Token);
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
            throw new TimeoutException($"{Path.GetFileName(path)} did not finish within {timeout}.");
        }

        return new YtDlpResult(process.ExitCode, stdout.Result, stderr.Result);
    }
}
