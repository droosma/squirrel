namespace Squirrel.Tests;

[CollectionDefinition(nameof(SettingsWatcherTests), DisableParallelization = true)]
[Collection(nameof(SettingsWatcherTests))]
public sealed class SettingsWatcherTests
{
    [Fact]
    public void Hosts_of_the_tests_do_not_watch_their_settings_files()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var hosts = new List<WebHostFactory>();
        try
        {
            var before = InotifyInstances();
            for (var i = 0; i < 20; i++)
            {
                hosts.Add(new WebHostFactory());
                _ = hosts[^1].Services;
            }

            Assert.InRange(InotifyInstances() - before, int.MinValue, 5);
        }
        finally
        {
            hosts.ForEach(host => host.Dispose());
        }
    }

    private static int InotifyInstances() =>
        Directory.GetFiles("/proc/self/fd").Count(fd => new FileInfo(fd).LinkTarget?.EndsWith("anon_inode:inotify", StringComparison.Ordinal) == true);
}
