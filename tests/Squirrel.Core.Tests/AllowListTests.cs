using Squirrel.Core;

namespace Squirrel.Tests;

public class AllowListTests
{
    private static readonly AllowList Me = AllowList.Parse("github:12345678");

    private static CallerIdentity Caller(string provider, string userId) => new(provider, userId, "someone");

    [Fact]
    public void User_on_the_list_is_allowed()
    {
        Assert.Equal(Access.Allowed, Me.Check(Caller("github", "12345678")));
    }

    [Fact]
    public void User_on_the_list_is_not_an_administrator()
    {
        Assert.False(Me.IsAdmin(Caller("github", "12345678")));
    }

    [Fact]
    public void No_identity_is_unauthenticated()
    {
        Assert.Equal(Access.Unauthenticated, Me.Check(null));
    }

    [Fact]
    public void User_not_on_the_list_is_forbidden()
    {
        Assert.Equal(Access.Forbidden, Me.Check(Caller("github", "87654321")));
    }

    [Fact]
    public void Display_name_is_not_used()
    {
        var list = AllowList.Parse("aad:me@example.com");
        Assert.Equal(Access.Forbidden, list.Check(new CallerIdentity("aad", "some-id", "me@example.com")));
    }

    [Theory]
    [InlineData("ABC-def")]
    [InlineData("abc-DEF")]
    [InlineData(" abc-def")]
    [InlineData("abc-def ")]
    public void User_id_matches_exactly_with_case(string userId)
    {
        Assert.Equal(Access.Forbidden, AllowList.Parse("aad:abc-def").Check(Caller("aad", userId)));
    }

    [Theory]
    [InlineData("aad")]
    [InlineData("GitHub")]
    [InlineData(" github")]
    public void Provider_must_match_exactly(string provider)
    {
        Assert.Equal(Access.Forbidden, Me.Check(Caller(provider, "12345678")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ,  ")]
    [InlineData("12345678")]
    [InlineData(":12345678")]
    [InlineData("github:")]
    [InlineData("github:  ")]
    public void Empty_or_invalid_list_forbids_everyone(string? setting)
    {
        var list = AllowList.Parse(setting);
        Assert.True(list.IsEmpty);
        Assert.Equal(Access.Forbidden, list.Check(Caller("github", "12345678")));
    }

    [Fact]
    public void List_has_several_trimmed_entries_and_skips_invalid_ones()
    {
        var list = AllowList.Parse(" github : 12345678 , bad, aad:tid:oid ,");
        Assert.False(list.IsEmpty);
        Assert.Equal(Access.Allowed, list.Check(Caller("github", "12345678")));
        Assert.Equal(Access.Allowed, list.Check(Caller("aad", "tid:oid")));
        Assert.Equal(Access.Forbidden, list.Check(Caller("aad", "bad")));
    }

    [Fact]
    public void User_id_may_contain_a_colon()
    {
        var list = AllowList.Parse("aad:9188040d-6c67-4c5b-b112-36a304b66dad:00000000-0000-0000-0000-000000000001");
        Assert.Equal(Access.Allowed, list.Check(Caller("aad", "9188040d-6c67-4c5b-b112-36a304b66dad:00000000-0000-0000-0000-000000000001")));
        Assert.Equal(Access.Forbidden, list.Check(Caller("aad", "9188040d-6c67-4c5b-b112-36a304b66dad")));
    }
}
