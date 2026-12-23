using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared SetupStore suite (D124): the single-use key, its lifetime, the epoch and the end of setup.</summary>
public abstract class SetupStoreContract
{
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly FakeClock clock = new();

    /// <summary>An empty setup store that reads the given clock.</summary>
    protected abstract Task<ISetupStore> EmptyStoreAsync(TimeProvider time);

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
