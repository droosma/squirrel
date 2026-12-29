using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class ClaudeLimitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("You've hit your limit \u00b7 resets Jan 1, 2027, 3am (Europe/Amsterdam)", "2027-01-01T02:00:00Z")]
    [InlineData("resets Jan 1, 3am (Europe/Amsterdam)", "2027-01-01T02:00:00Z")]
    [InlineData("resets Dec 31 at 11:30pm (UTC)", "2026-12-31T23:30:00Z")]
    [InlineData("resets 3pm (Europe/Amsterdam)", "2026-12-29T14:00:00Z")]
    [InlineData("resets 12am (UTC)", "2026-12-30T00:00:00Z")]
    [InlineData("resets 12pm (UTC)", "2026-12-30T12:00:00Z")]
    [InlineData("usage limit reached", null)]
    [InlineData("resets 3am", null)]
    [InlineData("resets 3am (Mars/Base)", null)]
    [InlineData("resets 13am (UTC)", null)]
    [InlineData("resets Foo 1, 3am (UTC)", null)]
    [InlineData("resets Jan 1, 2026, 3am (UTC)", null)]
    [InlineData("resets Mar 1, 3am (UTC)", null)]
    [InlineData(null, null)]
    public void It_reads_the_time_that_the_limit_names(string? message, string? expected) =>
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), ClaudeLimit.ResetsAt(message, Now));
}
