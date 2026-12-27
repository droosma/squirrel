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
    [InlineData("no marker", "no marker [1][2]", "a,b")]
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

    [Theory]
    [InlineData("to the model.", "a", "to the model [1].", "a")]
    [InlineData("to the model.", "c,a,b", "to the model [1][2][3].", "c,a,b")]
    [InlineData("to the model", "a,b", "to the model [1][2]", "a,b")] // no full stop
    [InlineData("to the model?", "a", "to the model [1]?", "a")]
    [InlineData("to the model...", "a", "to the model [1]...", "a")]
    [InlineData("It says \"stop\".", "a", "It says \"stop\" [1].", "a")]
    [InlineData("It says \"stop.\"", "a", "It says \"stop.\" [1]", "a")]
    [InlineData("to the model [7].", "a,b", "to the model [1][2].", "a,b")] // the marker points to nothing
    [InlineData("to the model [1].", "a,b", "to the model [1].", "a")] // another marker is there
    [InlineData("to the model.", "b,nowhere,b", "to the model [1].", "b")] // an id that is no source, and one id twice
    [InlineData("to the model.", "nowhere", "to the model.", "")]
    [InlineData("to the model.", "", "to the model.", "")]
    [InlineData("", "a", "", "")]
    [InlineData(" [7] ", "a", "", "")]
    public void Check_puts_the_markers_of_the_citations_in_a_text_without_one(string text, string cited, string expected, string citations)
    {
        var checkedText = CitedText.Check(text, cited.Split(',', StringSplitOptions.RemoveEmptyEntries), Allowed, 100);

        Assert.Equal(expected, checkedText.Text);
        Assert.Equal(citations, string.Join(',', checkedText.Citations));
    }

    [Theory]
    [InlineData(492, 492, " [1][2].")] // fits exactly with its full stop
    [InlineData(493, 493, " [1][2]")] // one too long: the full stop goes
    [InlineData(499, 493, " [1][2]")] // 500 characters
    [InlineData(700, 493, " [1][2]")]
    public void Check_cuts_a_text_before_the_markers_that_it_adds(int length, int kept, string end)
    {
        var checkedText = CitedText.Check(new string('x', length) + ".", ["a", "b"], Allowed, 500);

        Assert.Equal(new string('x', kept) + end, checkedText.Text);
        Assert.Equal(["a", "b"], checkedText.Citations);
    }

    [Theory]
    [InlineData(10, "ab [1][2]", "a,b")]
    [InlineData(9, "ab [1][2]", "a,b")]
    [InlineData(7, "ab [1]", "a")] // no room for both markers
    [InlineData(4, "ab c", "")] // no room for a marker
    public void Check_adds_no_more_markers_than_fit(int maxLength, string expected, string citations)
    {
        var checkedText = CitedText.Check("ab cd", ["a", "b"], Allowed, maxLength);

        Assert.Equal(expected, checkedText.Text);
        Assert.Equal(citations, string.Join(',', checkedText.Citations));
    }
}
