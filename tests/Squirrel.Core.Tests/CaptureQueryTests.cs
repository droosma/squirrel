using Squirrel.Core;

namespace Squirrel.Tests;

public class CaptureQueryTests
{
    [Fact]
    public void Defaults_to_page_size_50_and_no_filters()
    {
        var query = CaptureQuery.Parse(null, null, null, null, out var error);
        Assert.Null(error);
        Assert.Equal(new CaptureQuery(null, null, null, 50), query);
    }

    [Fact]
    public void Empty_values_count_as_absent()
    {
        Assert.Equal(new CaptureQuery(null, null, null, 50), CaptureQuery.Parse("", "", "", "", out _));
    }

    [Fact]
    public void Passes_filters_and_token()
    {
        Assert.Equal(new CaptureQuery("captured", "github", "tok", 7), CaptureQuery.Parse("captured", "github", "tok", "7", out _));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("100", 100)]
    [InlineData("101", 100)]
    [InlineData("5000", 100)]
    public void Page_size_is_capped_at_100(string pageSize, int expected)
    {
        Assert.Equal(expected, CaptureQuery.Parse(null, null, null, pageSize, out _)!.PageSize);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData(" 5")]
    [InlineData("99999999999")]
    public void Invalid_page_size_is_an_error(string pageSize)
    {
        Assert.Null(CaptureQuery.Parse(null, null, null, pageSize, out var error));
        Assert.Equal("invalid-page-size", error!.Error);
        Assert.Contains("100", error.Message);
    }
}
