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
}
