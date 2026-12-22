using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET /api/recall (capture contract v9): access, validation, the caller's scope and the response shape.</summary>
public class RecallEndpointsTests
{
    private static readonly CallerIdentity A = new("github", "11111111", "instance owner");
    private static readonly CallerIdentity B = new("github", "22222222", "second user");

    private readonly FakeRecallStore store = new();
    private readonly RecallEndpoints endpoints;

    public RecallEndpointsTests() =>
        endpoints = new RecallEndpoints(new RecallService(store), AllowList.Parse("github:11111111,github:22222222"),
            OwnerPolicy.FromConfiguration("github:11111111", null), new ListLogger<RecallEndpoints>());

    /// <summary>Holds one item of A and answers it to A's scope only.</summary>
    private sealed class FakeRecallStore : IRecallStore
    {
        public List<(OwnerScope Scope, RecallQuery Query)> Calls { get; } = [];

        public Task<RecallResult> SearchAsync(OwnerScope scope, RecallQuery query, CancellationToken cancellationToken)
        {
            Calls.Add((scope, query));
            RecallItemHit[] items = scope.Owner == new ItemOwner("github", "11111111")
                ? [new("a-item", "T", "web", "2026-12-01T00:00:00.000Z", false, 0.5, [RecallFields.Title], "T")]
                : [];
            return Task.FromResult(new RecallResult(items, [], [], []));
        }
    }

    private Task<EndpointResult> Search(CallerIdentity? caller, string? q, string? limit = null) =>
        endpoints.SearchAsync(caller, name => (name == "q" ? q : name == "limit" ? limit : null) is { } value ? [value] : [], CancellationToken.None);

    private static JsonElement Json(EndpointResult result) =>
        JsonDocument.Parse(JsonSerializer.Serialize(result.Body, SquirrelJson.Options)).RootElement;

    [Fact]
    public async Task The_response_has_the_contract_shape_with_the_query_as_sent()
    {
        var result = await Search(A, "kleppmann retries");

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(["query", "items", "claims", "entities", "topics"], Json(result).EnumerateObject().Select(p => p.Name));
        Assert.Equal("kleppmann retries", Json(result).GetProperty("query").GetString());
        Assert.Equal("a-item", Json(result).GetProperty("items")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task B_never_gets_A_items()
    {
        Assert.Empty(Json(await Search(B, "t")).GetProperty("items").EnumerateArray());

        // Only the instance owner sees items with no owner (D98).
        Assert.Equal(new OwnerScope(new ItemOwner("github", "22222222"), false), Assert.Single(store.Calls).Scope);
        await Search(A, "t");
        Assert.Equal(new OwnerScope(new ItemOwner("github", "11111111"), true), store.Calls[1].Scope);
    }

    [Fact]
    public async Task No_login_gives_401_and_an_unlisted_user_403_before_validation()
    {
        Assert.Equal(new EndpointResult(401, null), await Search(null, null));
        Assert.Equal(new EndpointResult(403, null), await Search(new CallerIdentity("github", "3", null), null));
        Assert.Empty(store.Calls);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("x", "abc")]
    [InlineData("x", "")]
    [InlineData("x", "0")]
    [InlineData("x", "-1")]
    [InlineData("x", "1.5")]
    public async Task An_invalid_q_or_limit_gives_400_invalid_query(string? q, string? limit)
    {
        var result = await Search(A, q, limit);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid-query", Json(result).GetProperty("error").GetString());
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task A_q_of_200_characters_passes_and_201_gives_400()
    {
        Assert.Equal(200, (await Search(A, new string('x', 200))).StatusCode);
        Assert.Equal(400, (await Search(A, new string('x', 201))).StatusCode);
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData("1", 1)]
    [InlineData("50", 50)]
    [InlineData("500", 50)]
    [InlineData("99999999999999999999", 50)]
    public async Task The_limit_defaults_to_20_and_is_capped_at_50(string? limit, int expected)
    {
        Assert.Equal(200, (await Search(A, "x", limit)).StatusCode);
        Assert.Equal(expected, Assert.Single(store.Calls).Query.Limit);
    }

    [Fact]
    public async Task The_service_caps_the_limit_and_refuses_one_below_1()
    {
        var service = new RecallService(store);
        var scope = new OwnerScope(new ItemOwner("github", "11111111"), false);

        await service.SearchAsync(scope, "x", 500, CancellationToken.None);

        Assert.Equal(50, Assert.Single(store.Calls).Query.Limit);
        await Assert.ThrowsAsync<InvalidRecallQueryException>(() => service.SearchAsync(scope, "x", 0, CancellationToken.None));
    }

    [Fact]
    public async Task A_NUL_in_q_does_not_reach_the_store()
    {
        Assert.Equal(200, (await Search(A, "a\0b")).StatusCode);
        Assert.Equal("ab", Assert.Single(store.Calls).Query.Text);
    }
}
