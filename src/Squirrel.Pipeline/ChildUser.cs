using System.ComponentModel;
using System.Diagnostics;

namespace Squirrel.Pipeline;

/// <summary>
/// Runs a child as another system user through <c>doas</c> (SEC-12-05, DESIGN.md D82). A child of the worker has the worker's user id, so it
/// could read worker.env and /proc/&lt;worker&gt;/environ; the cleared environment is no boundary. The users come from the worker environment:
/// <c>SQUIRREL_MEDIA_USER</c> (yt-dlp, ffmpeg, whisper) and <c>SQUIRREL_CLAUDE_USER</c> (Claude Code, the only holder of its token).
/// Not set (tests, Windows, a dev machine): the child runs as the worker.
/// </summary>
public static class ChildUser
{
    /// <summary>Root-owned launcher (installed by squirrel-install.sh). It reads the Claude token, makes an empty working folder and runs the CLI.</summary>
    public const string ClaudeRunner = "/usr/local/lib/squirrel/squirrel-claude-run.sh";

    public static string? Media => FromEnvironment("SQUIRREL_MEDIA_USER");

    /// <summary><c>SQUIRREL_BROWSER_USER</c>: the user of agent-browser and its Chrome. It has no secrets and, by firewall rule, only public network access.</summary>
    public static string? Browser => FromEnvironment("SQUIRREL_BROWSER_USER");

    public static string? Claude => FromEnvironment("SQUIRREL_CLAUDE_USER");

    /// <summary>The value of an environment variable, or null when it is not set or empty.</summary>
    public static string? FromEnvironment(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    /// <summary>The command line that runs <paramref name="file"/> as <paramref name="user"/>, or the same command when the user is null.</summary>
    public static (string File, IEnumerable<string> Arguments) Wrap(string? user, string file, IEnumerable<string> arguments) =>
        user is null ? (file, arguments) : ("doas", ["-u", user, file, .. arguments]);

    /// <summary>Lets the media user write in a folder the worker made (the folder inherits the group of its parent, see the installer).</summary>
    public static void Share(string folder, string? mediaUser)
    {
        if (mediaUser is not null)
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        }
    }

    /// <summary>
    /// Kills every process of <paramref name="user"/>. The worker cannot signal a process of another user, so it asks doas. Only one child of
    /// each kind runs at a time (one worker loop, D50), so no other job is hit.
    /// </summary>
    public static void KillAll(string? user)
    {
        if (user is null)
        {
            return;
        }

        var (file, arguments) = Wrap(user, "/bin/kill", ["-KILL", "-1"]);
        try
        {
            using var kill = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true });
            kill?.WaitForExit(5000);
        }
        catch (Win32Exception)
        {
            // doas is missing: nothing more can be done from here.
        }
    }

}
