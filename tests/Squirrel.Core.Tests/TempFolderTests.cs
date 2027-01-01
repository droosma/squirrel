namespace Squirrel.Tests;

public class TempFolderTests
{
    [Fact]
    public void A_test_that_throws_leaves_nothing()
    {
        var path = "";

        Assert.Throws<InvalidOperationException>(void () =>
        {
            using var folder = new TempFolder("thrown");
            path = folder.FullName;
            File.WriteAllText(folder.At("file"), "x");
            throw new InvalidOperationException();
        });

        Assert.StartsWith("squirrel-thrown-", Path.GetFileName(path), StringComparison.Ordinal);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task A_folder_that_is_held_for_a_moment_goes_when_it_is_free()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = new TempFolder("held");
        var held = Held(folder);
        var release = Task.Run(async () =>
        {
            await Task.Delay(300);
            Release(held);
        });

        folder.Dispose();
        await release;

        Assert.False(Directory.Exists(folder.FullName));
    }

    [Fact]
    public void A_folder_that_stays_held_is_reported_with_its_name()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return;
        }

        var folder = new TempFolder("stuck");
        var held = Held(folder);

        var error = Assert.Throws<IOException>(folder.Dispose);
        Release(held);
        folder.Dispose();

        Assert.Contains(folder.FullName, error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(folder.FullName));
    }

    private static void Release(string held)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string Held(TempFolder folder)
    {
        var held = Directory.CreateDirectory(folder.At("held")).FullName;
        File.WriteAllText(Path.Combine(held, "file"), "x");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        return held;
    }
}
