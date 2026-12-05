using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared AccessTokenStore suite (D68): create, find by hash, per-user list, revoke, touch, expiry through the service.</summary>
public abstract class AccessTokenStoreContract
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    /// <summary>An empty token store.</summary>
    protected abstract Task<IAccessTokenStore> EmptyStoreAsync();

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static AccessToken Token(string id, string provider = "github", string user = "42", DateTimeOffset? created = null) =>
        new(id, provider, user, "name " + id, AccessTokenService.Hash("secret-" + id), created ?? Now, (created ?? Now).AddDays(90));

    [Fact]
    public async Task A_created_token_is_found_by_its_hash_only()
    {
        var store = await EmptyStoreAsync();
        await store.CreateAsync(Token("a"), CancellationToken.None);

        Assert.Equal(Token("a"), await store.FindByHashAsync(AccessTokenService.Hash("secret-a"), CancellationToken.None));
        Assert.Null(await store.FindByHashAsync("secret-a", CancellationToken.None));
        Assert.Null(await store.FindByHashAsync(AccessTokenService.Hash("other"), CancellationToken.None));
    }

    [Fact]
    public async Task A_second_token_with_the_same_hash_is_refused()
    {
        var store = await EmptyStoreAsync();
        await store.CreateAsync(Token("a"), CancellationToken.None);

        await Assert.ThrowsAnyAsync<Exception>(() => store.CreateAsync(Token("a") with { Id = "b" }, CancellationToken.None));
    }

    [Fact]
    public async Task List_returns_only_the_tokens_of_the_user_newest_first()
    {
        var store = await EmptyStoreAsync();
        await store.CreateAsync(Token("old", created: Now), CancellationToken.None);
        await store.CreateAsync(Token("new", created: Now.AddHours(1)), CancellationToken.None);
        await store.CreateAsync(Token("other-user", user: "43"), CancellationToken.None);
        await store.CreateAsync(Token("other-provider", provider: "aad"), CancellationToken.None);

        var list = await store.ListAsync("github", "42", CancellationToken.None);

        Assert.Equal(["new", "old"], list.Select(t => t.Id));
    }

    [Fact]
    public async Task Revoke_by_another_user_changes_nothing_and_reports_false()
    {
        var store = await EmptyStoreAsync();
        await store.CreateAsync(Token("a"), CancellationToken.None);

        Assert.False(await store.RevokeAsync("github", "43", "a", Now, CancellationToken.None));
        Assert.False(await store.RevokeAsync("aad", "42", "a", Now, CancellationToken.None));
        Assert.False(await store.RevokeAsync("github", "42", "missing", Now, CancellationToken.None));

        Assert.Null((await store.FindByHashAsync(AccessTokenService.Hash("secret-a"), CancellationToken.None))!.RevokedAt);
    }

    [Fact]
    public async Task Revoke_sets_the_time_once_and_repeating_it_keeps_the_first_time()
    {
        var store = await EmptyStoreAsync();
        await store.CreateAsync(Token("a"), CancellationToken.None);

        Assert.True(await store.RevokeAsync("github", "42", "a", Now.AddMinutes(1), CancellationToken.None));
        Assert.True(await store.RevokeAsync("github", "42", "a", Now.AddMinutes(9), CancellationToken.None));

        Assert.Equal(Now.AddMinutes(1), (await store.ListAsync("github", "42", CancellationToken.None)).Single().RevokedAt);
    }

    [Fact]
    public async Task Touch_sets_last_used_and_an_unknown_id_is_ignored()
    {
        var store = await EmptyStoreAsync();
        await store.CreateAsync(Token("a"), CancellationToken.None);

        await store.TouchAsync("a", Now.AddMinutes(5), CancellationToken.None);
        await store.TouchAsync("missing", Now, CancellationToken.None);

        Assert.Equal(Now.AddMinutes(5), (await store.ListAsync("github", "42", CancellationToken.None)).Single().LastUsedAt);
    }

    [Fact]
    public async Task The_secret_shows_once_has_the_format_and_is_stored_only_as_a_hash()
    {
        var store = await EmptyStoreAsync();
        var service = new AccessTokenService(store, new Clock(Now));

        var (token, secret) = await service.CreateAsync("github", "42", "laptop", CancellationToken.None);

        Assert.Matches("^sqp_[A-Za-z0-9_-]{43}$", secret); // 32 bytes in base64url, no padding
        Assert.Equal(AccessTokenService.Hash(secret), token.Hash);
        Assert.Matches("^[0-9a-f]{64}$", token.Hash);
        Assert.Equal(Now.AddDays(90), token.ExpiresAt);
        var stored = (await store.ListAsync("github", "42", CancellationToken.None)).Single();
        Assert.DoesNotContain(secret, string.Join('|', stored.Id, stored.Name, stored.Hash));
        Assert.NotEqual(secret, (await service.CreateAsync("github", "42", "again", CancellationToken.None)).Secret);
    }

    [Fact]
    public async Task Authenticate_accepts_a_live_token_and_rejects_unknown_revoked_and_expired_ones()
    {
        var store = await EmptyStoreAsync();
        var clock = new Clock(Now);
        var service = new AccessTokenService(store, clock);
        var (live, liveSecret) = await service.CreateAsync("github", "42", "live", CancellationToken.None);
        var (revoked, revokedSecret) = await service.CreateAsync("github", "42", "revoked", CancellationToken.None);
        await store.RevokeAsync("github", "42", revoked.Id, Now, CancellationToken.None);

        clock.Now = Now.AddDays(1);
        Assert.Equal(live.Id, (await service.AuthenticateAsync(liveSecret, CancellationToken.None))!.Id);
        Assert.Equal(clock.Now, (await store.ListAsync("github", "42", CancellationToken.None)).Single(t => t.Id == live.Id).LastUsedAt);
        Assert.Null(await service.AuthenticateAsync(revokedSecret, CancellationToken.None));
        Assert.Null(await service.AuthenticateAsync("sqp_unknown", CancellationToken.None));
        Assert.Null(await service.AuthenticateAsync("not-a-token", CancellationToken.None));

        clock.Now = Now.AddDays(90);
        Assert.Null(await service.AuthenticateAsync(liveSecret, CancellationToken.None));
    }
}
