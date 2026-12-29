using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared UserLogins suite (D1030, capture contract "Sign-in"). Every adapter passes it.</summary>
public abstract class UserLoginsContract
{
    private static readonly DateTimeOffset Made = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Added = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly ItemOwner Me = new("github", "1");
    private static readonly ItemOwner Other = new("github", "2");
    private static readonly IReadOnlySet<string> Both = new HashSet<string> { "github", "aad" };

    private readonly FakeClock clock = new();

    /// <summary>An empty user store and its logins.</summary>
    protected abstract Task<(IUserStore Users, IUserLogins Logins)> EmptyStoresAsync(TimeProvider time);

    private static AppUser User(ItemOwner key) => new(key.Provider, key.UserId, "login-" + key.UserId, null, UserRole.User, UserStatus.Active, Made);

    private static UserLogin Aad(string id, ItemOwner user) => new("aad", id, user, "name-" + id, Added, false);

    private static UserLogin GitHub(string id, ItemOwner user) => new("github", id, user, "name-" + id, Added, false);

    private static UserLogin First(ItemOwner user) => new(user.Provider, user.UserId, user, "login-" + user.UserId, Made, false);

    private async Task<(IUserStore Users, IUserLogins Logins)> StoresWithAsync(params ItemOwner[] users)
    {
        var stores = await EmptyStoresAsync(clock);
        foreach (var user in users)
        {
            Assert.True(await stores.Users.AddAsync(User(user), Ct));
        }

        return stores;
    }

    private static Task<UserLogin?> FindAsync(IUserLogins logins, string provider, string id, IReadOnlySet<string>? on = null) =>
        logins.FindAsync(provider, id, on ?? Both, Ct);

    private static Task<IReadOnlyList<UserLogin>> ListAsync(IUserLogins logins, ItemOwner user, IReadOnlySet<string>? on = null) =>
        logins.ListAsync(user, on ?? Both, Ct);

    private static Task<LoginChange> RemoveAsync(IUserLogins logins, ItemOwner user, string provider, IReadOnlySet<string>? on = null) =>
        logins.RemoveAsync(user, provider, on ?? Both, Ct);

    [Fact]
    public async Task A_user_without_a_login_row_has_its_key_as_its_login()
    {
        var (_, logins) = await StoresWithAsync(Me);

        Assert.Equal(First(Me), await FindAsync(logins, "github", "1"));
        Assert.Equal([First(Me)], await ListAsync(logins, Me));
    }

    [Theory]
    [InlineData("github", "2")]
    [InlineData("aad", "1")]
    [InlineData("GitHub", "1")]
    public async Task An_account_that_is_no_login_and_has_no_user_is_a_stranger(string provider, string id)
    {
        var (_, logins) = await StoresWithAsync(Me);

        Assert.Null(await FindAsync(logins, provider, id));
    }

