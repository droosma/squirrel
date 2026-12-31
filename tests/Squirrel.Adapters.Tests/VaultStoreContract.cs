using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The shared VaultStore suite (docs/pipeline-contract.md "Vault sync"). Every adapter passes it.</summary>
public abstract class VaultStoreContract
{
    /// <summary>An empty store that takes the settings key from <paramref name="cipher"/> at each use.</summary>
    protected abstract Task<IVaultStore> EmptyStoreAsync(Func<CancellationToken, Task<SettingsCipher?>> cipher);

    private const string Token = "refresh-token-secret";

    private static readonly ItemOwner Me = new("github", "1");

    // The same user id under another provider is another user.
    private static readonly ItemOwner Other = new("aad", "1");

    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private SettingsCipher? key = new(new byte[32]);

    private Task<IVaultStore> EmptyAsync() => EmptyStoreAsync(_ => Task.FromResult(key));

    private async Task<IVaultStore> ConnectedAsync()
    {
        var store = await EmptyAsync();
        Assert.True(await store.SignInAsync(Me, "tid:oid", "name@example.com", Token, Now, Ct));
        return store;
    }

    internal static WrittenVaultNote Note(VaultNode node, string name) =>
        new(node, "Links", name, null, null, 1, VaultNoteStates.Synced, null, null, new VaultHashes("part", "content"), false, false);

    private static VaultNode Link(string id) => new(VaultNodes.Link, id);

    private static readonly VaultRunResult Result = new(VaultTrouble.Busy, Now.AddMinutes(5), "Apps/Squirrel", "folder-id", Now.AddMinutes(1), 3,
        "https://onedrive.example/squirrel", new VaultProgress(3, 6, null, null));

    [Fact]
    public async Task A_sign_in_is_read_back_and_no_text_of_it_holds_the_token()
    {
        var store = await ConnectedAsync();

        var connection = (await store.GetConnectionAsync(Me, Ct))!;

        Assert.Equal((Me, "tid:oid", "name@example.com", Token, Now), (connection.Owner, connection.AccountId, connection.AccountName, connection.Token, connection.SavedAt));
        Assert.Equal((null, null, null, null, null, 0),
            (connection.Trouble, connection.RetryAfter, connection.Folder, connection.FolderItemId, connection.LastSyncedAt, connection.Waiting));
        Assert.DoesNotContain(Token, connection.ToString());
        Assert.DoesNotContain("name@example.com", connection.ToString());
        Assert.DoesNotContain(Token, System.Text.Encoding.UTF8.GetString(connection.StoredToken));
    }

