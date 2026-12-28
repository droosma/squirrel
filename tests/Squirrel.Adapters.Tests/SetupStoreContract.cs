using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared SetupStore suite (D124): the single-use key, its lifetime, the epoch and the end of setup.</summary>
public abstract class SetupStoreContract
{
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly IReadOnlySet<string> On = new HashSet<string> { "github", "aad" };

    private readonly FakeClock clock = new();

    /// <summary>The logins of the given user store.</summary>
    protected abstract IUserLogins LoginsOf(IUserStore users, TimeProvider time);

    /// <summary>An empty setup store that reads the given clock, with the empty user and settings stores that its claim writes.</summary>
    protected abstract Task<(ISetupStore Setup, IUserStore Users, ISettingsStore Settings)> EmptyStoresAsync(TimeProvider time);

    protected async Task<ISetupStore> EmptyStoreAsync(TimeProvider time) => (await EmptyStoresAsync(time)).Setup;

    private AppUser Person(string id) => new("github", id, null, null, UserRole.Admin, UserStatus.Active, clock.Now);

    private StoredSetting Owner(string value) => new(SettingsCatalogue.InstanceOwner, System.Text.Encoding.UTF8.GetBytes(value), null, clock.Now);

    private static async Task<string> OpenAsync(ISetupStore store)
    {
        await store.NewKeyAsync(Day, Ct);
        return (await store.GetAsync(Ct)).Epoch!;
    }

    [Fact]
    public async Task A_claim_adds_the_admin_stores_the_setting_and_completes_setup()
    {
        var (setup, users, settings) = await EmptyStoresAsync(clock);
        var epoch = await OpenAsync(setup);
        StoredSetting? seen = Owner("not called");

        Assert.NotNull(await setup.ClaimAsync(epoch, Person("1"), On, (_, stored) =>
        {
            seen = stored;
            return Owner("github:1");
        }, Ct));

        Assert.Null(seen);
        Assert.Equal([Person("1")], await users.ListAsync(Ct));
        var (version, all) = await settings.ReadAsync(Ct);
        Assert.Equal((1L, "github:1"), (version, System.Text.Encoding.UTF8.GetString(Assert.Single(all).Data)));
        var state = await setup.GetAsync(Ct);
        Assert.NotEqual(epoch, state.Epoch);
        Assert.Equal(new SetupState(false, state.Epoch, clock.Now), state);
    }

    [Theory]
    [InlineData(UserRole.User, UserStatus.Active)]
    [InlineData(UserRole.User, UserStatus.Blocked)]
    [InlineData(UserRole.User, UserStatus.Requested)]
    [InlineData(UserRole.Admin, UserStatus.Declined)]
    public async Task A_claim_makes_a_stored_user_an_active_admin(UserRole role, UserStatus status)
    {
        var (setup, users, _) = await EmptyStoresAsync(clock);
        var stored = new AppUser("github", "1", "octocat", "The Octocat", role, status, DateTimeOffset.UnixEpoch);
        await users.AddAsync(stored, Ct);

        Assert.NotNull(await setup.ClaimAsync(await OpenAsync(setup), Person("1"), On, (_, _) => null, Ct));

        Assert.Equal([stored with { Role = UserRole.Admin, Status = UserStatus.Active }], await users.ListAsync(Ct));
    }

    [Fact]
    public async Task A_claim_with_an_added_login_makes_its_user_the_admin()
    {
        var (setup, users, _) = await EmptyStoresAsync(clock);
        var stored = new AppUser("github", "1", "octocat", null, UserRole.User, UserStatus.Active, DateTimeOffset.UnixEpoch);
        await users.AddAsync(stored, Ct);
        await LoginsOf(users, clock).AddAsync(new UserLogin("aad", "a", new ItemOwner("github", "1"), "me", clock.Now, false), Ct);
        ItemOwner? owner = null;

        var claimed = await setup.ClaimAsync(await OpenAsync(setup), Person("1") with { Provider = "aad", UserId = "a" }, On, (user, _) =>
        {
            owner = user;
            return null;
        }, Ct);

        Assert.Equal(new ItemOwner("github", "1"), claimed);
        Assert.Equal(claimed, owner);
        Assert.Equal([stored with { Role = UserRole.Admin }], await users.ListAsync(Ct));
    }

