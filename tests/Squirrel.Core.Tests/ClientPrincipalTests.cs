using System.Text;
using Squirrel.Core;

namespace Squirrel.Tests;

public class ClientPrincipalTests
{
    private static readonly AllowList Me = AllowList.Parse("aad:me@example.com");

    public static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    public static string Principal(string provider, string user) =>
        Encode($$"""{"identityProvider":"{{provider}}","userId":"u1","userDetails":"{{user}}","userRoles":["anonymous","authenticated"]}""");

    [Fact]
    public void User_on_the_list_is_allowed()
    {
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Principal("aad", "me@example.com"), Me));
    }

    [Theory]
    [InlineData("ME@Example.COM")]
    [InlineData("  me@example.com ")]
    public void User_matches_case_insensitively_and_trimmed(string user)
    {
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Principal("aad", user), Me));
    }

    [Fact]
    public void User_not_on_the_list_is_forbidden()
    {
        Assert.Equal(Access.Forbidden, ClientPrincipal.Check(Principal("aad", "other@example.com"), Me));
    }

    [Theory]
    [InlineData("github")]
    [InlineData("AAD")]
    [InlineData(" aad")]
    public void Provider_must_match_exactly(string provider)
    {
        Assert.Equal(Access.Forbidden, ClientPrincipal.Check(Principal(provider, "me@example.com"), Me));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ,  ")]
    [InlineData("me@example.com")]
    [InlineData(":me@example.com")]
    [InlineData("aad:")]
    [InlineData("aad:  ")]
    public void Empty_or_invalid_list_forbids_everyone(string? setting)
    {
        var list = AllowList.Parse(setting);
        Assert.True(list.IsEmpty);
        Assert.Equal(Access.Forbidden, ClientPrincipal.Check(Principal("aad", "me@example.com"), list));
    }

    [Fact]
    public void List_has_several_trimmed_entries_and_skips_invalid_ones()
    {
        var list = AllowList.Parse(" aad : me@example.com , bad, github:dev ,");
        Assert.False(list.IsEmpty);
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Principal("aad", "me@example.com"), list));
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Principal("github", "DEV"), list));
        Assert.Equal(Access.Forbidden, ClientPrincipal.Check(Principal("aad", "bad"), list));
    }

    [Fact]
    public void User_may_contain_a_colon()
    {
        var list = AllowList.Parse("aad:a:b");
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Principal("aad", "a:b"), list));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64 !!")]
    public void Missing_or_unreadable_header_is_unauthenticated(string? header)
    {
        Assert.Equal(Access.Unauthenticated, ClientPrincipal.Check(header, Me));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"identityProvider":"aad"}""")]
    [InlineData("""{"userDetails":"me@example.com"}""")]
    [InlineData("""{"identityProvider":"aad","userDetails":1}""")]
    [InlineData("""{"identityProvider":null,"userDetails":"me@example.com"}""")]
    [InlineData("""{"identityProvider":"aad","userDetails":"  "}""")]
    [InlineData("""{"identityProvider":"","userDetails":"me@example.com"}""")]
    public void Principal_without_provider_and_user_is_unauthenticated(string json)
    {
        Assert.Equal(Access.Unauthenticated, ClientPrincipal.Check(Encode(json), Me));
    }

    [Fact]
    public void Accepts_surrounding_whitespace_in_header()
    {
        Assert.Equal(Access.Allowed, ClientPrincipal.Check("  " + Principal("aad", "me@example.com") + " ", Me));
    }
}
