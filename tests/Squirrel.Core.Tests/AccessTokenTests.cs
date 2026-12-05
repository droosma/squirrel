using System.Text.Json;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Tests;

public class AccessTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Store : IAccessTokenStore
    {
        public List<AccessToken> Tokens { get; } = [];

        public Task CreateAsync(AccessToken token, CancellationToken cancellationToken) { Tokens.Add(token); return Task.CompletedTask; }

        public Task<AccessToken?> FindByHashAsync(string hash, CancellationToken cancellationToken) => Task.FromResult(Tokens.FirstOrDefault(t => t.Hash == hash));

        public Task<IReadOnlyList<AccessToken>> ListAsync(string provider, string userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AccessToken>>(Tokens.Where(t => t.Provider == provider && t.UserId == userId).ToList());

        public Task<bool> RevokeAsync(string provider, string userId, string id, DateTimeOffset at, CancellationToken cancellationToken)
        {
            var i = Tokens.FindIndex(t => t.Id == id && t.Provider == provider && t.UserId == userId);
            if (i >= 0)
            {
                Tokens[i] = Tokens[i] with { RevokedAt = at };
            }

            return Task.FromResult(i >= 0);
        }

        public Task TouchAsync(string id, DateTimeOffset at, CancellationToken cancellationToken)
        {
            var i = Tokens.FindIndex(t => t.Id == id);
            Tokens[i] = Tokens[i] with { LastUsedAt = at };
            return Task.CompletedTask;
        }
    }

    private static readonly CallerIdentity Me = new("github", "42", "me");

    private readonly Store store = new();
    private readonly Clock clock = new(Now);
    private readonly AccessTokenService service;
    private readonly TokenEndpoints endpoints;
    private readonly ListLogger<TokenEndpoints> logger = new();

    public AccessTokenTests()
    {
        service = new AccessTokenService(store, clock);
        endpoints = new TokenEndpoints(service, store, AllowList.Parse("github:42"), clock, logger);
    }

    [Fact]
    public void Hash_is_the_lowercase_hex_sha256()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", AccessTokenService.Hash("abc"));
    }

    [Fact]
    public async Task Create_makes_a_prefixed_url_safe_secret_and_stores_only_its_hash()
    {
        var (token, secret) = await service.CreateAsync("github", "42", "laptop", CancellationToken.None);

        Assert.Matches("^sqp_[A-Za-z0-9_-]{43}$", secret);
        Assert.Equal(AccessTokenService.Hash(secret), store.Tokens.Single().Hash);
        Assert.Matches("^[0-9a-f]{32}$", token.Id);
        Assert.Equal(("github", "42", "laptop", Now, Now.AddDays(90)), (token.Provider, token.UserId, token.Name, token.CreatedAt, token.ExpiresAt));
        Assert.NotEqual(secret, (await service.CreateAsync("github", "42", "x", CancellationToken.None)).Secret);
    }

    [Fact]
    public async Task Authenticate_accepts_live_and_rejects_every_other_case_and_touches_only_on_success()
    {
        var (live, secret) = await service.CreateAsync("github", "42", "a", CancellationToken.None);
        var (revoked, revokedSecret) = await service.CreateAsync("github", "42", "b", CancellationToken.None);
        await store.RevokeAsync("github", "42", revoked.Id, Now, CancellationToken.None);

        clock.Now = Now.AddDays(89);
        var ok = await service.AuthenticateAsync(secret, CancellationToken.None);
        Assert.Equal(live.Id, ok!.Id);
        Assert.Equal(clock.Now, ok.LastUsedAt);
        Assert.Equal(clock.Now, store.Tokens.Single(t => t.Id == live.Id).LastUsedAt);

        Assert.Null(await service.AuthenticateAsync(revokedSecret, CancellationToken.None));
        Assert.Null(store.Tokens.Single(t => t.Id == revoked.Id).LastUsedAt);
        Assert.Null(await service.AuthenticateAsync("sqp_nope", CancellationToken.None));
        // A secret without the prefix is refused before the store is asked, even when its hash is stored.
        store.Tokens.Add(live with { Id = "raw", Hash = AccessTokenService.Hash("raw-secret") });
        Assert.Null(await service.AuthenticateAsync("raw-secret", CancellationToken.None));

        clock.Now = Now.AddDays(90); // expiry instant itself is expired
        Assert.Null(await service.AuthenticateAsync(secret, CancellationToken.None));
    }

    [Fact]
    public async Task Endpoints_answer_401_without_a_caller_and_403_off_the_allow_list()
    {
        var other = new CallerIdentity("github", "99", null);
        foreach (var (caller, status) in new[] { ((CallerIdentity?)null, 401), (other, 403) })
        {
            Assert.Equal(status, (await endpoints.ListAsync(caller, CancellationToken.None)).StatusCode);
            Assert.Equal(status, (await endpoints.PostAsync(caller, """{"name":"n"}""", CancellationToken.None)).StatusCode);
            Assert.Equal(status, (await endpoints.DeleteAsync(caller, "x", CancellationToken.None)).StatusCode);
        }

        Assert.Empty(store.Tokens);
    }

    [Fact]
    public async Task An_empty_allow_list_denies_with_403_and_logs_a_warning()
    {
        var closed = new TokenEndpoints(service, store, AllowList.Parse(""), clock, logger);

        Assert.Equal(403, (await closed.ListAsync(Me, CancellationToken.None)).StatusCode);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("Auth:AllowedUsers is empty", warning.Message);
    }

    [Theory]
    [InlineData("""{"name":"a"}""", true)]
    [InlineData("""{"name":"  "}""", false)]
    [InlineData("""{"name":""}""", false)]
    [InlineData("""{}""", false)]
    [InlineData("nope", false)]
    public async Task Post_validates_the_name(string body, bool created)
    {
        var result = await endpoints.PostAsync(Me, body, CancellationToken.None);

        Assert.Equal(created ? 201 : 400, result.StatusCode);
        Assert.Equal(created ? null : "invalid-name", (result.Body as ErrorResponse)?.Error);
        Assert.Equal(created ? null : "name must be 1 to 80 characters.", (result.Body as ErrorResponse)?.Message);
    }

    [Fact]
    public async Task Post_trims_the_name_accepts_80_characters_and_refuses_81()
    {
        var result = await endpoints.PostAsync(Me, $$"""{"name":" {{new string('a', 80)}} "}""", CancellationToken.None);
        Assert.Equal(201, result.StatusCode);
        Assert.Equal(new string('a', 80), ((CreatedToken)result.Body!).Name);
        Assert.Equal(400, (await endpoints.PostAsync(Me, $$"""{"name":"{{new string('a', 81)}}"}""", CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task Post_returns_the_secret_and_list_returns_views_without_it()
    {
        var created = (CreatedToken)(await endpoints.PostAsync(Me, """{"name":"laptop"}""", CancellationToken.None)).Body!;
        clock.Now = Now.AddHours(1);
        await service.AuthenticateAsync(created.Token, CancellationToken.None);
        await store.CreateAsync(new AccessToken("o", "github", "43", "theirs", "h", Now, Now), CancellationToken.None);

        var list = await endpoints.ListAsync(Me, CancellationToken.None);

        var json = JsonSerializer.Serialize(list.Body, SquirrelJson.Options);
        Assert.DoesNotContain(created.Token, json);
        Assert.DoesNotContain("theirs", json);
        var entry = JsonDocument.Parse(json).RootElement.GetProperty("tokens").EnumerateArray().Single();
        Assert.Equal("2026-12-05T10:00:00.000Z", entry.GetProperty("createdAt").GetString());
        Assert.Equal("2027-03-05T10:00:00.000Z", entry.GetProperty("expiresAt").GetString());
        Assert.Equal("2026-12-05T11:00:00.000Z", entry.GetProperty("lastUsedAt").GetString());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("revokedAt").ValueKind);
    }

    [Fact]
    public async Task Delete_revokes_an_own_token_and_gives_404_for_another_users_or_an_unknown_id()
    {
        var created = (CreatedToken)(await endpoints.PostAsync(Me, """{"name":"n"}""", CancellationToken.None)).Body!;
        store.Tokens.Add(new AccessToken("o", "github", "43", "theirs", "h", Now, Now.AddDays(1)));

        var missing = await endpoints.DeleteAsync(Me, "o", CancellationToken.None);
        Assert.Equal(404, missing.StatusCode);
        Assert.Equal(new ErrorResponse("not-found", "No token with id 'o'."), missing.Body);
        Assert.Equal(404, (await endpoints.DeleteAsync(Me, "unknown", CancellationToken.None)).StatusCode);
        Assert.Null(store.Tokens.Single(t => t.Id == "o").RevokedAt);

        Assert.Equal(204, (await endpoints.DeleteAsync(Me, created.Id, CancellationToken.None)).StatusCode);
        Assert.Equal(Now, store.Tokens.Single(t => t.Id == created.Id).RevokedAt);
        var view = (await endpoints.ListAsync(Me, CancellationToken.None)).Body;
        Assert.Contains("2026-12-05T10:00:00.000Z", JsonSerializer.Serialize(view, SquirrelJson.Options));
    }
}
