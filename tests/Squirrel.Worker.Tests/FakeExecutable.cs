using System.Diagnostics;
using System.Runtime.Versioning;

namespace Squirrel.Tests;

/// <summary>A script that stands in for a real binary (POSIX only).</summary>
internal static class FakeExecutable
{
    /// <summary>
    /// Writes the script and makes it executable, ready to start at once. A child process does the write: when this process
    /// writes the file, a child that another test starts at that moment inherits the write handle, and the start of the script
    /// then fails with "Text file busy".
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    public static void Write(string path, string content)
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true };
        foreach (var argument in (string[])["-c", "cat > \"$1\" && chmod 700 \"$1\"", "sh", path])
        {
            start.ArgumentList.Add(argument);
        }

        using var shell = Process.Start(start)!;
        shell.StandardInput.Write(content);
        shell.StandardInput.Close();
        shell.WaitForExit();
        Assert.Equal(0, shell.ExitCode);
    }
}
