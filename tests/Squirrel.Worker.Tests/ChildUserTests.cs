using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>SEC-12-05: children run as another user through doas, and as the worker when no user is set.</summary>
public class ChildUserTests
{
    [Fact]
    public void A_user_wraps_the_command_in_doas()
    {
        var (file, arguments) = ChildUser.Wrap("squirrel-media", "/usr/bin/ffmpeg", ["-i", "a b.mp3"]);

        Assert.Equal("doas", file);
        Assert.Equal(["-u", "squirrel-media", "/usr/bin/ffmpeg", "-i", "a b.mp3"], arguments);
    }

    [Fact]
    public void No_user_leaves_the_command_alone()
    {
        var (file, arguments) = ChildUser.Wrap(null, "/usr/bin/ffmpeg", ["-i", "a.mp3"]);

        Assert.Equal("/usr/bin/ffmpeg", file);
        Assert.Equal(["-i", "a.mp3"], arguments);
    }

    [Fact]
    public void An_environment_variable_gives_the_user_and_an_empty_one_gives_none()
    {
        Environment.SetEnvironmentVariable("SQUIRREL_TEST_CHILD_USER", "squirrel-media");
        Assert.Equal("squirrel-media", ChildUser.FromEnvironment("SQUIRREL_TEST_CHILD_USER"));
        Environment.SetEnvironmentVariable("SQUIRREL_TEST_CHILD_USER", "");
        Assert.Null(ChildUser.FromEnvironment("SQUIRREL_TEST_CHILD_USER"));
        Environment.SetEnvironmentVariable("SQUIRREL_TEST_CHILD_USER", null);
        Assert.Null(ChildUser.FromEnvironment("SQUIRREL_TEST_CHILD_USER"));
    }

    [Fact]
    public void Share_opens_the_folder_to_the_group_only_for_a_media_user()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var folder = Directory.CreateTempSubdirectory("squirrel-childuser-");
        try
        {
            File.SetUnixFileMode(folder.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            ChildUser.Share(folder.FullName, null);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder.FullName));

            ChildUser.Share(folder.FullName, "squirrel-media");
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute,
                File.GetUnixFileMode(folder.FullName));
        }
        finally
        {
            folder.Delete();
        }
    }

    [Fact]
    public void KillAll_without_a_user_does_nothing()
    {
        ChildUser.KillAll(null);
    }
}
