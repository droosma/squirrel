using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET/POST/DELETE /api/tokens through the web host (docs/capture-contract.md v6, D68).</summary>
public class TokenTests : IClassFixture<TokenTests.Host>
{
    public sealed class Host : IDisposable
    {
        public WebHostFactory Factory { get; } = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43"));

        public void Dispose() => Factory.Dispose();
    }

    private readonly HttpClient client;
    private readonly IServiceProvider services;

    public TokenTests(Host host)
    {
        client = host.Factory.Client();
        services = host.Factory.Services;
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user, string? json = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        return client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Theory]
    [InlineData("GET", null, HttpStatusCode.Unauthorized)]
    [InlineData("POST", null, HttpStatusCode.Unauthorized)]
    [InlineData("DELETE", null, HttpStatusCode.Unauthorized)]
    [InlineData("GET", "github:99", HttpStatusCode.Forbidden)]
    [InlineData("POST", "github:99", HttpStatusCode.Forbidden)]
    [InlineData("DELETE", "github:99", HttpStatusCode.Forbidden)]
    public async Task A_caller_without_login_or_off_the_allow_list_gets_401_or_403(string method, string? user, HttpStatusCode expected)
    {
        var response = await Send(new HttpMethod(method), method == "DELETE" ? "/api/tokens/x" : "/api/tokens", user, method == "POST" ? """{"name":"n"}""" : null);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Create_returns_the_secret_once_and_list_never_does()
    {
        var created = await Send(HttpMethod.Post, "/api/tokens", "github:42", """{"name":" laptop "}""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await Json(created);
        var secret = body.GetProperty("token").GetString()!;
        Assert.StartsWith("sqp_", secret);
        Assert.Equal("laptop", body.GetProperty("name").GetString());

        var listText = await (await Send(HttpMethod.Get, "/api/tokens", "github:42")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, listText);
        Assert.DoesNotContain("hash", listText, StringComparison.OrdinalIgnoreCase);
        var entry = JsonDocument.Parse(listText).RootElement.GetProperty("tokens").EnumerateArray().Single(t => t.GetProperty("id").GetString() == body.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("lastUsedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("revokedAt").ValueKind);
        Assert.False(entry.TryGetProperty("token", out _));

        var stored = await services.GetRequiredService<IAccessTokenStore>().FindByHashAsync(AccessTokenService.Hash(secret), CancellationToken.None);
        Assert.Equal(("github", "42"), (stored!.Provider, stored.UserId));
    }

    [Theory]
    [InlineData("""{"name":""}""")]
    [InlineData("""{"name":"   "}""")]
    [InlineData("""{}""")]
    [InlineData("not json")]
    public async Task An_empty_or_missing_name_is_400(string body) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/tokens", "github:42", body)).StatusCode);

    [Fact]
    public async Task A_name_of_81_characters_is_400_and_80_is_accepted()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/tokens", "github:42", $$"""{"name":"{{new string('a', 81)}}"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, "/api/tokens", "github:42", $$"""{"name":"{{new string('a', 80)}}"}""")).StatusCode);
    }

    [Fact]
    public async Task A_user_lists_and_revokes_only_their_own_tokens()
    {
        var mine = (await Json(await Send(HttpMethod.Post, "/api/tokens", "github:42", """{"name":"mine"}"""))).GetProperty("id").GetString()!;
        var theirs = (await Json(await Send(HttpMethod.Post, "/api/tokens", "github:43", """{"name":"theirs"}"""))).GetProperty("id").GetString()!;

        var list = await Json(await Send(HttpMethod.Get, "/api/tokens", "github:42"));
        var ids = list.GetProperty("tokens").EnumerateArray().Select(t => t.GetProperty("id").GetString()).ToList();
        Assert.Contains(mine, ids);
        Assert.DoesNotContain(theirs, ids);

        var refused = await Send(HttpMethod.Delete, $"/api/tokens/{theirs}", "github:42");
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal("not-found", (await Json(refused)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/api/tokens/unknown", "github:42")).StatusCode);
        var stillLive = (await Json(await Send(HttpMethod.Get, "/api/tokens", "github:43"))).GetProperty("tokens").EnumerateArray().Single(t => t.GetProperty("id").GetString() == theirs);
        Assert.Equal(JsonValueKind.Null, stillLive.GetProperty("revokedAt").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/tokens/{mine}", "github:42")).StatusCode);
        var revoked = (await Json(await Send(HttpMethod.Get, "/api/tokens", "github:42"))).GetProperty("tokens").EnumerateArray().Single(t => t.GetProperty("id").GetString() == mine);
        Assert.Equal(JsonValueKind.String, revoked.GetProperty("revokedAt").ValueKind);
    }
}
