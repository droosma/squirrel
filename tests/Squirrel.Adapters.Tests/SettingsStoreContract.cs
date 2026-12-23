using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared SettingsStore suite (D118, D119): read, write, remove and the version.</summary>
public abstract class SettingsStoreContract
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    /// <summary>An empty settings store.</summary>
    protected abstract Task<ISettingsStore> EmptyStoreAsync();

    private static StoredSetting Setting(string name, byte data, string? last4 = null) => new(name, [data, 0, 255], last4, Now);

    private static Task<long> WriteAsync(ISettingsStore store, params (string Name, StoredSetting? Setting)[] changes) =>
        store.WriteAsync(changes.ToDictionary(c => c.Name, c => c.Setting), CancellationToken.None);

    private static async Task<(long Version, string[] Settings)> ReadAsync(ISettingsStore store)
    {
        var (version, settings) = await store.ReadAsync(CancellationToken.None);
        return (version, settings.Select(Shape).ToArray());
    }

    private static string Shape(StoredSetting s) => $"{s.Name}|{Convert.ToHexString(s.Data)}|{s.Last4}|{s.UpdatedAt:O}";

    [Fact]
    public async Task An_empty_store_has_version_zero_and_no_settings()
    {
        var (version, settings) = await ReadAsync(await EmptyStoreAsync());

        Assert.Equal(0, version);
        Assert.Empty(settings);
    }

    [Fact]
    public async Task A_read_gives_every_field_by_name()
    {
        var store = await EmptyStoreAsync();
        var token = Setting("claude.token", 1, "9f3a");
        var address = Setting("publicAddress", 2);

        await WriteAsync(store, ("publicAddress", address), ("claude.token", token));

        Assert.Equal([Shape(token), Shape(address)], (await ReadAsync(store)).Settings);
    }

    [Fact]
    public async Task A_write_replaces_and_removes_only_the_named_settings()
    {
        var store = await EmptyStoreAsync();
        await WriteAsync(store, ("a", Setting("a", 1, "aaaa")), ("b", Setting("b", 2)), ("c", Setting("c", 3)));
        var replaced = Setting("a", 4) with { UpdatedAt = Now.AddMinutes(1) };

        await WriteAsync(store, ("a", replaced), ("b", null), ("missing", null));

        Assert.Equal([Shape(replaced), Shape(Setting("c", 3))], (await ReadAsync(store)).Settings);
    }

    [Fact]
    public async Task Each_write_raises_the_version_by_one()
    {
        var store = await EmptyStoreAsync();

        Assert.Equal(1, await WriteAsync(store, ("a", Setting("a", 1))));
        Assert.Equal(2, await WriteAsync(store, ("a", Setting("a", 1))));
        Assert.Equal(3, await WriteAsync(store, ("a", null)));
        Assert.Equal(4, await WriteAsync(store, ("a", null)));
        Assert.Equal(4, (await ReadAsync(store)).Version);
    }

    [Fact]
    public async Task Two_writes_at_the_same_moment_give_two_versions()
    {
        var store = await EmptyStoreAsync();

        var versions = await Task.WhenAll(
            Task.Run(() => WriteAsync(store, ("a", Setting("a", 1)))),
            Task.Run(() => WriteAsync(store, ("b", Setting("b", 2)))));

        Assert.Equal([1L, 2L], versions.Order());
        var (version, settings) = await ReadAsync(store);
        Assert.Equal(2, version);
        Assert.Equal(2, settings.Length);
    }

    [Fact]
    public async Task A_changed_array_does_not_change_the_stored_data()
    {
        var store = await EmptyStoreAsync();
        var written = Setting("a", 1);
        await WriteAsync(store, ("a", written));

        written.Data[0] = 9;
        (await store.ReadAsync(CancellationToken.None)).Settings[0].Data[0] = 9;

        Assert.Equal([Shape(Setting("a", 1))], (await ReadAsync(store)).Settings);
    }
}
