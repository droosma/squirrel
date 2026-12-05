namespace Squirrel.Tests;

using Squirrel.Core;

public class WriteRulesTests
{
    private const string App = "https://squirrel.example";
    private static readonly ExtensionOrigins Extensions = ExtensionOrigins.Parse("chrome-extension://abc/");

    private static int? Status(string?[] origins, string site = "", bool hasBody = false, string? contentType = null) =>
        WriteRules.Check(origins, site, App, Extensions, hasBody, contentType)?.StatusCode;

    [Theory]
    [InlineData("https://squirrel.example", "", true)]
    [InlineData("HTTPS://SQUIRREL.EXAMPLE", "", true)]
    [InlineData("chrome-extension://abc", "", true)]
    [InlineData("https://evil.example", "", false)]
    [InlineData("null", "same-origin", true)]
    [InlineData("null", "cross-site", false)]
    [InlineData("null", "", false)]
    public void Origin_header_is_the_app_or_an_extension(string origin, string site, bool allowed) =>
        Assert.Equal(allowed ? null : 403, Status([origin], site));

    [Theory]
    [InlineData("", true)]
    [InlineData("same-origin", true)]
    [InlineData("none", true)]
    [InlineData("cross-site", false)]
    [InlineData("same-site", false)]
    public void Without_origin_Sec_Fetch_Site_decides(string site, bool allowed) =>
        Assert.Equal(allowed ? null : 403, Status([], site));

    [Fact]
    public void Two_origin_headers_are_refused() => Assert.Equal(403, Status([App, App]));

    [Theory]
    [InlineData("application/json", null)]
    [InlineData("Application/JSON; charset=utf-8", null)]
    [InlineData("text/plain", 415)]
    [InlineData("application/x-www-form-urlencoded", 415)]
    [InlineData("application/jsonx", 415)]
    [InlineData("", 415)]
    [InlineData(null, 415)]
    public void A_body_needs_a_json_content_type(string? contentType, int? expected) =>
        Assert.Equal(expected, Status([App], hasBody: true, contentType: contentType));

    [Fact]
    public void An_empty_body_needs_no_content_type() => Assert.Null(Status([App], hasBody: false, contentType: "text/plain"));

    [Fact]
    public void Origin_is_checked_before_content_type() => Assert.Equal(403, Status(["https://evil.example"], hasBody: true, contentType: "text/plain"));

    [Fact]
    public void Refusals_carry_the_contract_error_code_and_a_message()
    {
        var origin = WriteRules.Check(["https://evil.example"], "", App, Extensions, false, null)!;
        var media = WriteRules.Check([], "", App, Extensions, true, "text/plain")!;

        Assert.Equal(new ErrorResponse("forbidden-origin", "The request must come from this site or an allowed browser extension."), origin.Body);
        Assert.Equal(new ErrorResponse("unsupported-media-type", "The body must have Content-Type: application/json."), media.Body);
    }

    [Fact]
    public void Extension_origins_are_trimmed_and_empty_entries_dropped()
    {
        var origins = ExtensionOrigins.Parse(" chrome-extension://a/ , ,moz-extension://b ");

        Assert.True(origins.Contains("chrome-extension://a"));
        Assert.True(origins.Contains("moz-extension://b"));
        Assert.False(origins.Contains(""));
        Assert.False(origins.Contains(" chrome-extension://a/ "));
    }

    [Fact]
    public void No_setting_means_no_extension_origin()
    {
        Assert.False(ExtensionOrigins.Parse(null).Contains(""));
        Assert.False(ExtensionOrigins.Parse("").Contains("chrome-extension://a"));
    }
}
