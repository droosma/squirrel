using Squirrel.Pipeline;

namespace Squirrel.Worker.Tests;

public class CitedTextTests
{
    private static readonly HashSet<string> Allowed = ["a", "b", "c"];

    [Theory]
    [InlineData("x [2] y [9] z [1]", "x [1] y  z [2]", "b,a")] // an unknown number goes, the others are renumbered
    [InlineData("x [3] y [1]", "x  y [1]", "a")] // an id that is not allowed goes
    [InlineData("x [0] [99999999999] [2]", "x   [1]", "b")]
    [InlineData("x [[9]1]", "x [1]", "a")] // removing a marker makes a new one
    [InlineData("  [1] one [1] again\u0007 ", "[1] one [1] again", "a")]
    [InlineData("no marker", "no marker", "")]
    public void Check_keeps_only_markers_of_allowed_ids(string text, string expected, string citations)
    {
        var checkedText = CitedText.Check(text, ["a", "b", "unknown"], Allowed, 100);

        Assert.Equal(expected, checkedText.Text);
        Assert.Equal(citations, string.Join(',', checkedText.Citations));
    }

    [Theory]
    [InlineData("ab [1] cd [2]", 13, "ab [1] cd [2]", "a,b")] // fits
    [InlineData("ab [1] cd [2]", 12, "ab [1] cd", "a")] // cut inside a marker: before its [
    [InlineData("ab [1] cd [2]", 5, "ab", "")]
    public void Check_cuts_to_the_limit_never_inside_a_marker(string text, int maxLength, string expected, string citations)
    {
        var checkedText = CitedText.Check(text, ["a", "b"], Allowed, maxLength);

        Assert.Equal(expected, checkedText.Text);
        Assert.Equal(citations, string.Join(',', checkedText.Citations));
    }
}