    [Theory]
    [InlineData("1")] // the first login of the user
    [InlineData("2")] // an added login
    public async Task A_claim_restores_a_removed_login_in_the_place_of_the_other_one(string removed)
    {
        var (setup, users, _) = await EmptyStoresAsync(clock);
        var me = new ItemOwner("github", "1");
        await users.AddAsync(Person("1"), Ct);
        var logins = LoginsOf(users, clock);
        await logins.AddAsync(new UserLogin("aad", "a", me, null, clock.Now, false), Ct);
        await logins.RemoveAsync(me, "github", On, Ct);
        if (removed == "2")
        {
            // github:2 takes the place of the removed first login, is removed, and the first one comes back.
            await logins.AddAsync(new UserLogin("github", "2", me, null, clock.Now, false), Ct);
            await logins.RemoveAsync(me, "github", On, Ct);
            await logins.AddAsync(new UserLogin("github", "1", me, null, clock.Now, false), Ct);
        }

        var other = removed == "1" ? "2" : "1";
        if (removed == "1")
        {
            await logins.AddAsync(new UserLogin("github", other, me, null, clock.Now, false), Ct);
        }

        clock.Now += TimeSpan.FromHours(1);

        Assert.Equal(me, await setup.ClaimAsync(await OpenAsync(setup), Person(removed), On, (_, _) => null, Ct));

        Assert.False((await logins.FindAsync("github", removed, On, Ct))!.Removed);
        var replaced = (await logins.FindAsync("github", other, On, Ct))!;
        Assert.Equal((true, (DateTimeOffset?)clock.Now), (replaced.Removed, replaced.SessionsEndedAt));
        Assert.Single(await users.ListAsync(Ct));
    }

    [Fact]
    public async Task A_second_claim_changes_nothing()
    {
        var (setup, users, settings) = await EmptyStoresAsync(clock);
        var epoch = await OpenAsync(setup);
        await setup.ClaimAsync(epoch, Person("1"), On, (_, _) => Owner("github:1"), Ct);

        Assert.Null(await setup.ClaimAsync(epoch, Person("2"), On, (_, _) => Owner("github:2"), Ct));

        Assert.Equal([Person("1")], await users.ListAsync(Ct));
        Assert.Equal(1L, (await settings.ReadAsync(Ct)).Version);
    }

    [Fact]
    public async Task A_settings_write_waits_for_the_claim_that_reads_the_instance_owner()
    {
        var (setup, _, settings) = await EmptyStoresAsync(clock);
        var epoch = await OpenAsync(setup);
        Task? write = null;

        Assert.NotNull(await setup.ClaimAsync(epoch, Person("1"), On, (_, _) =>
        {
            write = Task.Run(() => settings.WriteAsync(
                new Dictionary<string, StoredSetting?> { [SettingsCatalogue.InstanceOwner] = Owner("github:2") }, Ct));
            Assert.False(write.Wait(TimeSpan.FromMilliseconds(500)));
            return Owner("github:1");
        }, Ct));
        await write!;

        var (version, all) = await settings.ReadAsync(Ct);
        Assert.Equal((2L, "github:2"), (version, System.Text.Encoding.UTF8.GetString(Assert.Single(all).Data)));
    }

    [Fact]
    public async Task Two_claims_at_the_same_moment_make_one_admin()
    {
        var (setup, users, _) = await EmptyStoresAsync(clock);
        for (var round = 0; round < 10; round++)
        {
            var epoch = await OpenAsync(setup);
            var before = (await users.ListAsync(Ct)).Count;

            var results = await Task.WhenAll(new[] { "a", "b" }.Select(id =>
                Task.Run(() => setup.ClaimAsync(epoch, Person($"{id}{round}"), On, (_, _) => null, Ct))));

            Assert.Single(results, user => user is not null);
            Assert.Equal(before + 1, (await users.ListAsync(Ct)).Count);
        }
    }

    [Fact]
    public async Task A_claim_needs_the_epoch_of_the_current_key()
    {
        var (setup, users, _) = await EmptyStoresAsync(clock);
        Assert.Null(await setup.ClaimAsync("", Person("1"), On, (_, _) => null, Ct));
        var old = await OpenAsync(setup);
        var epoch = await OpenAsync(setup);

        Assert.Null(await setup.ClaimAsync(old, Person("1"), On, (_, _) => null, Ct));

        Assert.Empty(await users.ListAsync(Ct));
        Assert.True((await setup.GetAsync(Ct)).Reopened);
        Assert.NotNull(await setup.ClaimAsync(epoch, Person("1"), On, (_, _) => null, Ct));
    }

    [Fact]
    public async Task A_claim_after_completion_needs_a_server_without_an_admin()
    {
        var (setup, users, _) = await EmptyStoresAsync(clock);
        var epoch = await OpenAsync(setup);
        await setup.CompleteAsync(Ct);
        Assert.NotNull(await setup.ClaimAsync(epoch, Person("1"), On, (_, _) => null, Ct));
        Assert.Null(await setup.ClaimAsync(epoch, Person("2"), On, (_, _) => null, Ct));
        Assert.Single(await users.ListAsync(Ct));
    }

    [Fact]
    public async Task A_claim_that_fails_changes_nothing()
    {
        var (setup, users, settings) = await EmptyStoresAsync(clock);
        var epoch = await OpenAsync(setup);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => setup.ClaimAsync(epoch, Person("1"), On, (_, _) => throw new InvalidOperationException("stop"), Ct));

