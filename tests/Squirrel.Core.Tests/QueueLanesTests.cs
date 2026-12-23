using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>Lane names (docs/pipeline-contract.md, "Queue message") and the Worker:Lanes setting.</summary>
public class QueueLanesTests
{
    [Theory]
    [InlineData("a", true)]
    [InlineData("slow2", true)]
    [InlineData("abcdefghij0123456789", true)]
    [InlineData("abcdefghij01234567890", false)]
    [InlineData("", false)]
    [InlineData("Slow", false)]
    [InlineData("a-b", false)]
    [InlineData("a b", false)]
    [InlineData("é", false)]
    [InlineData("poison", false)]
    [InlineData("default", false)]
    [InlineData("`", false)]
    [InlineData("{", false)]
    [InlineData("/", false)]
    [InlineData(":", false)]
    [InlineData("z9", true)]
    [InlineData("0", true)]
    public void A_lane_name_is_1_to_20_lowercase_letters_or_digits_and_not_reserved(string lane, bool valid) =>
        Assert.Equal(valid, QueueLanes.IsValid(lane));

    [Theory]
    [InlineData("youtube", "media")]
    [InlineData("podcast", "media")]
    [InlineData("web", null)]
    [InlineData("github", null)]
    public void Only_youtube_and_podcast_items_get_lane_media(string sourceType, string? lane) => Assert.Equal(lane, QueueLanes.For(sourceType));

    [Theory]
    [InlineData("instagram", "https://www.instagram.com/reel/abc/", "media")]
    [InlineData("instagram", "https://www.instagram.com/reels/abc/", "media")]
    [InlineData("instagram", "https://www.instagram.com/p/abc/", "media")]
    [InlineData("instagram", "https://www.instagram.com/nick/p/abc/", "media")]
    [InlineData("instagram", "https://www.instagram.com/someone/", null)]
    [InlineData("instagram", "not a url", null)]
    [InlineData("web", "https://example.com/reel/abc/", null)]
    public void Only_instagram_urls_that_may_be_a_reel_get_lane_media(string sourceType, string url, string? lane) => Assert.Equal(lane, QueueLanes.For(sourceType, url));

    [Fact]
    public void The_worker_polls_ask_then_default_then_media_unless_configured()
    {
        Assert.Equal("ask,default,media,knowledge", new WorkerOptions().Lanes);
        Assert.Equal(["ask", null, "media", "knowledge"], QueueLanes.Parse(new WorkerOptions().Lanes));
    }

    [Theory]
    [InlineData("default,media,knowledge", "ask,default,media,knowledge")]
    [InlineData("default,media", "default,media")]
    [InlineData("default, media, knowledge", "default, media, knowledge")]
    [InlineData("default", "default")]
    public void Only_exactly_the_previous_default_is_read_as_the_new_default(string configured, string read) =>
        Assert.Equal(read, new WorkerOptions { Lanes = configured }.Lanes);

    [Fact]
    public void The_setting_lists_lanes_in_priority_order_with_default_as_null()
    {
        Assert.Equal(["fast", null, "slow"], QueueLanes.Parse(" fast , default,slow,fast"));
        Assert.Equal([(string?)null], QueueLanes.Parse("default"));
        Assert.Equal([(string?)null], QueueLanes.Parse(" , "));
    }

    [Fact]
    public void An_invalid_lane_in_the_setting_is_an_error_that_names_it()
    {
        var error = Assert.Throws<ArgumentException>(() => QueueLanes.Parse("default,Bad"));

        Assert.Contains("'Bad'", error.Message);
    }
}
