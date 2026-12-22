using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The estimate rules (docs/pipeline-contract.md "Estimate rules").</summary>
public class ReadingEstimatesTests
{
    [Theory]
    [InlineData("youtube", """{"duration":2520}""", null, 50_000, 2520, "watch")]
    [InlineData("podcast", null, """{"duration":3600}""", 50_000, 3600, "listen")]
    [InlineData("podcast", null, """{"title":"Episode"}""", 50_000, 2173, "read")]
    [InlineData("podcast", null, """{"duration":null}""", 50_000, 2173, "read")]
    [InlineData("web", null, null, 13_800, 600, "read")]
    [InlineData("web", null, null, 100, 60, "read")]
    [InlineData("youtube", """{"duration":0}""", null, 13_800, 600, "read")]
    [InlineData("youtube", """{"duration":12}""", null, null, 60, "watch")]
    [InlineData("web", """{"duration":2520}""", """{"duration":3600}""", 13_800, 600, "read")]
    public void The_first_rule_that_applies_gives_the_estimate(string sourceType, string? videoJson, string? episodeJson, int? textLength, int seconds, string kind)
    {
        Assert.Equal(new ReadingEstimate(seconds, kind), ReadingEstimates.From(sourceType, videoJson, episodeJson, textLength));
    }

    [Theory]
    [InlineData("web", null)]
    [InlineData("web", 0)]
    [InlineData("youtube", null)]
    [InlineData("podcast", null)]
    public void Without_text_and_duration_there_is_no_estimate(string sourceType, int? textLength)
    {
        Assert.Null(ReadingEstimates.From(sourceType, null, null, textLength));
    }
}
