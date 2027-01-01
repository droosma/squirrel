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
        var workingDirectory = Directory.CreateTempSubdirectory(WorkFolders.Claude);
        try
        {
            var result = await ChildProcess.RunAsync(path, arguments, workingDirectory.FullName, timeout, cancellationToken, stdin, IsPassed, claude: true);
            return new ClaudeCliResult(result.ExitCode, result.Stdout, result.Stderr);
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