    [Fact]
    public async Task Another_owner_sees_nothing()
    {
        var store = await ConnectedAsync();
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), "A")], Ct));

        Assert.Null(await store.GetConnectionAsync(Other, Ct));
        Assert.Empty(await store.ListNotesAsync(Other, "tid:oid", Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_token_that_cannot_be_read_gives_trouble(bool otherKey)
    {
        var store = await ConnectedAsync();
        key = otherKey ? new SettingsCipher(Enumerable.Repeat((byte)1, 32).ToArray()) : null;

        var connection = (await store.GetConnectionAsync(Me, Ct))!;

        Assert.Equal((null, VaultTrouble.SignedOut), (connection.Token, connection.Trouble));
        Assert.Equal(VaultTrouble.SignedOut, Assert.Single(await store.ListConnectionsAsync(Ct)).Trouble);
    }

    [Fact]
    public async Task Without_a_settings_key_no_token_is_stored()
    {
        var store = await ConnectedAsync();
        var read = (await store.GetConnectionAsync(Me, Ct))!;
        key = null;

        Assert.False(await store.SignInAsync(Me, "tid:other", "", "new", Now, Ct));
        Assert.False(await store.RenewTokenAsync(read, "new", Ct));

        key = new SettingsCipher(new byte[32]);
        var kept = (await store.GetConnectionAsync(Me, Ct))!;
        Assert.Equal(("tid:oid", Token), (kept.AccountId, kept.Token));
    }

    [Fact]
    public async Task A_stored_token_does_not_work_for_another_purpose()
    {
        var store = await ConnectedAsync();
        var stored = (await store.GetConnectionAsync(Me, Ct))!.StoredToken;

        Assert.Null(key!.TryUnprotect("claude.token", stored));
    }

    [Fact]
    public async Task A_run_result_is_read_back()
    {
        var store = await ConnectedAsync();

        Assert.True(await store.SaveRunAsync((await store.GetConnectionAsync(Me, Ct))!, Result, Ct));

        var connection = (await store.GetConnectionAsync(Me, Ct))!;
        Assert.Equal(Result, new VaultRunResult(connection.Trouble, connection.RetryAfter, connection.Folder, connection.FolderItemId,
            connection.LastSyncedAt, connection.Waiting, connection.FolderUrl, connection.Progress));
        Assert.Equal(Token, connection.Token);
    }

    [Theory]
    [InlineData("tid:oid", true)]
    [InlineData("tid:other", false)]
    public async Task A_new_sign_in_clears_the_trouble_and_keeps_the_folder_only_for_the_same_account(string account, bool same)
    {
        var store = await ConnectedAsync();
        Assert.True(await store.SaveRunAsync((await store.GetConnectionAsync(Me, Ct))!, Result, Ct));

        Assert.True(await store.SignInAsync(Me, account, "new name", "second", Now.AddHours(1), Ct));

        var connection = (await store.GetConnectionAsync(Me, Ct))!;
        Assert.Equal((account, "new name", "second", Now.AddHours(1)), (connection.AccountId, connection.AccountName, connection.Token, connection.SavedAt));
        Assert.Equal((null, null, 0), (connection.Trouble, connection.RetryAfter, connection.Waiting));
        Assert.Equal(same ? ("Apps/Squirrel", "folder-id", Now.AddMinutes(1), "https://onedrive.example/squirrel") : (null, null, (DateTimeOffset?)null, null),
            (connection.Folder, connection.FolderItemId, connection.LastSyncedAt, connection.FolderUrl));
        Assert.Null(connection.Progress);
    }

    [Theory]
    [InlineData("tid:oid")]
    [InlineData("tid:other")]
    public async Task A_run_of_an_earlier_sign_in_stores_nothing(string account)
    {
        var store = await ConnectedAsync();
        var read = (await store.GetConnectionAsync(Me, Ct))!;
        Assert.True(await store.SignInAsync(Me, account, "", "second", Now.AddHours(1), Ct));

        Assert.False(await store.SaveRunAsync(read, Result, Ct));
        Assert.False(await store.RenewTokenAsync(read, "stale", Ct));

        var connection = (await store.GetConnectionAsync(Me, Ct))!;
        Assert.Equal(("second", (string?)null), (connection.Token, connection.Trouble));
    }

    [Fact]
    public async Task A_progress_is_read_back_and_the_result_of_a_run_replaces_it()
    {
        var store = await ConnectedAsync();
        var read = (await store.GetConnectionAsync(Me, Ct))!;
        var progress = new VaultProgress(120, 318, "Hyperion", Now);

        Assert.True(await store.SaveProgressAsync(read, progress, Ct));
        Assert.Equal(progress, (await store.GetConnectionAsync(Me, Ct))!.Progress);
        Assert.True(await store.SaveRunAsync(read, Result with { Progress = null }, Ct));

        Assert.Null((await store.GetConnectionAsync(Me, Ct))!.Progress);
    }

    [Theory]
    [InlineData("tid:oid")]
    [InlineData("tid:other")]
    public async Task A_progress_of_an_earlier_sign_in_is_not_stored(string account)
    {
        var store = await ConnectedAsync();
        var read = (await store.GetConnectionAsync(Me, Ct))!;
        Assert.True(await store.SignInAsync(Me, account, "", "second", Now.AddHours(1), Ct));

        Assert.False(await store.SaveProgressAsync(read, new VaultProgress(1, 2, "A", Now), Ct));

        Assert.Null((await store.GetConnectionAsync(Me, Ct))!.Progress);
    }

    [Fact]
    public async Task A_renewed_token_replaces_only_the_token_that_was_read()
    {
        var store = await ConnectedAsync();
        var read = (await store.GetConnectionAsync(Me, Ct))!;

        Assert.True(await store.RenewTokenAsync(read, "renewed", Ct));
        Assert.False(await store.RenewTokenAsync(read, "late", Ct));

        Assert.Equal("renewed", (await store.GetConnectionAsync(Me, Ct))!.Token);
        Assert.True(await store.SaveRunAsync(read, Result, Ct));
    }

    [Fact]
    public async Task The_connections_are_listed_by_provider_then_user()
    {
        var store = await ConnectedAsync();
        Assert.True(await store.SignInAsync(Other, "tid:oid", "", "other", Now, Ct));

        Assert.Equal([(Other, "other"), (Me, Token)], (await store.ListConnectionsAsync(Ct)).Select(c => (c.Owner, c.Token!)));
    }

    [Fact]
    public async Task A_disconnect_forgets_the_connection_and_keeps_the_notes()
    {
        var store = await ConnectedAsync();
        var read = (await store.GetConnectionAsync(Me, Ct))!;
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), "A")], Ct));

        await store.DisconnectAsync(Me, Ct);
        await store.DisconnectAsync(Me, Ct);

        Assert.Null(await store.GetConnectionAsync(Me, Ct));
        Assert.False(await store.SaveRunAsync(read, Result, Ct));
        Assert.False(await store.ChangeNotesAsync(Me, "tid:oid", Now, [Link("a")], [], Ct));
        Assert.Single(await store.ListNotesAsync(Me, "tid:oid", Ct));
    }

    [Fact]
    public async Task Every_value_of_a_note_is_read_back_and_a_second_store_replaces_it()
    {
        var store = await ConnectedAsync();
        var pending = Note(Link("b"), "B");
        var written = new WrittenVaultNote(new VaultNode(VaultNodes.Entity, "a"), "People", "Ada", "item-id", "etag", 2, VaultNoteStates.Yours,
            new VaultHashes("p", "c"), Now, null, true, true, "The file", "read,files", true);
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [pending, written], Ct));
        Assert.Equal([written, pending], await store.ListNotesAsync(Me, "tid:oid", Ct));

        var confirmed = pending with { ItemId = "b-id", Written = pending.Sending, WrittenAt = Now, Sending = null, State = VaultNoteStates.Gone };
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [confirmed], Ct));

        Assert.Equal([written, confirmed], await store.ListNotesAsync(Me, "tid:oid", Ct));
    }

    [Fact]
    public async Task A_note_leaves_the_list_or_goes_over_to_another_node()
    {
        var store = await ConnectedAsync();
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), "A"), Note(Link("b"), "B")], Ct));

        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [Link("a"), Link("b")], [Note(Link("c"), "A")], Ct));

        Assert.Equal([Note(Link("c"), "A")], await store.ListNotesAsync(Me, "tid:oid", Ct));
    }

    [Fact]
    public async Task Two_notes_can_swap_their_names_in_one_change()
    {
        var store = await ConnectedAsync();
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), "A"), Note(Link("b"), "B")], Ct));

        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), "B"), Note(Link("b"), "A")], Ct));

        Assert.Equal(["B", "A"], (await store.ListNotesAsync(Me, "tid:oid", Ct)).Select(n => n.Name));
    }

    [Theory]
    [InlineData("Ärger", "äRGER")]
    [InlineData("σ", "ς")]
    public async Task A_name_that_is_taken_without_regard_to_case_changes_nothing(string taken, string again)
    {
        var store = await ConnectedAsync();
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), taken), Note(Link("b"), "B")], Ct));

        Assert.False(await store.ChangeNotesAsync(Me, "tid:oid", Now, [Link("b")], [Note(Link("c"), "C"), Note(Link("d"), again)], Ct));

        Assert.Equal([taken, "B"], (await store.ListNotesAsync(Me, "tid:oid", Ct)).Select(n => n.Name));
    }

    [Fact]
    public async Task The_run_lock_has_one_holder_for_each_user_and_blocks_no_change_of_the_connection()
    {
        var store = await ConnectedAsync();

        var held = await store.TryLockRunAsync(Me, Ct);

        Assert.NotNull(held);
        Assert.Null(await store.TryLockRunAsync(Me, Ct));
        await using (var other = await store.TryLockRunAsync(Other, Ct))
        {
            Assert.NotNull(other);
        }

        await store.DisconnectAsync(Me, Ct);
        await held.DisposeAsync();
        await held.DisposeAsync();
        await using var again = await store.TryLockRunAsync(Me, Ct);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task A_change_of_the_list_with_an_earlier_sign_in_changes_nothing()
    {
        var store = await ConnectedAsync();
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), "A")], Ct));
        Assert.True(await store.SignInAsync(Me, "tid:oid", "", "second", Now.AddHours(1), Ct));

        Assert.False(await store.ChangeNotesAsync(Me, "tid:oid", Now, [Link("a")], [Note(Link("b"), "B")], Ct));

        Assert.Equal([Note(Link("a"), "A")], await store.ListNotesAsync(Me, "tid:oid", Ct));
    }

    [Fact]
    public async Task Each_account_has_its_own_list_with_its_own_names()
    {
        var store = await ConnectedAsync();
        Assert.True(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("a"), "A")], Ct));
        Assert.True(await store.SignInAsync(Me, "tid:other", "", "second", Now, Ct));

        Assert.Empty(await store.ListNotesAsync(Me, "tid:other", Ct));
        Assert.False(await store.ChangeNotesAsync(Me, "tid:oid", Now, [], [Note(Link("b"), "B")], Ct));
        Assert.True(await store.ChangeNotesAsync(Me, "tid:other", Now, [], [Note(Link("a"), "A")], Ct));
        Assert.Single(await store.ListNotesAsync(Me, "tid:oid", Ct));
    }
}