    [Fact]
    public async Task No_access_request_is_stored_for_the_login_of_another_user()
    {
        var (users, logins) = await StoresWithAsync(Me);
        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("a", Me), Ct));
        var request = User(new ItemOwner("aad", "a")) with { Status = UserStatus.Requested };

        Assert.False(await users.AddAsync(request, Ct));
        Assert.Equal([User(Me)], await users.ListAsync(Ct));
        Assert.True(await users.AddAsync(request with { UserId = "b" }, Ct));
    }

    [Theory]
    [InlineData(UserStatus.Requested, true)]
    [InlineData(UserStatus.Active, false)]
    public async Task The_logins_of_a_request_are_deleted_with_it_only(UserStatus status, bool deleted)
    {
        var (users, logins) = await StoresWithAsync(Me);
        Assert.True(await users.AddAsync(User(Other) with { Status = status }, Ct));
        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("a", Other), Ct));

        Assert.Equal(deleted, await users.DeleteRequestedAsync(Other.Provider, Other.UserId, Ct));

        Assert.Equal(deleted ? null : Aad("a", Other), await logins.StoredAsync("aad", "a", Ct));
    }

    [Fact]
    public async Task An_added_login_opens_the_user()
    {
        var (_, logins) = await StoresWithAsync(Me);

        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("a", Me), Ct));

        Assert.Equal(Aad("a", Me), await FindAsync(logins, "aad", "a"));
        Assert.Equal([First(Me), Aad("a", Me)], await ListAsync(logins, Me));
    }

    [Fact]
    public async Task All_gives_what_find_gives_for_every_account()
    {
        var (_, logins) = await StoresWithAsync(Me, Other);
        await logins.AddAsync(Aad("a", Me), Ct);
        await logins.AddAsync(Aad("b", Other), Ct);
        await RemoveAsync(logins, Other, "aad");

        var all = await logins.AllAsync(Both, Ct);

        Assert.Equal(["aad:a", "aad:b", "github:1", "github:2"], all.Select(l => $"{l.Provider}:{l.LoginId}").Order(StringComparer.Ordinal));
        foreach (var login in all)
        {
            Assert.Equal(await FindAsync(logins, login.Provider, login.LoginId), login);
        }
    }

    [Fact]
    public async Task A_name_is_stored_with_a_stored_login_only()
    {
        var (_, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);

        await logins.SetNameAsync("aad", "a", "new", Ct);
        await logins.SetNameAsync("aad", "stranger", "new", Ct);

        Assert.Equal([First(Me), Aad("a", Me) with { Name = "new" }], await ListAsync(logins, Me));
        Assert.Null(await FindAsync(logins, "aad", "stranger"));
    }

    [Fact]
    public async Task Adding_a_login_that_the_user_has_changes_nothing()
    {
        var (_, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);

        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("a", Me) with { Name = "new", AddedAt = Added.AddDays(1) }, Ct));
        Assert.Equal(LoginChange.Done, await logins.AddAsync(GitHub("1", Me), Ct));

        Assert.Equal([First(Me), Aad("a", Me)], await ListAsync(logins, Me));
    }

    [Fact]
    public async Task A_second_login_of_a_provider_is_refused()
    {
        var (_, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);

        Assert.Equal(LoginChange.HasProvider, await logins.AddAsync(Aad("b", Me), Ct));
        Assert.Equal(LoginChange.HasProvider, await logins.AddAsync(GitHub("3", Me), Ct));

        Assert.Equal([First(Me), Aad("a", Me)], await ListAsync(logins, Me));
    }

    [Fact]
    public async Task A_removed_login_becomes_the_first_login_of_the_user_made_for_its_account()
    {
        var (users, logins) = await StoresWithAsync(Me);
        var account = new ItemOwner("aad", "a");
        await logins.AddAsync(Aad("a", Me), Ct);
        await RemoveAsync(logins, Me, "aad");
        var ended = (await logins.StoredAsync("aad", "a", Ct))!.SessionsEndedAt;
        await users.AddAsync(User(account), Ct);

        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("a", account), Ct));

        var stored = (await logins.StoredAsync("aad", "a", Ct))!;
        Assert.Equal((account, false, ended), (stored.User, stored.Removed, stored.SessionsEndedAt));
        Assert.NotNull(ended);
        Assert.Equal([First(Me)], await ListAsync(logins, Me));
    }

    [Fact]
    public async Task A_login_or_the_key_of_another_user_is_not_taken()
    {
        var (_, logins) = await StoresWithAsync(Me, Other);
        await logins.AddAsync(Aad("a", Other), Ct);

        Assert.Equal(LoginChange.OfOtherUser, await logins.AddAsync(Aad("a", Me), Ct));
        Assert.Equal(LoginChange.OfOtherUser, await logins.AddAsync(GitHub("2", Me), Ct));

        Assert.Equal(Other, (await FindAsync(logins, "aad", "a"))!.User);
    }

    [Fact]
    public async Task A_login_of_an_unknown_user_is_not_added()
    {
        var (_, logins) = await StoresWithAsync(Me);

        Assert.Equal(LoginChange.NotFound, await logins.AddAsync(Aad("a", Other), Ct));
        Assert.Null(await FindAsync(logins, "aad", "a"));
    }

    [Fact]
    public async Task Of_two_users_that_add_one_account_at_the_same_moment_one_wins()
    {
        // Repeated, because one run can miss a race.
        for (var run = 0; run < 25; run++)
        {
            var (_, logins) = await StoresWithAsync(Me, Other);
            using var start = new Barrier(2);
            Task<LoginChange> Add(ItemOwner user) => Task.Run(async () =>
            {
                start.SignalAndWait();
                return await logins.AddAsync(Aad("a", user), Ct);
            });

            var results = await Task.WhenAll(Add(Me), Add(Other));

            Assert.Equal([LoginChange.Done, LoginChange.OfOtherUser], results.Order());
            Assert.Equal(results[0] == LoginChange.Done ? Me : Other, (await FindAsync(logins, "aad", "a"))!.User);
        }
    }

    [Fact]
    public async Task Of_two_removals_at_the_same_moment_one_login_stays()
    {
        for (var run = 0; run < 25; run++)
        {
            var (users, logins) = await StoresWithAsync(Me);
            await logins.AddAsync(Aad("a", Me), Ct);
            using var start = new Barrier(2);
            Task<LoginChange> Remove(string provider) => Task.Run(async () =>
            {
                start.SignalAndWait();
                return await RemoveAsync(logins, Me, provider);
            });

            var results = await Task.WhenAll(Remove("github"), Remove("aad"));

            Assert.Equal([LoginChange.Done, LoginChange.LastLogin], results.Order());
            Assert.Single(await ListAsync(logins, Me), l => !l.Removed);
            await users.DeleteAsync("github", "1", Ct);
        }
    }

    [Fact]
    public async Task A_removed_first_login_gives_no_user_with_access()
    {
        var (_, logins) = await StoresWithAsync(Me, Other);
        await logins.AddAsync(Aad("a", Me), Ct);

        Assert.Equal(LoginChange.Done, await RemoveAsync(logins, Me, "github"));

        var removed = First(Me) with { Removed = true, SessionsEndedAt = clock.Now };
        Assert.Equal(removed, await FindAsync(logins, "github", "1"));
        Assert.Equal([removed, Aad("a", Me)], await ListAsync(logins, Me));
        Assert.Equal(LoginChange.OfOtherUser, await logins.AddAsync(GitHub("1", Other), Ct));
    }

    [Fact]
    public async Task A_removed_login_can_be_added_again_and_remembers_the_removal()
    {
        var (_, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);
        await RemoveAsync(logins, Me, "github");
        var ended = clock.Now;
        clock.Now = ended.AddHours(1);

        Assert.Equal(LoginChange.Done, await logins.AddAsync(GitHub("1", Me), Ct));

        Assert.Equal(First(Me) with { Name = "name-1", SessionsEndedAt = ended }, await FindAsync(logins, "github", "1"));
    }

    [Fact]
    public async Task A_removed_added_login_goes_to_another_user_that_adds_it()
    {
        var (_, logins) = await StoresWithAsync(Me, Other);
        await logins.AddAsync(Aad("a", Me), Ct);
        await RemoveAsync(logins, Me, "aad");

        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("a", Other), Ct));

        Assert.Equal(Aad("a", Other) with { SessionsEndedAt = clock.Now }, await FindAsync(logins, "aad", "a"));
        Assert.Equal([First(Me)], await ListAsync(logins, Me));
    }

    [Fact]
    public async Task A_removed_login_leaves_room_for_another_one_of_its_provider()
    {
        var (_, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);
        await RemoveAsync(logins, Me, "aad");

        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("b", Me), Ct));

        Assert.False((await FindAsync(logins, "aad", "b"))!.Removed);
        Assert.True((await FindAsync(logins, "aad", "a"))!.Removed);
        Assert.Equal(LoginChange.HasProvider, await logins.AddAsync(Aad("a", Me), Ct));
    }

    [Fact]
    public async Task The_last_login_with_a_provider_that_is_on_stays()
    {
        var (_, logins) = await StoresWithAsync(Me);
        var gitHubOnly = new HashSet<string> { "github" };

        Assert.Equal(LoginChange.LastLogin, await RemoveAsync(logins, Me, "github"));
        await logins.AddAsync(Aad("a", Me), Ct);
        Assert.Equal(LoginChange.LastLogin, await RemoveAsync(logins, Me, "github", gitHubOnly));
        Assert.Equal(LoginChange.Done, await RemoveAsync(logins, Me, "aad", gitHubOnly));
    }

    [Theory]
    [InlineData("1", "aad")]
    [InlineData("9", "github")]
    public async Task Removing_a_login_that_is_not_there_gives_not_found(string userId, string provider)
    {
        var (_, logins) = await StoresWithAsync(Me);

        Assert.Equal(LoginChange.NotFound, await RemoveAsync(logins, new ItemOwner("github", userId), provider));
    }

    [Fact]
    public async Task A_deleted_user_takes_its_logins_with_it()
    {
        var (users, logins) = await StoresWithAsync(Me, Other);
        await logins.AddAsync(Aad("a", Me), Ct);
        await logins.AddAsync(Aad("b", Other), Ct);
        await RemoveAsync(logins, Me, "github");

        Assert.Equal(UserChange.Done, await users.DeleteAsync("github", "1", Ct));

        Assert.Null(await FindAsync(logins, "aad", "a"));
        Assert.Null(await FindAsync(logins, "github", "1"));
        Assert.Empty(await ListAsync(logins, Me));
        Assert.Equal(Other, (await FindAsync(logins, "aad", "b"))!.User);

        // Nothing of the old logins comes back with a new user of the same key.
        await users.AddAsync(User(Me), Ct);
        Assert.Equal([First(Me)], await ListAsync(logins, Me));
    }

    /// <summary>Rule 4: a release before the logins makes a user for an account that is a login of another user.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_account_with_its_own_user_signs_in_as_that_user(bool removed)
    {
        var (users, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);
        if (removed)
        {
            await RemoveAsync(logins, Me, "aad");
        }

        var own = new ItemOwner("aad", "a");
        await users.AddAsync(User(own), Ct);

        var found = await FindAsync(logins, "aad", "a");
        Assert.Equal((own, false, removed ? clock.Now : (DateTimeOffset?)null), (found!.User, found.Removed, found.SessionsEndedAt));
        Assert.Equal([First(Me)], await ListAsync(logins, Me));
        Assert.Equal(own, Assert.Single(await ListAsync(logins, own)).User);
        var stored = await logins.StoredAsync("aad", "a", Ct);
        Assert.Equal((Me, removed), (stored!.User, stored.Removed));
        Assert.Null(await logins.StoredAsync("github", "1", Ct));
        Assert.Equal(LoginChange.OfOtherUser, await logins.AddAsync(Aad("a", Me), Ct));

        Assert.Equal(LoginChange.Done, await logins.AddAsync(Aad("b", Me), Ct));
        Assert.Equal(own, (await FindAsync(logins, "aad", "a"))!.User);
    }

    [Fact]
    public async Task The_own_user_cannot_remove_a_login_that_points_to_another_user()
    {
        var (users, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);
        var own = new ItemOwner("aad", "a");
        await users.AddAsync(User(own), Ct);
        await logins.AddAsync(GitHub("3", own), Ct);

        Assert.Equal(LoginChange.OfOtherUser, await RemoveAsync(logins, own, "aad"));
    }

    [Fact]
    public async Task The_only_way_into_a_user_counts_before_the_own_user_of_the_account()
    {
        var (users, logins) = await StoresWithAsync(Me);
        await logins.AddAsync(Aad("a", Me), Ct);
        await users.AddAsync(User(new ItemOwner("aad", "a")), Ct);
        var aadOnly = new HashSet<string> { "aad" };

        Assert.Equal(Me, (await FindAsync(logins, "aad", "a", aadOnly))!.User);
        Assert.Equal([First(Me), Aad("a", Me)], await ListAsync(logins, Me, aadOnly));
        Assert.Empty(await ListAsync(logins, new ItemOwner("aad", "a"), aadOnly));
    }
}
