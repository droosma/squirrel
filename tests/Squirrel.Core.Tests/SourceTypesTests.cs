using Squirrel.Core;

namespace Squirrel.Tests;

public class SourceTypesTests
{
    [Theory]
    [InlineData("https://github.com/owner/repo", "github")]
    [InlineData("https://gist.github.com/owner/1", "github")]
    [InlineData("https://arxiv.org/abs/2401.00001", "arxiv")]
    [InlineData("https://export.arxiv.org/abs/2401.00001", "arxiv")]
    [InlineData("https://www.youtube.com/watch?v=abc", "youtube")]
    [InlineData("https://m.youtube.com/watch?v=abc", "youtube")]
    [InlineData("https://youtu.be/abc", "youtube")]
    [InlineData("https://www.reddit.com/r/dotnet/comments/x", "reddit")]
    [InlineData("https://old.reddit.com/r/dotnet", "reddit")]
    [InlineData("https://redd.it/abc", "reddit")]
    [InlineData("https://www.instagram.com/reel/abc/", "instagram")]
    [InlineData("https://pca.st/episode/abc", "podcast")]
    [InlineData("https://podcasts.apple.com/nl/podcast/x/id1?i=2", "podcast")]
    [InlineData("https://pocketcasts.com/podcast/x", "podcast")]
    [InlineData("https://play.pocketcasts.com/podcasts/x", "podcast")]
    [InlineData("https://GitHub.COM/owner/repo", "github")]
    [InlineData("https://github.com./owner/repo", "github")]
    public void Maps_known_hosts_and_their_subdomains(string url, string expected)
    {
        Assert.Equal(expected, SourceTypes.FromUrl(url));
    }

    [Theory]
    [InlineData("https://example.com/article")]
    [InlineData("https://notgithub.com/owner/repo")]
    [InlineData("https://github.com.evil.example/x")]
    [InlineData("https://owner.github.io/site")]
    [InlineData("https://myyoutube.com/x")]
    [InlineData("not a url")]
    public void Everything_else_is_web(string url)
    {
        Assert.Equal("web", SourceTypes.FromUrl(url));
    }
}
