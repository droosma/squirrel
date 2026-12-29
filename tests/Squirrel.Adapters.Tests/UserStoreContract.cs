using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared UserStore suite (D113, D114): add, seed, list, change, delete and the last-admin rule.</summary>
public abstract class UserStoreContract
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    /// <summary>An empty user store.</summary>
    protected abstract Task<IUserStore> EmptyStoreAsync();

    /// <summary>The three changes that take an admin away.</summary>
    public enum Removal
    {
        Demote,
        Block,
        Delete,
    }

    private static AppUser User(
        string id, UserRole role = UserRole.User, UserStatus status = UserStatus.Active, string provider = "github", DateTimeOffset? created = null) =>
        new(provider, id, "login-" + id, "name " + id, role, status, created ?? Now);

    private static AppUser Admin(string id, UserStatus status = UserStatus.Active) => User(id, UserRole.Admin, status);

    private static Task<UserChange> RemoveAsync(IUserStore store, string id, Removal removal) => removal switch
    {
        Removal.Demote => store.SetRoleAsync("github", id, UserRole.User, CancellationToken.None),
        Removal.Block => store.SetStatusAsync("github", id, UserStatus.Blocked, CancellationToken.None),
        _ => store.DeleteAsync("github", id, CancellationToken.None),
    };

    private async Task<IUserStore> StoreWithAsync(params AppUser[] users)
    {
        var store = await EmptyStoreAsync();
        foreach (var user in users)
        {
            Assert.True(await store.AddAsync(user, CancellationToken.None));
        }

        return store;
    }

    private static Task<IReadOnlyList<AppUser>> ListAsync(IUserStore store) => store.ListAsync(CancellationToken.None);

    [Theory]
    [InlineData(Removal.Demote)]
    [InlineData(Removal.Block)]
    [InlineData(Removal.Delete)]
    public async Task The_only_admin_cannot_be_removed(Removal removal)
    {
        var store = await StoreWithAsync(Admin("1"), User("2"));

        Assert.Equal(UserChange.LastAdmin, await RemoveAsync(store, "1", removal));
        Assert.Equal([Admin("1"), User("2")], await ListAsync(store));
    }

    [Theory]
    [InlineData(UserStatus.Requested)]
    [InlineData(UserStatus.Declined)]
    public async Task The_only_admin_cannot_get_another_status_without_access(UserStatus status)
    {
        var store = await StoreWithAsync(Admin("1"));

        Assert.Equal(UserChange.LastAdmin, await store.SetStatusAsync("github", "1", status, CancellationToken.None));
        Assert.Equal([Admin("1")], await ListAsync(store));
    }

    [Theory]
    [InlineData(Removal.Demote)]
    [InlineData(Removal.Block)]
    [InlineData(Removal.Delete)]
    public async Task Of_two_admins_only_the_first_can_be_removed(Removal removal)
    {
        var store = await StoreWithAsync(Admin("1"), Admin("2"));

        Assert.Equal(UserChange.Done, await RemoveAsync(store, "1", removal));
        var after = await ListAsync(store);

        Assert.Equal(UserChange.LastAdmin, await RemoveAsync(store, "2", removal));
        Assert.Equal(after, await ListAsync(store));
        Assert.Contains(Admin("2"), after);
    }

    [Theory]
    [InlineData(Removal.Demote)]
    [InlineData(Removal.Block)]
    [InlineData(Removal.Delete)]
    public async Task A_blocked_admin_does_not_count(Removal removal)
    {
        var store = await StoreWithAsync(Admin("1"), Admin("2", UserStatus.Blocked));

        Assert.Equal(UserChange.LastAdmin, await RemoveAsync(store, "1", removal));
        Assert.Equal([Admin("1"), Admin("2", UserStatus.Blocked)], await ListAsync(store));
    }

    [Theory]
    [InlineData(Removal.Demote)]
    [InlineData(Removal.Delete)]
    public async Task A_blocked_admin_can_be_removed_next_to_the_only_admin(Removal removal)
    {
        var store = await StoreWithAsync(Admin("1"), Admin("2", UserStatus.Blocked));

        Assert.Equal(UserChange.Done, await RemoveAsync(store, "2", removal));
    }

    [Fact]
    public async Task The_only_admin_can_get_the_role_and_status_it_has()
    {
        var store = await StoreWithAsync(Admin("1"));

        Assert.Equal(UserChange.Done, await store.SetRoleAsync("github", "1", UserRole.Admin, CancellationToken.None));
        Assert.Equal(UserChange.Done, await store.SetStatusAsync("github", "1", UserStatus.Active, CancellationToken.None));
        Assert.Equal([Admin("1")], await ListAsync(store));
    }

    [Theory]
    [InlineData(Removal.Demote)]
    [InlineData(Removal.Block)]
    [InlineData(Removal.Delete)]
    public async Task Of_two_removals_of_two_admins_at_the_same_moment_exactly_one_succeeds(Removal removal)
    {
        // Repeated, because one run can miss a race.
        for (var run = 0; run < 25; run++)
        {
            var store = await StoreWithAsync(Admin("1"), Admin("2"));
            using var start = new Barrier(2);
            Task<UserChange> Remove(string id) => Task.Run(async () =>
            {
                start.SignalAndWait();
                return await RemoveAsync(store, id, removal);
            });

            var results = await Task.WhenAll(Remove("1"), Remove("2"));

            Assert.Equal([UserChange.Done, UserChange.LastAdmin], results.Order());
            Assert.Single(await ListAsync(store), u => u.IsAdmin);
        }
    }

    [Theory]
    [InlineData(UserStatus.Requested, true)]
    [InlineData(UserStatus.Active, false)]
    [InlineData(UserStatus.Blocked, false)]
    [InlineData(UserStatus.Declined, false)]
    public async Task Only_an_open_request_is_deleted_as_a_request(UserStatus status, bool deleted)
    {
        var store = await StoreWithAsync(Admin("1"), User("2", status: status));

        Assert.Equal(deleted, await store.DeleteRequestedAsync("github", "2", CancellationToken.None));
        Assert.Equal(deleted ? [Admin("1")] : [Admin("1"), User("2", status: status)], await ListAsync(store));
        Assert.False(await store.DeleteRequestedAsync("github", "3", CancellationToken.None));
    }

    [Fact]
    public async Task A_store_without_an_admin_accepts_changes()
    {
        var store = await StoreWithAsync(User("1"));

        Assert.Equal(UserChange.Done, await store.SetStatusAsync("github", "1", UserStatus.Blocked, CancellationToken.None));
        Assert.Equal(UserChange.Done, await store.DeleteAsync("github", "1", CancellationToken.None));
        Assert.Empty(await ListAsync(store));
    }

    [Fact]
    public async Task A_change_applies_to_the_user_with_this_provider_and_id_only()
    {
        var store = await StoreWithAsync(User("1"), User("1", provider: "aad"), User("2"));

        Assert.Equal(UserChange.Done, await store.SetRoleAsync("github", "1", UserRole.Admin, CancellationToken.None));
        Assert.Equal(UserChange.Done, await store.SetStatusAsync("github", "2", UserStatus.Blocked, CancellationToken.None));

        Assert.Equal([User("1", provider: "aad"), User("1", UserRole.Admin), User("2", status: UserStatus.Blocked)], await ListAsync(store));
    }

    [Theory]
    [InlineData("github", "2")]
    [InlineData("aad", "1")]
    [InlineData("GitHub", "1")]
    public async Task A_change_of_an_unknown_user_gives_not_found(string provider, string id)
    {
        var store = await StoreWithAsync(Admin("1"));

        Assert.Equal(UserChange.NotFound, await store.SetRoleAsync(provider, id, UserRole.User, CancellationToken.None));
        Assert.Equal(UserChange.NotFound, await store.SetStatusAsync(provider, id, UserStatus.Blocked, CancellationToken.None));
        Assert.Equal(UserChange.NotFound, await store.DeleteAsync(provider, id, CancellationToken.None));
        Assert.Equal([Admin("1")], await ListAsync(store));
    }

    [Theory]
    [InlineData(UserStatus.Requested, UserStatus.Active)]
    [InlineData(UserStatus.Declined, UserStatus.Active)]
    [InlineData(UserStatus.Active, UserStatus.Active)]
    [InlineData(UserStatus.Blocked, UserStatus.Blocked)]
    public async Task Adding_a_known_user_as_active_accepts_a_request_and_keeps_the_rest(UserStatus stored, UserStatus expected)
    {
        var store = await StoreWithAsync(User("1", status: stored));
        var again = new AppUser("github", "1", "other", null, UserRole.Admin, UserStatus.Active, Now.AddDays(1));

        Assert.False(await store.AddAsync(again, CancellationToken.None));
        Assert.Equal([User("1", status: expected)], await ListAsync(store));
    }

    [Theory]
    [InlineData(UserStatus.Active)]
    [InlineData(UserStatus.Blocked)]
    [InlineData(UserStatus.Requested)]
    [InlineData(UserStatus.Declined)]
    public async Task A_second_request_changes_nothing(UserStatus stored)
    {
        var store = await StoreWithAsync(User("1", status: stored));

        Assert.False(await store.AddAsync(User("1", status: UserStatus.Requested), CancellationToken.None));
        Assert.Equal([User("1", status: stored)], await ListAsync(store));
    }

    [Fact]
    public async Task Seed_fills_an_empty_store()
    {
        var store = await EmptyStoreAsync();

        Assert.Equal(2, await store.SeedAsync([Admin("1"), User("2")], CancellationToken.None));
        Assert.Equal([Admin("1"), User("2")], await ListAsync(store));
    }

    [Fact]
    public async Task Seed_of_a_filled_store_changes_nothing()
    {
        var store = await StoreWithAsync(User("1"));

        Assert.Equal(0, await store.SeedAsync([Admin("1"), Admin("2")], CancellationToken.None));
        Assert.Equal([User("1")], await ListAsync(store));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Fill_login_stores_the_login_of_a_user_without_one(string? empty)
    {
        var user = User("1", UserRole.Admin, UserStatus.Blocked) with { Login = empty, Name = null };
        var others = new[] { User("1", provider: "aad") with { Login = empty }, User("2") with { Login = empty } };
        var store = await StoreWithAsync([user, .. others]);

        await store.FillLoginAsync("github", "1", "octocat", CancellationToken.None);

        Assert.Equal([others[0], user with { Login = "octocat" }, others[1]], await ListAsync(store));
    }

    [Theory]
    [InlineData("github", "1")]
    [InlineData("github", "2")]
    [InlineData("GitHub", "1")]
    public async Task Fill_login_keeps_a_stored_login_and_adds_no_user(string provider, string id)
    {
        var store = await StoreWithAsync(User("1"));

        await store.FillLoginAsync(provider, id, "other", CancellationToken.None);

        Assert.Equal([User("1")], await ListAsync(store));
    }

    [Fact]
    public async Task List_is_ordered_by_creation_time_then_provider_then_user_id()
    {
        var late = User("0", created: Now.AddSeconds(1));
        var store = await StoreWithAsync(late, User("b"), User("a"), User("B"), User("z", provider: "aad"));

        Assert.Equal([User("z", provider: "aad"), User("B"), User("a"), User("b"), late], await ListAsync(store));
    }
}
