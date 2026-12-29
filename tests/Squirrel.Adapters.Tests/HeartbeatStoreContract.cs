using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared HeartbeatStore suite (D37, BUG-8): one latest beat per worker name.</summary>
public abstract class HeartbeatStoreContract
{
    private static readonly DateTimeOffset First = new(2026, 11, 29, 10, 0, 0, 123, TimeSpan.Zero);

    /// <summary>An empty heartbeat store.</summary>
    protected abstract Task<IHeartbeatStore> EmptyStoreAsync();

    [Fact]
    public async Task A_worker_without_a_beat_has_none()
    {
        var store = await EmptyStoreAsync();

        Assert.Null(await store.LastBeatAsync("pipeline", CancellationToken.None));
    }

    [Fact]
    public async Task The_latest_beat_replaces_the_one_before_per_worker()
    {
        var store = await EmptyStoreAsync();

        await store.BeatAsync("pipeline", new Heartbeat(First), CancellationToken.None);
        await store.BeatAsync("other", new Heartbeat(First.AddHours(1)), CancellationToken.None);
        await store.BeatAsync("pipeline", new Heartbeat(First.AddMinutes(1).ToOffset(TimeSpan.FromHours(2))), CancellationToken.None);

        Assert.Equal(new Heartbeat(First.AddMinutes(1)), await store.LastBeatAsync("pipeline", CancellationToken.None));
        Assert.Equal(new Heartbeat(First.AddHours(1)), await store.LastBeatAsync("other", CancellationToken.None));
    }

    [Fact]
    public async Task A_beat_keeps_its_media_state_until_the_next_one()
    {
        var store = await EmptyStoreAsync();
        var failed = new Heartbeat(First, new MediaStatus(MediaState.Failed, "no space"));

        await store.BeatAsync("pipeline", failed, CancellationToken.None);
        Assert.Equal(failed, await store.LastBeatAsync("pipeline", CancellationToken.None));

        var ready = new Heartbeat(First.AddMinutes(1), new MediaStatus(MediaState.Ready));
        await store.BeatAsync("pipeline", ready, CancellationToken.None);
        Assert.Equal(ready, await store.LastBeatAsync("pipeline", CancellationToken.None));
    }

    [Fact]
    public async Task A_beat_keeps_what_it_says_of_the_server_settings_until_the_next_one()
    {
        var store = await EmptyStoreAsync();
        var mixed = new Heartbeat(First, Server: new ServerSettings(null, true, false, true));

        await store.BeatAsync("pipeline", mixed, CancellationToken.None);
        Assert.Equal(mixed, await store.LastBeatAsync("pipeline", CancellationToken.None));

        var other = new Heartbeat(First.AddMinutes(1), Server: new ServerSettings(true, false, true, false));
        await store.BeatAsync("pipeline", other, CancellationToken.None);
        Assert.Equal(other, await store.LastBeatAsync("pipeline", CancellationToken.None));

        var silent = new Heartbeat(First.AddMinutes(2));
        await store.BeatAsync("pipeline", silent, CancellationToken.None);
        Assert.Equal(silent, await store.LastBeatAsync("pipeline", CancellationToken.None));
    }

    [Fact]
    public async Task A_beat_keeps_the_number_of_older_items_that_are_left_until_the_next_one()
    {
        var store = await EmptyStoreAsync();
        var counted = new Heartbeat(First, BackfillLeft: 120);

        await store.BeatAsync("pipeline", counted, CancellationToken.None);
        Assert.Equal(counted, await store.LastBeatAsync("pipeline", CancellationToken.None));

        var uncounted = new Heartbeat(First.AddMinutes(1));
        await store.BeatAsync("pipeline", uncounted, CancellationToken.None);
        Assert.Equal(uncounted, await store.LastBeatAsync("pipeline", CancellationToken.None));
    }

    [Fact]
    public async Task A_beat_keeps_why_the_backfill_waits_until_the_next_one()
    {
        var store = await EmptyStoreAsync();

        foreach (var beat in new[]
        {
            new Heartbeat(First, BackfillLeft: 1, BackfillWait: new BackfillWait(BackfillWait.Limit, First.AddDays(3))),
            new Heartbeat(First.AddMinutes(1), BackfillLeft: 1, BackfillWait: new BackfillWait(BackfillWait.Login)),
            new Heartbeat(First.AddMinutes(2), BackfillLeft: 1),
        })
        {
            await store.BeatAsync("pipeline", beat, CancellationToken.None);
            Assert.Equal(beat, await store.LastBeatAsync("pipeline", CancellationToken.None));
        }
    }
}
