using System.Text;
using Squirrel.Api;
using Squirrel.Core;

namespace Squirrel.Tests;

public class SwaClientPrincipalTests
{
    public static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    public static string Principal(string provider, string userId, string userDetails = "me@example.com") =>
        Encode($$"""{"identityProvider":"{{provider}}","userId":"{{userId}}","userDetails":"{{userDetails}}","userRoles":["anonymous","authenticated"]}""");

    [Fact]
    public void Reads_provider_user_id_and_display_name()
    {
        Assert.Equal(new CallerIdentity("aad", "d75b260a64504067bfc5b2905e3b8182", "me@example.com"), SwaClientPrincipal.Read(Principal("aad", "d75b260a64504067bfc5b2905e3b8182")));
    }

    [Fact]
    public void Keeps_the_case_of_the_user_id()
    {
        Assert.Equal("AbC", SwaClientPrincipal.Read(Principal("github", "AbC"))!.UserId);
    }

    [Fact]
    public void Display_name_is_optional()
    {
        Assert.Equal(new CallerIdentity("aad", "u1", null), SwaClientPrincipal.Read(Encode("""{"identityProvider":"aad","userId":"u1"}""")));
    }

    [Fact]
    public void Accepts_surrounding_whitespace_in_header()
    {
        Assert.Equal("u1", SwaClientPrincipal.Read("  " + Principal("aad", "u1") + " ")!.UserId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64 !!")]
    public void Missing_or_unreadable_header_is_null(string? header)
    {
        Assert.Null(SwaClientPrincipal.Read(header));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"identityProvider":"aad"}""")]
    [InlineData("""{"userId":"u1"}""")]
    [InlineData("""{"identityProvider":"aad","userDetails":"me@example.com"}""")]
    [InlineData("""{"identityProvider":"aad","userId":1}""")]
    [InlineData("""{"identityProvider":null,"userId":"u1"}""")]
    [InlineData("""{"identityProvider":"aad","userId":"  "}""")]
    [InlineData("""{"identityProvider":"","userId":"u1"}""")]
    public void Principal_without_provider_and_user_id_is_null(string json)
    {
        Assert.Null(SwaClientPrincipal.Read(Encode(json)));
    }
}
