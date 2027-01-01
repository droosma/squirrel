using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Pipeline;

namespace Squirrel.Worker.Tests;

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class WorkFolderTests : IDisposable
{
    private const UnixFileMode Own = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly TempFolder temp = new("work-folders");
    private readonly Log log = new();

    public void Dispose() => temp.Dispose();

    private string Folder(string name, double hours = 25)
    {
        var folder = Directory.CreateDirectory(temp.At(name)).FullName;
        File.WriteAllText(Path.Combine(folder, "text.txt"), "12345");
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-hours));
        return folder;
    }

    private string[] Left() => Directory.GetFileSystemEntries(temp.FullName).Select(e => Path.GetFileName(e)).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Old_folders_with_each_prefix_go_and_the_log_says_how_many_and_how_large()
    {
        Folder(WorkFolders.Claude + "a");
        Folder(WorkFolders.YtDlp + "b");
        Folder(WorkFolders.Browser + "c");

        WorkFolders.CleanStale([temp.FullName, temp.FullName + "/", "", temp.At("missing")], log);

        Assert.Empty(Left());
        Assert.Equal(["Information: Removed 3 work folders of stopped runs (15 bytes)."], log.Lines);
    }

    [Theory]
    [InlineData(WorkFolders.Claude, 23, 25)]
    [InlineData(WorkFolders.YtDlp, 23, 25)]
    [InlineData(WorkFolders.Browser, 23, 25)]
    [InlineData(WorkFolders.Reel, 23, 25)]
    [InlineData(WorkFolders.Transcript, 0.5, 2)]
    [InlineData(WorkFolders.Things, 0.5, 2)]
    public void A_folder_goes_only_when_it_was_not_changed_for_the_age_of_its_kind(string prefix, double young, double old)
    {
        Folder(prefix + "young", young);
        Folder(prefix + "old", old);

        WorkFolders.CleanStale([temp.FullName], log);

        Assert.Equal([prefix + "young"], Left());
    }

    [Fact]
    public void Other_prefixes_files_and_links_stay()
    {
        var target = Folder("target");
        File.CreateSymbolicLink(temp.At(WorkFolders.Claude + "link"), target);
        var inside = Folder(WorkFolders.YtDlp + "old", 0);
        Directory.CreateSymbolicLink(Path.Combine(inside, "out"), target);
        Directory.SetLastWriteTimeUtc(inside, DateTime.UtcNow.AddHours(-25));
        File.WriteAllText(temp.At(WorkFolders.Browser + "file"), "x");
        File.SetLastWriteTimeUtc(temp.At(WorkFolders.Browser + "file"), DateTime.UtcNow.AddHours(-25));
        Folder("squirrel-try-x");
        Folder("Squirrel-Claude-x");
        Folder("other");

        WorkFolders.CleanStale([temp.FullName], log);

        Assert.Equal(["Squirrel-Claude-x", "other", "squirrel-browser-file", "squirrel-claude-link", "squirrel-try-x", "target"], Left());
        Assert.True(File.Exists(Path.Combine(target, "text.txt")));
        Assert.Equal(["Information: Removed 1 work folders of stopped runs (5 bytes)."], log.Lines);
    }

    [Fact]
    public void A_folder_of_another_user_stays()
    {
        Folder(WorkFolders.Claude + "a");

        WorkFolders.CleanStale([temp.FullName], log, user: uint.MaxValue - 1);

        Assert.Equal([WorkFolders.Claude + "a"], Left());
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void A_folder_that_cannot_be_removed_gives_one_warning_and_the_others_go()
    {
        var stuck = Folder(WorkFolders.Claude + "stuck");
        var locked = Directory.CreateDirectory(Path.Combine(stuck, "locked")).FullName;
        File.WriteAllText(Path.Combine(locked, "text.txt"), "x");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        Directory.SetLastWriteTimeUtc(stuck, DateTime.UtcNow.AddHours(-25));
        Folder(WorkFolders.YtDlp + "b");
        try
        {
            WorkFolders.CleanStale([temp.FullName], log);

            Assert.Equal([WorkFolders.Claude + "stuck"], Left());
            Assert.StartsWith("Warning: The work folder " + stuck, Assert.Single(log.Lines, l => l.StartsWith("Warning", StringComparison.Ordinal)));
        }
        finally
        {
            File.SetUnixFileMode(locked, Own);
        }
    }

    [Fact]
    public async Task The_worker_starts_when_the_cleaning_fails()
    {
        var closed = Directory.CreateDirectory(temp.At("closed")).FullName;
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try
        {
            var builder = Host.CreateEmptyApplicationBuilder(new());
            builder.Logging.AddProvider(log);
            builder.Services.AddSingleton(new MediaOptions { TempRoot = closed });
            builder.Services.AddHostedService<WorkFolderCleanup>();
            using var host = builder.Build();

            await host.StartAsync();
            await host.StopAsync();

            Assert.Contains(log.Lines, l => l.StartsWith("Warning: The work folders in " + closed, StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(closed, Own);
        }
    }

    [Fact]
    public async Task The_worker_cleans_the_media_folder_before_its_jobs_start_also_with_media_off()
    {
        Folder(WorkFolders.Claude + "a");
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development", ContentRootPath = temp.FullName });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory", ["Media:TempRoot"] = temp.FullName, ["Media:Enabled"] = "false",
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();

        var cleanup = Assert.Single(host.Services.GetServices<IHostedService>().OfType<WorkFolderCleanup>());
        await cleanup.StartingAsync(CancellationToken.None);

        Assert.Empty(Left());
        await cleanup.StartAsync(CancellationToken.None);
        await cleanup.StartedAsync(CancellationToken.None);
        await cleanup.StoppingAsync(CancellationToken.None);
        await cleanup.StopAsync(CancellationToken.None);
        await cleanup.StoppedAsync(CancellationToken.None);
    }

    [Fact]
    public void Each_work_folder_that_the_product_code_makes_has_its_prefix_in_the_list()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Squirrel.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var known = typeof(WorkFolders).GetFields().Where(f => f.IsLiteral).ToDictionary(f => "WorkFolders." + f.Name, f => (string)f.GetRawConstantValue()!);
        Assert.Equal(known.Values.Order(StringComparer.Ordinal), WorkFolders.All.Select(p => p.Prefix).Order(StringComparer.Ordinal));

        var makers = new Regex(@"(?:CreateTempSubdirectory\(|CreateRunFolder\(media, )([^)]*)\)");
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains("/obj/") && !f.Contains("/bin/")))
        {
            var code = File.ReadAllText(file);
            found.AddRange(makers.Matches(code).Select(m => m.Groups[1].Value));
            // A prefix that is written out, for a folder that is made in another way.
            found.AddRange(Regex.Matches(code, "\"squirrel-[a-z]+-\"").Select(m => m.Value));
        }

        Assert.NotEmpty(found);
        Assert.All(found, argument => Assert.True(
            known.ContainsKey(argument) || WorkFolders.All.Any(p => argument.StartsWith('"' + p.Prefix, StringComparison.Ordinal)),
            $"The work folder of {argument} is not in WorkFolders.All, so a killed worker leaves it for good."));
    }

    private sealed class Log : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => categoryName == typeof(WorkFolderCleanup).FullName ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{logLevel}: {formatter(state, exception)}");

        public void Dispose()
        {
        }
    }
}
