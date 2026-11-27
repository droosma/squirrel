using System.Text;
using Squirrel.Core;

namespace Squirrel.Tests;

public class ClientPrincipalTests
{
    public static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    public static string Principal(params string[] roles) =>
        Encode($$"""{"identityProvider":"aad","userId":"u1","userDetails":"me@example.com","userRoles":[{{string.Join(",", roles.Select(r => $"\"{r}\""))}}]}""");

    [Fact]
    public void Owner_role_is_allowed()
    {
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Principal("anonymous", "authenticated", "owner")));
    }

    [Fact]
    public void Owner_role_matches_case_insensitively()
    {
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Principal("authenticated", "Owner")));
    }

    [Fact]
    public void Authenticated_without_owner_is_forbidden()
    {
        Assert.Equal(Access.Forbidden, ClientPrincipal.Check(Principal("anonymous", "authenticated")));
    }

    [Fact]
    public void Authenticated_role_matches_case_insensitively()
    {
        Assert.Equal(Access.Forbidden, ClientPrincipal.Check(Principal("Authenticated")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64 !!")]
    public void Missing_or_unreadable_header_is_unauthenticated(string? header)
    {
        Assert.Equal(Access.Unauthenticated, ClientPrincipal.Check(header));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"userRoles":"owner"}""")]
    [InlineData("""{"userRoles":["anonymous"]}""")]
    [InlineData("""{"userRoles":[]}""")]
    public void Principal_without_usable_roles_is_unauthenticated(string json)
    {
        Assert.Equal(Access.Unauthenticated, ClientPrincipal.Check(Encode(json)));
    }

    [Fact]
    public void Ignores_non_string_roles()
    {
        Assert.Equal(Access.Allowed, ClientPrincipal.Check(Encode("""{"userRoles":[1,null,"owner"]}""")));
    }

    [Fact]
    public void Accepts_surrounding_whitespace_in_header()
    {
        Assert.Equal(Access.Allowed, ClientPrincipal.Check("  " + Principal("owner") + " "));
    }
}
