using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Squirrel.Pipeline;

/// <summary>
/// The work folders of the worker in the temporary folder. A run removes its folder at its end; a killed worker leaves it,
/// so <see cref="CleanStale"/> removes it at a later start. A new kind of work folder gets its prefix here.
/// </summary>
public static class WorkFolders
{
    public const string Claude = "squirrel-claude-";
    public const string YtDlp = "squirrel-ytdlp-";
    public const string Browser = "squirrel-browser-";
    public const string Transcript = "squirrel-yt-";
    public const string Things = "squirrel-things-";
    public const string Reel = "squirrel-ig-";

    // The age keeps the folder of a second worker or of squirrel-try on the same computer. One hour is what docs/pipeline-contract.md says.
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>The exact prefixes that the product code makes, each with the time without a change after which its folder goes.</summary>
    public static IReadOnlyList<(string Prefix, TimeSpan Age)> All { get; } =
        [(Claude, Day), (YtDlp, Day), (Browser, Day), (Transcript, Hour), (Things, Hour), (Reel, Day)];

    /// <summary>
    /// Removes the old work folders of <paramref name="user"/> (default: the user of this process) from <paramref name="roots"/>: the
    /// temporary folder and <c>Media:TempRoot</c>. An empty root is skipped. Call once at worker start, before the first job. It never throws: what cannot be removed gives a warning.
    /// </summary>
    public static void CleanStale(IEnumerable<string> roots, ILogger logger, uint? user = null)
    {
        var owner = user ?? CurrentUser();
        var count = 0;
        var bytes = 0L;
        foreach (var root in roots.Where(r => r.Length > 0).Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).Distinct())
        {
            try
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                foreach (var folder in new DirectoryInfo(root).GetDirectories("squirrel-*"))
                {
                    if (!IsStale(folder, owner))
                    {
                        continue;
                    }

                    try
                    {
                        var size = Size(folder);
                        folder.Delete(recursive: true);
                        count++;
                        bytes += size;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning("The work folder {Folder} of a stopped run could not be removed: {Reason}", folder.FullName, ex.Message);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The work folders in {Folder} could not be cleaned: {Reason}", root, ex.Message);
            }
        }

        if (count > 0)
        {
            logger.LogInformation("Removed {Count} work folders of stopped runs ({Bytes} bytes).", count, bytes);
        }
    }

    private static bool IsStale(DirectoryInfo folder, uint user)
    {
        var kind = All.FirstOrDefault(p => folder.Name.StartsWith(p.Prefix, StringComparison.Ordinal));
        return kind.Prefix is not null && folder.LinkTarget is null && folder.LastWriteTimeUtc <= DateTime.UtcNow - kind.Age && IsOwnedBy(folder.FullName, user);
    }

    /// <summary>The size of the files in the folder. Links are not followed.</summary>
    private static long Size(DirectoryInfo folder) =>
        folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Sum(f => f.Length);

    // Outside Linux (a developer computer) the temporary folder belongs to one user.
    private static uint CurrentUser() => OperatingSystem.IsLinux() ? geteuid() : 0; // no-test: the tests run on Linux

    private static bool IsOwnedBy(string path, uint user)
    {
        // no-test-begin: the tests run on Linux
        if (!OperatingSystem.IsLinux())
        {
            return true;
        }
        // no-test-end

        // struct statx has the same layout on every architecture: stx_uid is the 32 bit value at offset 20.
        const int CurrentFolder = -100, NoFollow = 0x100;
        const uint WantUser = 0x8;
        var status = new byte[256];
        // no-test: statx fails only when the folder goes away between the listing and this call
        return statx(CurrentFolder, Encoding.UTF8.GetBytes(path + '\0'), NoFollow, WantUser, status) == 0 && BitConverter.ToUInt32(status, 20) == user;
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern int statx(int directory, byte[] path, int flags, uint mask, byte[] status);
}