        Assert.Empty(await users.ListAsync(Ct));
        Assert.Equal(0L, (await settings.ReadAsync(Ct)).Version);
        Assert.True((await setup.GetAsync(Ct)).Reopened);
    }

    [Fact]
    public async Task An_empty_store_is_not_open_and_no_key_works()
    {
        var store = await EmptyStoreAsync(clock);

        Assert.Equal(new SetupState(false, null, null), await store.GetAsync(Ct));
        Assert.Equal((KeyResult.Wrong, null), await store.UnlockAsync("", Ct));
    }

    [Fact]
    public async Task A_new_key_opens_setup()
    {
        var store = await EmptyStoreAsync(clock);

        var key = await store.NewKeyAsync(Day, Ct);

        Assert.Matches("^[0-9a-f]{32}$", key);
        var state = await store.GetAsync(Ct);
        Assert.True(state.Reopened);
        Assert.NotNull(state.Epoch);
        Assert.Null(state.CompletedAt);
    }

    [Fact]
    public async Task The_right_key_works_once_and_gives_the_epoch()
    {
        var store = await EmptyStoreAsync(clock);
        var key = await store.NewKeyAsync(Day, Ct);
        var epoch = (await store.GetAsync(Ct)).Epoch;

        Assert.Equal((KeyResult.Ok, epoch), await store.UnlockAsync(key, Ct));
        Assert.Equal((KeyResult.Wrong, null), await store.UnlockAsync(key, Ct));
    }

    [Fact]
    public async Task Two_right_keys_at_the_same_moment_give_one_ok()
    {
        var store = await EmptyStoreAsync(clock);
        for (var round = 0; round < 10; round++)
        {
            var key = await store.NewKeyAsync(Day, Ct);

            var results = await Task.WhenAll(Task.Run(() => store.UnlockAsync(key, Ct)), Task.Run(() => store.UnlockAsync(key, Ct)));

            Assert.Equal([KeyResult.Ok, KeyResult.Wrong], results.Select(r => r.Result).Order());
        }
    }

    [Fact]
    public async Task A_wrong_key_does_not_use_up_the_right_one()
    {
        var store = await EmptyStoreAsync(clock);
        var key = await store.NewKeyAsync(Day, Ct);

        Assert.Equal((KeyResult.Wrong, null), await store.UnlockAsync(new string('0', 32), Ct));
        Assert.Equal(KeyResult.Ok, (await store.UnlockAsync(key, Ct)).Result);
    }

    [Fact]
    public async Task Spaces_around_the_key_and_capitals_do_not_matter()
    {
        var store = await EmptyStoreAsync(clock);
        var key = await store.NewKeyAsync(Day, Ct);

        Assert.Equal(KeyResult.Ok, (await store.UnlockAsync($"  {key.ToUpperInvariant()} \n", Ct)).Result);
    }

    [Fact]
    public async Task The_right_key_is_expired_after_its_lifetime()
    {
        var store = await EmptyStoreAsync(clock);
        var key = await store.NewKeyAsync(Day, Ct);

        clock.Now += Day;

        Assert.Equal((KeyResult.Expired, null), await store.UnlockAsync(key, Ct));
        Assert.Equal((KeyResult.Wrong, null), await store.UnlockAsync(new string('0', 32), Ct));
    }

    [Fact]
    public async Task The_key_works_just_before_its_lifetime_ends()
    {
        var store = await EmptyStoreAsync(clock);
        var key = await store.NewKeyAsync(Day, Ct);

        clock.Now += Day - TimeSpan.FromSeconds(1);

        Assert.Equal(KeyResult.Ok, (await store.UnlockAsync(key, Ct)).Result);
    }

    [Fact]
    public async Task A_new_key_replaces_the_old_one_and_changes_the_epoch()
    {
        var store = await EmptyStoreAsync(clock);
        var old = await store.NewKeyAsync(Day, Ct);
        var oldEpoch = (await store.GetAsync(Ct)).Epoch;

        var key = await store.NewKeyAsync(Day, Ct);

        Assert.NotEqual(oldEpoch, (await store.GetAsync(Ct)).Epoch);
        Assert.Equal(KeyResult.Wrong, (await store.UnlockAsync(old, Ct)).Result);
        Assert.Equal(KeyResult.Ok, (await store.UnlockAsync(key, Ct)).Result);
    }

    [Fact]
    public async Task Completing_closes_setup_and_ends_an_unused_key()
    {
        var store = await EmptyStoreAsync(clock);
        var key = await store.NewKeyAsync(Day, Ct);
        var epoch = (await store.GetAsync(Ct)).Epoch;

        await store.CompleteAsync(Ct);

        Assert.Equal(new SetupState(false, epoch, clock.Now), await store.GetAsync(Ct));
        Assert.Equal(KeyResult.Wrong, (await store.UnlockAsync(key, Ct)).Result);
    }

    [Fact]
    public async Task A_new_key_after_completion_opens_setup_again()
    {
        var store = await EmptyStoreAsync(clock);
        await store.CompleteAsync(Ct);
        var completedAt = clock.Now;
        clock.Now += Day;

        var key = await store.NewKeyAsync(Day, Ct);

        var state = await store.GetAsync(Ct);
        Assert.True(state.Reopened);
        Assert.Equal(completedAt, state.CompletedAt);
        Assert.Equal(KeyResult.Ok, (await store.UnlockAsync(key, Ct)).Result);
    }
}
