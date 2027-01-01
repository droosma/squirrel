using System.Data.Common;
using System.Reflection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Xunit.Abstractions;

namespace Squirrel.Tests;

/// <summary>
/// A new database with all migrations applied, for one test class. Each test empties the tables first. The stores under test connect with the
/// rights of the services on a real install (<see cref="InstalledPostgres"/>, #570).
/// </summary>
public sealed class PostgresDatabase : IAsyncLifetime
{
    /// <summary>The services' role.</summary>
    public IDbContextFactory<SquirrelDbContext> Contexts { get; private set; } = null!;

    private IDbContextFactory<SquirrelDbContext> owner = null!;

    private string appConnectionString = null!;

    /// <summary>The services' role, with an interceptor that sees what a store sends.</summary>
    public IDbContextFactory<SquirrelDbContext> ContextsWith(IInterceptor interceptor) => TestServers.Contexts(appConnectionString, interceptor);

    /// <summary>The database owner's role, for a test that changes the schema.</summary>
    public IDbContextFactory<SquirrelDbContext> Owner => owner;

    public async Task InitializeAsync()
    {
        var database = await InstalledPostgres.CreateAsync();
        owner = TestServers.Contexts(database.OwnerConnectionString);
        await using (var db = await owner.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        await database.GrantAppRoleAsync();
        appConnectionString = database.AppConnectionString;
        Contexts = TestServers.Contexts(appConnectionString);
    }

    public async Task TruncateAsync()
    {
        await using var db = await owner.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE captures, queue_jobs, capture_contents, capture_steps, worker_heartbeats, access_tokens, topics, entities, entity_aliases, claims, links, reading_queue, asks, digest_runs, researches, research_findings, research_questions, research_messages, research_suggestions, research_looks, learnings, learning_sources, learning_pairs, item_extracts, onedrive_connections, vault_notes, users, user_logins, instance_settings, instance_settings_version, setup_state");
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[Trait("Backend", "Postgres")]
public class PostgresCaptureStoreTests(PostgresDatabase database) : CaptureStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<ICaptureStore> EmptyStoreAsync()
    {
        await database.TruncateAsync();
        return new PostgresCaptureStore(database.Contexts);
    }

    /// <summary>#1124: the links that the backfill of the previous release blocked get their status back; a new link stays blocked.</summary>
    [Fact]
    public async Task The_restore_migration_gives_the_links_that_the_backfill_blocked_their_status_back()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261229124806_VaultNoteSearched");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, summary)
            SELECT id, 2, 'https://example.com/' || id, 'web', status, now(), now(), 'pwa/1', summary
            FROM (VALUES ('ran-before', 'blocked-quota', 's'), ('old', 'blocked-auth', 's'), ('new', 'blocked-quota', 's'),
                ('new-again', 'blocked-quota', 's'), ('no-summary', 'blocked-quota', NULL), ('fine', 'summarised', 's'), ('read', 'summarised', 's')) AS i (id, status, summary);
            INSERT INTO capture_steps (item_id, run_id, step, handler, version, status, started_at, finished_at)
            SELECT item, run, step, 'h', '1', status, now() - age::interval, now() - age::interval
            FROM (VALUES
                ('ran-before', 'r1', 'summarise', 'done', '2 hours'), ('ran-before', 'r2', 'distil', 'done', '2 hours'),
                ('ran-before', 'r3', 'distil', 'done', '1 hour'), ('ran-before', 'r3', 'learnings', 'blocked-quota', '1 hour'),
                ('old', 'r1', 'summarise', 'done', '9 days'), ('old', 'r2', 'distil', 'blocked-auth', '1 hour'),
                ('new', 'r1', 'summarise', 'done', '2 hours'), ('new', 'r2', 'follow', 'done', '2 hours'), ('new', 'r2', 'distil', 'blocked-quota', '2 hours'),
                ('new-again', 'r1', 'summarise', 'done', '3 days'), ('new-again', 'r2', 'distil', 'blocked-quota', '3 days'),
                ('new-again', 'r3', 'follow', 'done', '1 hour'), ('new-again', 'r3', 'distil', 'blocked-quota', '1 hour'),
                ('no-summary', 'r1', 'summarise', 'blocked-quota', '9 days'),
                ('fine', 'r1', 'summarise', 'done', '9 days'),
                ('read', 'r1', 'distil', 'done', '9 days')) AS s (item, run, step, status, age);
            INSERT INTO queue_jobs (item_id, reason, lane, from_step, attempts)
            VALUES ('ran-before', 'reprocess', 'knowledge', 'distil', 0), ('new', 'reprocess', 'knowledge', 'distil', 0),
                ('ran-before', 'captured', NULL, NULL, 0), ('read', 'reprocess', 'knowledge', 'learnings', 0),
                ('fine', 'reprocess', 'knowledge', 'distil', 0);
            """);

        await db.Database.MigrateAsync();

        Assert.Equal(
            ["fine=summarised", "new-again=blocked-quota", "new=blocked-quota", "no-summary=blocked-quota", "old=summarised", "ran-before=summarised", "read=summarised"],
            (await db.Database.SqlQuery<string>($"SELECT id || '=' || status AS \"Value\" FROM captures").ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(["fine:reprocess", "new:reprocess", "ran-before:captured", "read:backfill"],
            (await db.Database.SqlQuery<string>($"SELECT item_id || ':' || reason AS \"Value\" FROM queue_jobs").ToListAsync()).Order(StringComparer.Ordinal));
    }

    /// <summary>#23 step 4b: the legacy steps column is gone, and an item reads back with no steps.</summary>
    [Fact]
    public async Task A_capture_is_stored_without_the_legacy_steps_column()
    {
        var store = await EmptyStoreAsync();
        await store.CreateIfAbsentAsync(new CaptureItem("a", 2, "https://example.com/a", null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z",
            "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z"), CancellationToken.None);

        await using var db = await database.Contexts.CreateDbContextAsync();
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'captures' AND column_name = 'steps'").SingleAsync());
        Assert.Empty((await store.GetAsync("a", CancellationToken.None))!.Steps);
    }

    /// <summary>
    /// Review of #460: two concurrent owner-backfills must not overwrite each other's work. Every item gets one owner and the two
    /// batches count disjoint rows: the locking CTE skips rows another backfill holds, and the outer owner_provider IS NULL is
    /// checked again after the row lock, so a row filled in between is neither rewritten nor counted twice.
    /// </summary>
    [Fact]
    public async Task Two_concurrent_backfills_assign_each_item_once_and_count_disjoint_rows()
    {
        await database.TruncateAsync();
        var store = new PostgresCaptureStore(database.Contexts);
        for (var i = 0; i < 6; i++)
        {
            await store.CreateIfAbsentAsync(new CaptureItem($"u{i}", 2, $"https://example.com/u{i}", null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z",
                "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z"), CancellationToken.None);
        }

        var results = await Task.WhenAll(
            store.AssignMissingOwnerAsync(new ItemOwner("github", "a"), 4, CancellationToken.None),
            store.AssignMissingOwnerAsync(new ItemOwner("github", "b"), 4, CancellationToken.None));

        await using var check = await database.Contexts.CreateDbContextAsync();
        var owners = await check.Database.SqlQuery<string>($"""SELECT owner_provider || ':' || owner_user_id AS "Value" FROM captures WHERE owner_provider IS NOT NULL""").ToListAsync();
        Assert.Equal(results[0] + results[1], owners.Count); // every assigned item counted exactly once: no overwrite, no double count
        Assert.All(owners, owner => Assert.Contains(owner, new[] { "github:a", "github:b" }));
    }

    // The INSERT of the release before v2: the new columns get their defaults (tags '{}', archived_at and updated_at null).
    protected override async Task StoreV1ItemAsync(ICaptureStore store, string id, string capturedAt)
    {
        await using var db = await database.Contexts.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, title, text, note, source_type, status, captured_at, received_at, client, summary)
            VALUES ({id}, 1, {"https://example.com/" + id}, NULL, NULL, NULL, 'web', 'captured',
                    {DateTimeOffset.Parse(capturedAt).ToUniversalTime()}, {new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero)}, 'pwa/1', NULL)
            """);
    }
}

[Trait("Backend", "Postgres")]
public class PostgresUserDataStoreTests(PostgresDatabase database, ITestOutputHelper output) : UserDataStoreContract, IClassFixture<PostgresDatabase>
{
    private byte[] settingsKey = new byte[32];

    protected override void ChangeSettingsKey(byte[] key) => settingsKey = key;

    protected override async Task<UserDataStores> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        var contexts = database.Contexts;
        Func<CancellationToken, Task<SettingsCipher?>> cipher = _ => Task.FromResult<SettingsCipher?>(new SettingsCipher(settingsKey));
        return new UserDataStores(new PostgresUserDataStore(contexts, TimeProvider.System, cipher), new PostgresCaptureStore(contexts), new PostgresContentStore(contexts),
            new PostgresStepStore(contexts), new PostgresKnowledgeStore(contexts), new PostgresReadingQueueStore(contexts, TimeProvider.System),
            new PostgresAskStore(contexts, TimeProvider.System), new PostgresResearchStore(contexts, TimeProvider.System), new PostgresAccessTokenStore(contexts),
            new PostgresVaultStore(contexts, cipher), new PostgresProcessingQueue(contexts))
        {
            Learnings = new PostgresLearningStore(contexts, TimeProvider.System), Extracts = new PostgresExtractStore(contexts),
            Users = new PostgresUserStore(contexts), Logins = new PostgresUserLogins(contexts, TimeProvider.System),
        };
    }

    /// <summary>#590: every table of the database with an owner column, so a new one fails here until the delete knows it.</summary>
    [Fact]
    public async Task No_row_of_the_deleted_user_is_left_in_any_table_with_an_owner()
    {
        var stores = await EmptyStoresAsync();
        var users = new PostgresUserStore(database.Contexts);
        foreach (var owner in new[] { Gone, Stays })
        {
            await users.AddAsync(new AppUser(owner.Provider, owner.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
            await new PostgresUserLogins(database.Contexts, TimeProvider.System).AddAsync(
                new UserLogin("microsoft-" + owner.Provider, "1", owner, null, DateTimeOffset.UnixEpoch, false), default);
            var filled = await FillAsync(stores, owner);
            var graph = new KnowledgeOwner(owner.Provider, owner.UserId);
            var ids = (await stores.Learnings!.ReplaceForItemAsync(graph, filled.ItemId,
                [new LearningEntry("A learning.", "Why.", null, null, 0), new LearningEntry("Another.", "Why.", null, null, 1)], default)).Ids;
            await stores.Learnings.AnswerAsync(graph, ids[0], ids[1], false, default);
        }

        var before = await CountAsync();
        await stores.UserData.DeleteAllAsync(Gone, default);
        await users.DeleteAsync(Gone.Provider, Gone.UserId, default);
        var after = await CountAsync();

        output.WriteLine("table: deleted user before -> after, other user before -> after");
        foreach (var (table, count) in before)
        {
            output.WriteLine($"{table}: {count.Gone} -> {after[table].Gone}, {count.Stays} -> {after[table].Stays}");
        }

        Assert.Equal(["access_tokens", "asks", "captures", "claims", "digest_runs", "entities", "learning_pairs", "learnings", "links", "onedrive_connections", "reading_queue", "research_looks", "researches", "topics", "user_logins", "users", "vault_notes"], before.Keys);
        Assert.All(before.Values, count => Assert.True(count.Gone > 0 && count.Stays > 0));
        Assert.All(after, table => Assert.Equal((0L, before[table.Key].Stays), table.Value));
    }

    [Fact]
    public async Task A_failure_halfway_deletes_nothing_and_the_delete_can_be_repeated()
    {
        var stores = await EmptyStoresAsync();
        await FillAsync(stores, Gone);
        var before = await CountAsync();
        await using var db = await database.Owner.CreateDbContextAsync();
        // The captures are the last delete of the transaction.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER refuse BEFORE DELETE ON captures FOR EACH ROW EXECUTE FUNCTION refuse();
            """);
        try
        {
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => stores.UserData.DeleteAllAsync(Gone, default));
            Assert.Equal(before, await CountAsync());
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse ON captures; DROP FUNCTION refuse();");
        }

        await stores.UserData.DeleteAllAsync(Gone, default);

        Assert.All((await CountAsync()).Values, count => Assert.Equal(0, count.Gone));
    }

    [Fact]
    public async Task No_row_has_the_merged_user_as_owner_in_any_table_with_an_owner()
    {
        var stores = await EmptyStoresAsync();
        await FillForCountAsync(stores);
        var before = await CountAsync();

        await stores.UserData.MergeAsync(Gone, Stays, default);
        var after = await CountAsync();

        output.WriteLine("table: merged user before -> after, other user before -> after");
        foreach (var (table, count) in before)
        {
            output.WriteLine($"{table}: {count.Gone} -> {after[table].Gone}, {count.Stays} -> {after[table].Stays}");
        }

        // A new table with an owner column is here without rows, so it fails until FillAsync and the merge know it.
        Assert.All(before, table => Assert.True(table.Value.Gone > 0 && table.Value.Stays > 0, table.Key));
        Assert.All(after, table => Assert.True(table.Value.Gone == 0, table.Key));
        // Rows that become one, and the OneDrive connection of the merged user, which goes. Every other row is still there.
        foreach (var (table, count) in before)
        {
            var total = count.Gone + count.Stays;
            var expected = table switch
            {
                "onedrive_connections" => count.Stays,
                "topics" or "entities" or "users" => count.Stays,
                // Both users get the login row of their key, which they did not have.
                "user_logins" => total + 2,
                _ => total,
            };
            Assert.True(expected == after[table].Stays, $"{table}: {after[table].Stays} rows, expected {expected}");
        }
    }

    [Fact]
    public async Task A_failure_halfway_changes_nothing_and_the_merge_can_be_repeated()
    {
        var stores = await EmptyStoresAsync();
        await FillForCountAsync(stores);
        var before = await CountAsync();
        await using var db = await database.Owner.CreateDbContextAsync();
        // The user row is the last delete of the transaction.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER refuse BEFORE DELETE ON users FOR EACH ROW EXECUTE FUNCTION refuse();
            """);
        try
        {
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => stores.UserData.MergeAsync(Gone, Stays, default));
            Assert.Equal(before, await CountAsync());
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER refuse ON users; DROP FUNCTION refuse();");
        }

        await stores.UserData.MergeAsync(Gone, Stays, default);

        Assert.All((await CountAsync()).Values, count => Assert.Equal(0, count.Gone));
    }

    /// <summary>Gives both users a row in every table with an owner.</summary>
    private async Task FillForCountAsync(UserDataStores stores)
    {
        foreach (var owner in new[] { Gone, Stays })
        {
            await stores.Users.AddAsync(new AppUser(owner.Provider, owner.UserId, null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
            await stores.Logins.AddAsync(new UserLogin("microsoft-" + owner.Provider, "1", owner, null, DateTimeOffset.UnixEpoch, false), default);
            var filled = await FillAsync(stores, owner);
            var graph = new KnowledgeOwner(owner.Provider, owner.UserId);
            var ids = (await stores.Learnings!.ReplaceForItemAsync(graph, filled.ItemId,
                [new LearningEntry("A learning.", "Why.", null, null, 0), new LearningEntry("Another.", "Why.", null, null, 1)], default)).Ids;
            await stores.Learnings.AnswerAsync(graph, ids[0], ids[1], false, default);
        }
    }

    /// <summary>Rows of the two users in each table of the database that has a column for an owner or a user.</summary>
    private async Task<SortedDictionary<string, (long Gone, long Stays)>> CountAsync()
    {
        await using var db = await database.Contexts.CreateDbContextAsync();
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || '.' || column_name AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND (column_name LIKE '%owner%' OR column_name LIKE '%user%')
            """).ToListAsync();
        var counts = new SortedDictionary<string, (long, long)>(StringComparer.Ordinal);
        foreach (var table in columns.GroupBy(c => c.Split('.')[0], c => c.Split('.')[1]))
        {
            var userId = table.Contains("owner_user_id") ? "owner_user_id" : "user_id";
            var provider = table.Contains("owner_provider") ? "owner_provider" : table.Contains("user_provider") ? "user_provider" : "provider";
            Assert.True(table.Contains(userId), $"{table.Key}: an owner column that this test does not know");
            var sql = $"SELECT count(*) AS \"Value\" FROM {table.Key} WHERE {provider} = {{0}} AND {userId} = {{1}}";
            counts[table.Key] = (await db.Database.SqlQueryRaw<long>(sql, Gone.Provider, Gone.UserId).SingleAsync(),
                await db.Database.SqlQueryRaw<long>(sql, Stays.Provider, Stays.UserId).SingleAsync());
        }

        return counts;
    }
}

[Trait("Backend", "Postgres")]
public class PostgresExtractStoreTests(PostgresDatabase database) : ExtractStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<ExtractStores> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return new ExtractStores(new PostgresCaptureStore(database.Contexts), new PostgresExtractStore(database.Contexts));
    }

    /// <summary>A writer of the pipeline holds its item: a replace of the extracts must not wait for that hold.</summary>
    [Fact]
    public async Task A_replace_does_not_wait_for_a_hold_on_the_item()
    {
        var stores = await EmptyStoresAsync();
        await stores.Items.CreateIfAbsentAsync(new CaptureItem("held", 2, "https://example.com/held", null, null, null, "web", CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-12-01T00:00:00.000Z"), CancellationToken.None);
        await using var hold = await new PostgresKnowledgeStore(database.Contexts).HoldItemAsync("held", CancellationToken.None);
        using var limit = new CancellationTokenSource(TestWait.Hang);

        Assert.True(await stores.Extracts.ReplaceAsync("held", "facts", [new ExtractEntry("x", null, null)], 1, limit.Token));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresLearningStoreTests(PostgresDatabase database, ITestOutputHelper output) : LearningStoreContract, IClassFixture<PostgresDatabase>
{
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    protected override async Task<LearningStores> EmptyStoresAsync(TimeProvider time)
    {
        await database.TruncateAsync();
        return new LearningStores(new PostgresCaptureStore(database.Contexts), new PostgresKnowledgeStore(database.Contexts),
            new PostgresLearningStore(database.Contexts, time));
    }

    private static async Task<string> ItemAsync(ICaptureStore items, string id)
    {
        await items.CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, "Title", null, null, "web", CaptureStatus.Summarised,
            "2026-12-01T00:00:00.000Z", "2026-12-01T00:00:00.000Z", "pwa/1", "Summary", [], [], null, "2026-12-01T00:00:00.000Z")
        { Owner = new ItemOwner(Me.Provider, Me.UserId) }, Ct);
        return id;
    }

    private static LearningEntry Entry(string text, string? join = null, string? ask = null) => new(text, "why " + text, null, null, 0, join, ask);

    private static async Task<string> LearnAsync(LearningStores stores, string itemId, string text, string? join = null, string? ask = null) =>
        Assert.Single((await stores.Learnings.ReplaceForItemAsync(Me, await ItemAsync(stores.Items, itemId), [Entry(text, join, ask)], Ct)).Ids);

    [Fact]
    public async Task Two_items_that_join_one_learning_at_the_same_time_give_two_sources_without_a_deadlock()
    {
        var stores = await EmptyStoresAsync(TimeProvider.System);
        var id = await LearnAsync(stores, "first", "one");
        for (var i = 0; i < 10; i++)
        {
            var a = await ItemAsync(stores.Items, $"a{i}");
            var b = await ItemAsync(stores.Items, $"b{i}");
            await using var other = await database.Contexts.CreateDbContextAsync();
            await using var transaction = await other.Database.BeginTransactionAsync();
            await other.Database.ExecuteSqlAsync($"SELECT id FROM learnings WHERE id = {id} FOR UPDATE");

            var joins = new[] { a, b }.Select(item => Task.Run(() => stores.Learnings.ReplaceForItemAsync(Me, item, [Entry("one", id)], Ct))).ToArray();
            Assert.NotSame(joins[0], await Task.WhenAny(joins[0], Task.Delay(TimeSpan.FromMilliseconds(100))));
            await transaction.CommitAsync();
            var results = await Task.WhenAll(joins).WaitAsync(TestWait.Hang);

            Assert.All(results, result => Assert.Equal(id, Assert.Single(result.Ids)));
        }

        var page = await stores.Learnings.ListAsync(Me, new LearningQuery(LearningSorts.Heard, false, null, null), Ct);
        Assert.Equal(1, page.Total);
        Assert.Equal(21, Assert.Single(page.Learnings).Links);
    }

    [Fact]
    public async Task Answers_joins_and_deletes_at_the_same_time_end_without_a_deadlock_or_a_learning_without_a_source()
    {
        var stores = await EmptyStoresAsync(TimeProvider.System);
        var scope = new OwnerScope(new ItemOwner(Me.Provider, Me.UserId), false);
        for (var i = 0; i < 15; i++)
        {
            var x = await LearnAsync(stores, $"x{i}", $"x{i}");
            var y = await LearnAsync(stores, $"y{i}", $"y{i}", ask: x);
            await LearnAsync(stores, $"z{i}", $"z{i}", ask: y);
            var joining = await ItemAsync(stores.Items, $"j{i}");

            await Task.WhenAll(
                Task.Run(() => stores.Learnings.AnswerAsync(Me, x, y, true, Ct)),
                Task.Run(() => stores.Learnings.ReplaceForItemAsync(Me, joining, [Entry($"y{i}", y, x)], Ct)),
                Task.Run(() => stores.Items.DeleteAsync(scope, $"y{i}", Ct)),
                Task.Run(() => stores.Items.DeleteAsync(scope, $"x{i}", Ct))).WaitAsync(TestWait.Hang);
        }

        await using var db = await database.Contexts.CreateDbContextAsync();
        Assert.Equal(0, await db.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM learnings l WHERE NOT EXISTS (SELECT 1 FROM learning_sources s WHERE s.learning_id = l.id AND s.item_id = l.text_item_id)").SingleAsync());
    }

    [Fact]
    public async Task A_call_that_waited_and_finds_another_learning_to_lock_releases_its_locks_and_locks_again()
    {
        var stores = await EmptyStoresAsync(TimeProvider.System);
        var before = await LearnAsync(stores, "moving", "one");
        var after = await LearnAsync(stores, "other", "two");
        await using var first = await database.Contexts.CreateDbContextAsync();
        await using var mover = await first.Database.BeginTransactionAsync();
        await first.Database.ExecuteSqlAsync($"SELECT id FROM learnings WHERE id = {before} FOR UPDATE");
        await using var second = await database.Contexts.CreateDbContextAsync();
        await using var holder = await second.Database.BeginTransactionAsync();
        await second.Database.ExecuteSqlAsync($"SELECT id FROM learnings WHERE id = {after} FOR NO KEY UPDATE");

        var delete = Task.Run(() => stores.Items.DeleteAsync(new OwnerScope(new ItemOwner(Me.Provider, Me.UserId), false), "moving", Ct));
        Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(TimeSpan.FromMilliseconds(500))));
        await first.Database.ExecuteSqlAsync($"UPDATE learning_sources SET learning_id = {after} WHERE learning_id = {before}");
        await mover.CommitAsync();
        Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(TimeSpan.FromMilliseconds(500))));

        await second.Database.ExecuteSqlAsync($"SELECT id FROM learnings WHERE id = {before} FOR UPDATE NOWAIT");
        await holder.CommitAsync();
        Assert.True(await delete.WaitAsync(TestWait.Hang));
        Assert.Equal("two", (await stores.Learnings.GetAsync(Me, after, Ct))!.Learning.Text);
    }

    [Fact]
    public async Task An_item_that_the_previous_release_deletes_leaves_no_learning_without_a_source_and_no_question_of_it()
    {
        var stores = await EmptyStoresAsync(TimeProvider.System);
        var kept = await LearnAsync(stores, "kept", "one");
        var only = await LearnAsync(stores, "only", "two", ask: kept);
        var shared = await LearnAsync(stores, "leading", "leading words");
        await LearnAsync(stores, "second", "second words", join: shared);
        await LearnAsync(stores, "asking", "three", ask: kept);
        await using var db = await database.Contexts.CreateDbContextAsync();

        await db.Database.ExecuteSqlAsync($"DELETE FROM captures WHERE id IN ('only', 'leading', 'asking')");

        var store = stores.Learnings;
        var page = await store.ListAsync(Me, new LearningQuery(LearningSorts.Heard, false, null, null), Ct);
        Assert.Equal((2, 2), (page.Total, page.Learnings.Count));
        Assert.Null(await store.GetAsync(Me, only, Ct));
        Assert.Empty((await store.GetAsync(Me, kept, Ct))!.Asks);
        var detail = (await store.GetAsync(Me, shared, Ct))!;
        Assert.Equal("second words", detail.Learning.Text);
        Assert.True(Assert.Single(detail.Sources).Original);
        Assert.Equal(2, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM learnings").SingleAsync());
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM learning_pairs").SingleAsync());
    }

    [Fact]
    public async Task A_page_and_the_candidates_of_2000_learnings_each_use_the_index_and_take_under_100_ms()
    {
        var stores = await EmptyStoresAsync(TimeProvider.System);
        await ItemAsync(stores.Items, "new");
        await using var db = await database.Contexts.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, owner_provider, owner_user_id)
            SELECT 'i' || n, 2, 'https://example.com/' || n, 'web', 'summarised', now(), now(), 'pwa/1', 'github', '1' FROM generate_series(1, 400) n;
            INSERT INTO topics (id, provider, user_id, name, name_key, kind, state, created_at, updated_at)
            VALUES ('t', 'github', '1', 'rust', 'rust', 'topic', 'active', now(), now());
            INSERT INTO links (provider, user_id, kind, from_type, from_id, to_type, to_id, origin, source_item_id, created_at)
            SELECT 'github', '1', 'item-topic', 'item', id, 'topic', 't', 'model', id, now() FROM captures WHERE id = 'new' OR id LIKE 'i%';
            INSERT INTO learnings (id, owner_provider, owner_user_id, text, why, how, text_item_id, created_at)
            SELECT 'l' || n, 'github', '1', 'Guard the hooks of rule ' || n, 'Because a rule without a check is lost.', 'Run the check before each commit.',
                   'i' || (1 + n % 400), now() - n * interval '1 second' FROM generate_series(1, 2000) n;
            INSERT INTO learning_sources (learning_id, item_id, text, why, position, added_at)
            SELECT 'l' || n, 'i' || (1 + (n + m) % 400), 'Guard the hooks', 'Why.', 0, now() FROM generate_series(1, 2000) n, generate_series(0, 1) m;
            INSERT INTO learnings (id, owner_provider, owner_user_id, text, why, how, text_item_id, created_at)
            SELECT 'x' || n, 'github', '2', 'Water the plants of bed ' || n, 'Because they are dry.', 'Each morning.', 'new', now() FROM generate_series(1, 2000) n;
            """);
        await using (var owner = await database.Owner.CreateDbContextAsync())
        {
            await owner.Database.ExecuteSqlRawAsync("ANALYZE");
        }

        var statements = new StatementRecorder();
        var store = new PostgresLearningStore(database.ContextsWith(statements), TimeProvider.System);
        var query = new LearningQuery(LearningSorts.Heard, false, null, null);
        var next = query with { ContinuationToken = (await store.ListAsync(Me, query, Ct)).ContinuationToken };

        statements.Clear();
        var (second, list) = await FastestAsync(() => store.ListAsync(Me, next, Ct));
        var listPlans = await PlansAsync(statements);
        statements.Clear();
        var (candidates, found) = await FastestAsync(() => store.CandidatesAsync(Me, "new", ["How to guard the hooks of a rule before a commit"], 80, Ct));
        var candidatePlans = await PlansAsync(statements);

        output.WriteLine($"2000 learnings: page of the list {list.TotalMilliseconds:F0} ms, candidates {found.TotalMilliseconds:F0} ms (fastest of 5)");
        output.WriteLine(listPlans);
        output.WriteLine(candidatePlans);
        Assert.Equal((2000, 50, 80), (second.Total, second.Learnings.Count, candidates.Count));
        foreach (var plans in new[] { listPlans, candidatePlans })
        {
            Assert.Contains("ix_learnings_owner_provider_owner_user_id", plans);
            Assert.DoesNotMatch(@"Seq Scan on (learnings|learning_sources|links)\b", plans);
        }

        Assert.True(list < TimeSpan.FromMilliseconds(100), $"The page took {list.TotalMilliseconds} ms.");
        Assert.True(found < TimeSpan.FromMilliseconds(100), $"The candidates took {found.TotalMilliseconds} ms.");
    }

    // A busy computer makes some runs slow, not all of them; a slow read is slow in every run.
    private static async Task<(T Result, TimeSpan Fastest)> FastestAsync<T>(Func<Task<T>> read)
    {
        var result = await read();
        var fastest = TimeSpan.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            result = await read();
            fastest = watch.Elapsed < fastest ? watch.Elapsed : fastest;
        }

        return (result, fastest);
    }

    private async Task<string> PlansAsync(StatementRecorder statements)
    {
        var recorded = statements.Take();
        await using var db = await database.Contexts.CreateDbContextAsync();
        await db.Database.OpenConnectionAsync(Ct);
        // The planner reads a small table whole when it likes; with this, it does so only when no index serves the read.
        await db.Database.ExecuteSqlRawAsync("SET enable_seqscan = off", Ct);
        var lines = new List<string>();
        foreach (var (sql, parameters) in recorded)
        {
            await using var explain = new NpgsqlCommand("EXPLAIN " + sql, (NpgsqlConnection)db.Database.GetDbConnection());
            explain.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
            await using var reader = await explain.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(0));
            }
        }

        await db.Database.ExecuteSqlRawAsync("RESET enable_seqscan", Ct);
        return string.Join('\n', lines);
    }

}

[Trait("Backend", "Postgres")]
public class PostgresSetupStoreTests(PostgresDatabase database) : SetupStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(ISetupStore Setup, IUserStore Users, ISettingsStore Settings)> EmptyStoresAsync(TimeProvider time)
    {
        await database.TruncateAsync();
        return (new PostgresSetupStore(database.Contexts, time), new PostgresUserStore(database.Contexts), new PostgresSettingsStore(database.Contexts));
    }

    protected override IUserLogins LoginsOf(IUserStore users, TimeProvider time) => new PostgresUserLogins(database.Contexts, time);

    // The user store keeps one admin (D114), so only a change in the database leaves the server without one.
    [Fact]
    public async Task A_used_epoch_claims_nothing_when_the_admin_is_gone()
    {
        var (setup, users, _) = await EmptyStoresAsync(TimeProvider.System);
        await setup.NewKeyAsync(TimeSpan.FromHours(24), CancellationToken.None);
        var epoch = (await setup.GetAsync(CancellationToken.None)).Epoch!;
        var admin = new AppUser("github", "1", null, null, UserRole.Admin, UserStatus.Active, DateTimeOffset.UnixEpoch);
        Assert.NotNull(await setup.ClaimAsync(epoch, admin, new HashSet<string>(), (_, _) => null, CancellationToken.None));
        await using (var db = await database.Contexts.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("DELETE FROM users");
        }

        Assert.Null(await setup.ClaimAsync(epoch, admin with { UserId = "2" }, new HashSet<string>(), (_, _) => null, CancellationToken.None));

        Assert.Empty(await users.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_table_does_not_hold_the_key()
    {
        var store = await EmptyStoreAsync(TimeProvider.System);

        var key = await store.NewKeyAsync(TimeSpan.FromHours(24), CancellationToken.None);

        await using var db = await database.Contexts.CreateDbContextAsync();
        var row = await db.Database.SqlQuery<string>($"SELECT setup_state::text AS \"Value\" FROM setup_state").SingleAsync();
        Assert.DoesNotContain(key, row, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(key)), row, StringComparison.OrdinalIgnoreCase);
    }
}

[Trait("Backend", "Postgres")]
public class PostgresStepStoreTests(PostgresDatabase database) : StepStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(ICaptureStore Items, IStepStore Steps)> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return (new PostgresCaptureStore(database.Contexts), new PostgresStepStore(database.Contexts));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresKnowledgeStoreTests(PostgresDatabase database, ITestOutputHelper output) : KnowledgeStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(ICaptureStore Items, IKnowledgeStore Knowledge)> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return (new PostgresCaptureStore(database.Contexts), new PostgresKnowledgeStore(database.Contexts));
    }

    /// <summary>#1266: a topic opens with the same number of questions, whatever the number of its items and entities.</summary>
    [Fact]
    public async Task A_topic_and_the_list_of_topics_take_the_same_number_of_questions_for_5_and_for_50_items()
    {
        var (items, knowledge) = await EmptyStoresAsync();
        var owner = new KnowledgeOwner("github", "1");
        var caller = new CallerIdentity(owner.Provider, owner.UserId, null);
        var ids = new List<string>();
        foreach (var count in new[] { 5, 50 })
        {
            var topic = (await knowledge.CreateTopicAsync(owner, "of " + count, "topic", "active", null, null, CancellationToken.None))!;
            ids.Add(topic.Id);
            for (var i = 0; i < count; i++)
            {
                var id = $"{count}-{i}";
                await items.CreateIfAbsentAsync(new CaptureItem(id, 2, "https://example.com/" + id, null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z",
                    "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z"), CancellationToken.None);
                var entity = await knowledge.UpsertEntityAsync(owner, "concept", id, ["also " + id], CancellationToken.None);
                await knowledge.AddLinkAsync(owner, new KnowledgeLink("item-topic", id, topic.Id, "owner"), CancellationToken.None);
                await knowledge.AddLinkAsync(owner, new KnowledgeLink("item-entity", id, entity.Id, "model"), CancellationToken.None);
            }
        }

        var counter = new QuestionCounter();
        var contexts = database.ContextsWith(counter);
        var topics = new TopicEndpoints(new PostgresKnowledgeStore(contexts), AllowList.Parse("github:1"), NullLogger<TopicEndpoints>.Instance,
            new PostgresResearchStore(contexts, TimeProvider.System));
        var asked = new List<int>();
        var askedForLinks = new List<int>();
        foreach (var id in ids)
        {
            counter.Count = 0;
            var result = await topics.GetAsync(caller, id, CancellationToken.None);
            var entity = ((TopicDetail)result.Body!).Entities["concept"][0];
            asked.Add(counter.Count);
            counter.Count = 0;
            var links = await topics.EntityItemsAsync(caller, id, entity.Id, _ => [], CancellationToken.None);
            Assert.Single(((TopicEntityItemsPart)links.Body!).Items);
            askedForLinks.Add(counter.Count);
        }

        counter.Count = 0;
        await topics.ListAsync(caller, null, CancellationToken.None);

        Assert.Equal(asked[0], asked[1]);
        Assert.InRange(asked[0], 1, 12);
        Assert.Equal(askedForLinks[0], askedForLinks[1]);
        Assert.InRange(askedForLinks[0], 1, 6);
        // The researches, the newest dates, the topics and the digest run: none for each topic.
        Assert.Equal(4, counter.Count);
    }

    /// <summary>#1268: the first answer of a large topic stays small. Each item names one entity of each of the six types.</summary>
    [Theory]
    [InlineData(25)]
    [InlineData(6000)]
    public async Task The_first_part_of_a_topic_is_at_most_100_kB(int count)
    {
        var (items, knowledge) = await EmptyStoresAsync();
        var owner = new KnowledgeOwner("github", "1");
        var topic = (await knowledge.CreateTopicAsync(owner, "large", "topic", "active", null, null, CancellationToken.None))!;
        Assert.True(await knowledge.SetDigestAsync(owner, topic.Id, new string('d', 1500), null, null, CancellationToken.None));
        await items.CreateIfAbsentAsync(new CaptureItem("seed", 2, "https://example.com/seed", null, null, null, "web", "captured", "2026-11-01T00:00:00.000Z",
            "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z"), CancellationToken.None);
        await using (var db = await database.Owner.CreateDbContextAsync())
        {
            // All columns but the generated ones.
            var columns = await db.Database.SqlQueryRaw<string>(
                "SELECT string_agg(quote_ident(column_name), ', ') AS \"Value\" FROM information_schema.columns WHERE table_name = 'captures' AND is_generated = 'NEVER'").SingleAsync();
            var insert = $$"""
                INSERT INTO captures ({{columns}}) SELECT {{columns}} FROM (SELECT (jsonb_populate_record(c, jsonb_build_object(
                    'id', md5('i' || n)::uuid::text,
                    'url', 'https://example.com/articles/2026/11/a-sample-item-with-a-long-address-' || n,
                    'title', 'Sample item ' || n || ': a title of the usual length for a saved article'))).*
                FROM captures c, generate_series(1, {0}) AS n WHERE c.id = 'seed') AS made
                """;
            await db.Database.ExecuteSqlRawAsync(insert, count);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO links (provider, user_id, kind, from_type, from_id, to_type, to_id, origin, created_at)
                SELECT 'github', '1', 'item-topic', 'item', md5('i' || n)::uuid::text, 'topic', {topic.Id}, 'model', now() FROM generate_series(1, {count}) AS n ORDER BY n
                """);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO entities (id, provider, user_id, type, name, name_key, created_at)
                SELECT md5(t || e), 'github', '1', t, 'A sample ' || t || ' number ' || e, 'a sample ' || t || ' number ' || e, now()
                FROM unnest(ARRAY['book', 'skill', 'project', 'person', 'organisation', 'concept']) AS t, generate_series(0, 299) AS e
                """);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO links (provider, user_id, kind, from_type, from_id, to_type, to_id, origin, created_at)
                SELECT 'github', '1', 'item-entity', 'item', l.from_id, 'entity', md5(t || (l.id % 300)), 'model', now()
                FROM links l, unnest(ARRAY['book', 'skill', 'project', 'person', 'organisation', 'concept']) AS t WHERE l.kind = 'item-topic'
                """);
            await db.Database.ExecuteSqlRawAsync("ANALYZE");
        }

        var topics = new TopicEndpoints(knowledge, AllowList.Parse("github:1"), NullLogger<TopicEndpoints>.Instance);
        var caller = new CallerIdentity(owner.Provider, owner.UserId, null);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await topics.GetAsync(caller, topic.Id, name => name == "limit" ? ["50"] : [], CancellationToken.None);
        var size = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result.Body, SquirrelJson.Options).Length;
        var took = clock.ElapsedMilliseconds;
        clock.Restart();
        var whole = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes((await topics.GetAsync(caller, topic.Id, CancellationToken.None)).Body, SquirrelJson.Options).Length;

        output.WriteLine($"{count} items: first part {size} bytes in {took} ms; whole topic {whole} bytes in {clock.ElapsedMilliseconds} ms");
        Assert.Equal(count, ((TopicPartDetail)result.Body!).ItemCount);
        Assert.InRange(size, 1, 100_000);
    }

    /// <summary>#1266: the question for neighbours reads the index of each end, not the whole table.</summary>
    [Fact]
    public async Task The_question_for_neighbours_uses_both_indexes_of_20000_links()
    {
        await database.TruncateAsync();
        await using (var owned = await database.Owner.CreateDbContextAsync())
        {
            await owned.Database.ExecuteSqlRawAsync("""
                INSERT INTO links (provider, user_id, kind, from_type, from_id, to_type, to_id, origin, created_at)
                SELECT 'github', '1', 'item-entity', 'item', 'i' || n, 'entity', 'e' || (n % 5000), 'model', now() FROM generate_series(1, 20000) AS n;
                """);
            await owned.Database.ExecuteSqlRawAsync("ANALYZE links");
        }

        var statements = new StatementRecorder();
        var store = new PostgresKnowledgeStore(database.ContextsWith(statements));
        var owner = new KnowledgeOwner("github", "1");
        foreach (var length in new[] { 1, 1000 })
        {
            statements.Clear();
            var found = await store.NeighboursOfAsync(owner, KnowledgeModel.Item, [.. Enumerable.Range(1, length).Select(n => "i" + n)], CancellationToken.None);
            var plan = await PlansAsync(statements);

            output.WriteLine($"{length} ids:\n{plan}");
            Assert.Equal(length, found.Values.Sum(v => v.Count));
            Assert.Contains("ix_links_provider_user_id_from_type_from_id", plan);
            Assert.Contains("ix_links_provider_user_id_to_type_to_id", plan);
            Assert.DoesNotContain("Seq Scan on links", plan);
        }
    }

    private async Task<string> PlansAsync(StatementRecorder statements)
    {
        await using var db = await database.Contexts.CreateDbContextAsync();
        await db.Database.OpenConnectionAsync(CancellationToken.None);
        var lines = new List<string>();
        foreach (var (sql, parameters) in statements.Take())
        {
            await using var explain = new NpgsqlCommand("EXPLAIN " + sql, (NpgsqlConnection)db.Database.GetDbConnection());
            explain.Parameters.AddRange(parameters);
            await using var reader = await explain.ExecuteReaderAsync(CancellationToken.None);
            while (await reader.ReadAsync(CancellationToken.None))
            {
                lines.Add(reader.GetString(0));
            }
        }

        return string.Join('\n', lines);
    }

    private sealed class QuestionCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// #570: the owner backfill and the move of another owner's rows work with the rights of an installed worker, which has no TEMP right
    /// on the database. These are the two calls of the owner-backfill job.
    /// </summary>
    [Fact]
    public async Task The_owner_backfill_and_the_move_work_without_the_temp_right()
    {
        var (items, knowledge) = await EmptyStoresAsync();
        await using var db = await database.Contexts.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, owner_provider, owner_user_id)
            VALUES ('old', 2, 'https://example.com/old', 'web', 'summarised', now(), now(), 'pwa/1', NULL, NULL),
                   ('theirs', 2, 'https://example.com/theirs', 'web', 'summarised', now(), now(), 'pwa/1', 'github', '2')
            """);
        var ct = CancellationToken.None;
        var me = new KnowledgeOwner("github", "1");
        var them = new KnowledgeOwner("github", "2");
        var topic = (await knowledge.CreateTopicAsync(me, "bees", "topic", "proposed", null, null, ct))!;
        await knowledge.AddLinkAsync(me, new KnowledgeLink("item-topic", "theirs", topic.Id, "model", "theirs"), ct);
        await knowledge.AddClaimAsync(me, "theirs", "their claim", null, null, ct);

        Assert.Equal(1, await items.AssignMissingOwnerAsync(new ItemOwner("github", "1"), 500, ct));
        await knowledge.MoveToItemOwnersAsync(ct);

        Assert.Equal("bees", Assert.Single(await knowledge.ListTopicsAsync(them, null, ct)).Topic.Name);
        Assert.Empty(await knowledge.ListTopicsAsync(me, null, ct));
        Assert.Equal("their claim", Assert.Single(await knowledge.ListClaimsAsync(them, "theirs", ct)).Text);
        Assert.False(await db.Database.SqlQuery<bool>($"SELECT has_database_privilege(current_database(), 'TEMP') AS \"Value\"").SingleAsync());
    }
}

[Trait("Backend", "Postgres")]
public class PostgresRecallStoreTests(PostgresDatabase database) : RecallStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<RecallStores> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return new RecallStores(
            new PostgresCaptureStore(database.Contexts),
            new PostgresContentStore(database.Contexts),
            new PostgresKnowledgeStore(database.Contexts),
            new PostgresRecallStore(database.Contexts));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresOverviewStoreTests(PostgresDatabase database) : OverviewStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<OverviewStores> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return new OverviewStores(new PostgresCaptureStore(database.Contexts), new PostgresKnowledgeStore(database.Contexts), new PostgresOverviewStore(database.Contexts));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresReadingQueueStoreTests(PostgresDatabase database) : ReadingQueueStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<QueueStores> EmptyStoresAsync(TimeProvider time)
    {
        await database.TruncateAsync();
        return new QueueStores(
            new PostgresCaptureStore(database.Contexts),
            new PostgresKnowledgeStore(database.Contexts),
            new PostgresReadingQueueStore(database.Contexts, time));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresAskStoreTests(PostgresDatabase database) : AskStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<IAskStore> EmptyStoreAsync(TimeProvider time)
    {
        await database.TruncateAsync();
        return new PostgresAskStore(database.Contexts, time);
    }
}

[Trait("Backend", "Postgres")]
public class PostgresResearchStoreTests(PostgresDatabase database) : ResearchStoreContract, IClassFixture<PostgresDatabase>
{
    private static readonly KnowledgeOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    protected override async Task<(IKnowledgeStore Knowledge, IResearchStore Research)> EmptyStoresAsync(TimeProvider time)
    {
        await database.TruncateAsync();
        return (new PostgresKnowledgeStore(database.Contexts), new PostgresResearchStore(database.Contexts, time));
    }

    private async Task<(IResearchStore Store, string TopicId)> TopicAsync()
    {
        var (knowledge, store) = await EmptyStoresAsync(TimeProvider.System);
        return (store, (await knowledge.CreateTopicAsync(Me, "rust", "topic", "active", null, null, Ct))!.Id);
    }

    [Fact]
    public async Task Two_starts_at_the_same_time_on_one_topic_give_one_research()
    {
        var (store, topic) = await TopicAsync();

        var started = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => store.StartAsync(Me, topic, "Why?", false, Ct))));

        Assert.Single(started, r => r is not null);
        Assert.Single(await store.ListAsync(Me, Ct));
    }

    /// <summary>The other start is not committed when this one reads, so only the unique index can refuse the second row.</summary>
    [Fact]
    public async Task A_start_that_loses_at_the_unique_index_gives_null()
    {
        var (store, topic) = await TopicAsync();
        await using var other = await database.Contexts.CreateDbContextAsync();
        await using var transaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlAsync($"""
            INSERT INTO researches (id, owner_provider, owner_user_id, topic_id, question, status, stopped, citations, run_queued, run_again, created_at)
            VALUES ('first', 'github', '1', {topic}, 'Why?', 'pending', false, '[]', false, false, now())
            """);

        var second = Task.Run(() => store.StartAsync(Me, topic, "And?", false, Ct));
        await AssertBlockedAsync(second);
        await transaction.CommitAsync();

        Assert.Null(await second.WaitAsync(TestWait.Hang));
        Assert.Equal("first", Assert.Single(await store.ListAsync(Me, Ct)).Id);
    }

    [Fact]
    public async Task A_finish_and_a_request_at_the_same_time_lose_no_request()
    {
        var (store, topic) = await TopicAsync();
        var id = (await store.StartAsync(Me, topic, "Why?", false, Ct))!.Id;
        Assert.True(await store.RequestRunAsync(id, Ct));
        var run = (await store.BeginRunAsync(id, Ct))!.Value;
        await using var other = await database.Contexts.CreateDbContextAsync();
        await using var transaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlAsync($"SELECT id FROM researches WHERE id = {id} FOR UPDATE");

        var finish = Task.Run(() => store.FinishRunAsync(id, run, new ResearchResult(null, [], [], [], []), Ct));
        var request = Task.Run(() => store.RequestRunAsync(id, Ct));
        await AssertBlockedAsync(finish);
        await AssertBlockedAsync(request);
        await transaction.CommitAsync();
        var jobs = await Task.WhenAll(finish, request).WaitAsync(TestWait.Hang);

        Assert.Single(jobs, queue => queue);
        Assert.Equal([id], await store.ListQueuedRunsAsync(Ct));
    }

    [Fact]
    public async Task Research_goes_with_its_topic_and_its_rows_with_the_research()
    {
        var (store, topic) = await TopicAsync();
        var id = (await store.StartAsync(Me, topic, "Why?", false, Ct))!.Id;
        Assert.True(await store.RequestRunAsync(id, Ct));
        var run = (await store.BeginRunAsync(id, Ct))!.Value;
        await store.FinishRunAsync(id, run, new ResearchResult("A [1].", ["a"], [new("f", ["a"], FindingKind.OneSource)], ["q?"], []), Ct);
        await store.AddMessageAsync(Me, id, "And?", Ct);
        await using var db = await database.Contexts.CreateDbContextAsync();

        await db.Topics.Where(t => t.Id == topic).ExecuteDeleteAsync();

        Assert.Equal((0, 0, 0, 0), (await db.Researches.CountAsync(), await db.ResearchFindings.CountAsync(),
            await db.ResearchQuestions.CountAsync(), await db.ResearchMessages.CountAsync()));
    }

    [Fact]
    public async Task Two_looks_of_one_user_at_the_same_time_stay_within_the_limit()
    {
        var (knowledge, store) = await EmptyStoresAsync(TimeProvider.System);
        var looks = new List<(string Research, string Question)>();
        foreach (var name in new[] { "rust", "go" })
        {
            var topic = (await knowledge.CreateTopicAsync(Me, name, "topic", "active", null, null, Ct))!;
            var research = (await store.StartAsync(Me, topic.Id, "Why?", true, Ct))!;
            looks.Add((research.Id, (await store.AddQuestionAsync(Me, research.Id, "q?", Ct))!.Id));
        }

        await using var other = await database.Contexts.CreateDbContextAsync();
        await using var transaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('research-look/github/1', 0))");
        var begun = looks.Select(l => Task.Run(() => store.BeginLookAsync(Me, l.Research, l.Question, 1, Ct))).ToList();
        await AssertBlockedAsync(Task.WhenAny(begun));
        await transaction.CommitAsync();

        var results = await Task.WhenAll(begun).WaitAsync(TestWait.Hang);
        Assert.Equal([LookStart.Started, LookStart.LimitReached], results.Order());
    }

    private static async Task AssertBlockedAsync(Task task) =>
        Assert.NotSame(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(500))));
}

[Trait("Backend", "Postgres")]
public class PostgresHeartbeatStoreTests(PostgresDatabase database) : HeartbeatStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<IHeartbeatStore> EmptyStoreAsync()
    {
        await database.TruncateAsync();
        return new PostgresHeartbeatStore(database.Contexts);
    }
}

[Trait("Backend", "Postgres")]
public class PostgresContentStoreTests(PostgresDatabase database) : ContentStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(ICaptureStore Items, IContentStore Contents)> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return (new PostgresCaptureStore(database.Contexts), new PostgresContentStore(database.Contexts));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresProcessingQueueTests(PostgresDatabase database) : ProcessingQueueContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<IProcessingQueue> EmptyQueueAsync()
    {
        await database.TruncateAsync();
        return new PostgresProcessingQueue(database.Contexts);
    }

    protected override async Task<IReadOnlyList<ProcessingMessage>> PoisonMessagesAsync()
    {
        await using var db = await database.Contexts.CreateDbContextAsync();
        return await db.QueueJobs.Where(j => j.PoisonedAt != null).OrderBy(j => j.Id).Select(j => new ProcessingMessage(j.ItemId, j.Reason, j.FromStep, j.Kind, j.Lane)).ToListAsync();
    }
}

[Trait("Backend", "Postgres")]
public class PostgresJobQueriesTests(PostgresDatabase database) : JobQueriesContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(IProcessingQueue Queue, IJobQueries Jobs)> EmptyAsync()
    {
        await database.TruncateAsync();
        var queue = new PostgresProcessingQueue(database.Contexts);
        return (queue, queue);
    }
}

[Trait("Backend", "Postgres")]
public class PostgresSchemaTests(ITestOutputHelper output)
{
    [Fact]
    public async Task All_migrations_apply_to_an_empty_database_and_match_the_model()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();

        await db.Database.MigrateAsync();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges(), "The model has changes without a migration. Run: dotnet ef migrations add <Name> --project src/Squirrel.Adapters");
    }

    /// <summary>The expand release of D51 copies the jsonb step results into the history, in their stored order (CLAUDE.md: copy data in the expand release).</summary>
    [Fact]
    public async Task The_step_history_migration_copies_the_stored_step_results()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261129144543_QueueLanes");
        var steps = """
            [{"step":"fetch","handler":"GenericHttpFetch","version":"1","status":"done","startedAt":"2026-11-29T10:00:00.000Z","finishedAt":"2026-11-29T10:00:01.000Z","result":{"statusCode":200},"error":null},
             {"step":"extract","handler":"Readability","version":"1","status":"failed","startedAt":null,"finishedAt":null,"result":null,"error":"boom"}]
            """;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, steps)
            VALUES ('a', 2, 'https://example.com/a', 'web', 'summarised', now(), now(), 'pwa/1', {steps}::jsonb),
                   ('b', 2, 'https://example.com/b', 'web', 'captured', now(), now(), 'pwa/1', '[]')
            """);

        await db.Database.MigrateAsync();

        var history = await new PostgresStepStore(TestServers.Contexts(db.Database.GetConnectionString()!)).ListAsync("a", CancellationToken.None);
        Assert.Equal(
            [("fetch", "GenericHttpFetch", "done", "2026-11-29T10:00:00.000Z", "{\"statusCode\":200}", (string?)null), ("extract", "Readability", "failed", null, null, "boom")],
            history.Select(s => (s.Step, s.Handler, s.Status, s.StartedAt, s.Result is { } r ? System.Text.Json.JsonSerializer.Serialize(r) : null, s.Error)));
        Assert.All(history, s => Assert.Equal((null, null), (s.RunId, s.ConfigHash)));
        Assert.Empty(await db.CaptureSteps.Where(s => s.ItemId == "b").ToListAsync());
    }

    /// <summary>The knowledge migration adds tables only (D80): the previous release writes and deletes items on the new schema, and the claims of a deleted item go with it.</summary>
    [Fact]
    public async Task The_knowledge_migration_adds_tables_only_and_the_previous_release_still_works()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261205124158_AccessTokens");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client)
            VALUES ('a', 2, 'https://example.com/a', 'web', 'captured', now(), now(), 'pwa/1')
            """);
        var before = await db.Database.SqlQuery<string>($"SELECT table_name || '.' || column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public' ORDER BY 1").ToListAsync();
        before.Remove("captures.steps"); // dropped by DropCapturesSteps, a later migration

        await db.Database.MigrateAsync();

        var after = await db.Database.SqlQuery<string>($"SELECT table_name || '.' || column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public' ORDER BY 1").ToListAsync();
        Assert.Empty(before.Except(after));
        var added = after.Except(before).ToList();
        added.Remove("captures.owner_provider"); // added by ItemOwner, a later migration
        added.Remove("captures.owner_user_id"); // added by ItemOwner, a later migration
        added.Remove("capture_contents.search"); // added by RecallSearch, a later migration
        added.Remove("captures.search"); // added by RecallSearch, a later migration
        added.Remove("claims.search"); // added by RecallSearch, a later migration
        added.Remove("entities.search"); // added by RecallSearch, a later migration
        added.Remove("entity_aliases.search"); // added by RecallSearch, a later migration
        added.Remove("topics.search"); // added by RecallSearch, a later migration
        added.Remove("worker_heartbeats.media_reason"); // added by HeartbeatMediaState, a later migration (nullable)
        added.Remove("worker_heartbeats.media_state"); // added by HeartbeatMediaState, a later migration (nullable)
        added.Remove("worker_heartbeats.claude_token_set"); // added by HeartbeatServerSettings, a later migration (nullable)
        added.Remove("worker_heartbeats.media_enabled_set"); // added by HeartbeatServerSettings, a later migration (nullable)
        added.Remove("worker_heartbeats.speech_endpoint_set"); // added by HeartbeatServerSettings, a later migration (nullable)
        added.Remove("worker_heartbeats.speech_key_set"); // added by HeartbeatServerSettings, a later migration (nullable)
        added.Remove("worker_heartbeats.backfill_left"); // added by HeartbeatBackfillLeft, a later migration (nullable)
        added.Remove("worker_heartbeats.backfill_wait"); // added by BackfillWait, a later migration (nullable)
        added.Remove("worker_heartbeats.backfill_wait_until"); // added by BackfillWait, a later migration (nullable)
        Assert.All(added, c => Assert.Contains(c.Split('.')[0], new[] { "topics", "entities", "entity_aliases", "claims", "links", "digest_runs", "reading_queue", "asks", "users", "instance_settings", "instance_settings_version", "setup_state", "researches", "research_findings", "research_questions", "research_messages", "research_suggestions", "research_looks", "learnings", "learning_sources", "learning_pairs", "item_extracts", "onedrive_connections", "vault_notes", "user_logins" }));
        var store = new PostgresKnowledgeStore(TestServers.Contexts(db.Database.GetConnectionString()!));
        await store.AddClaimAsync(new KnowledgeOwner("github", "1"), "a", "x", null, null, CancellationToken.None);
        // The previous release deletes an item with a plain DELETE.
        await db.Database.ExecuteSqlAsync($"DELETE FROM captures WHERE id = 'a'");
        Assert.Empty(await store.ListClaimsAsync(new KnowledgeOwner("github", "1"), "a", CancellationToken.None));
    }

    /// <summary>#23 step 4b: the drop removes the legacy column, and an insert without it still works.</summary>
    [Fact]
    public async Task The_drop_migration_removes_the_steps_column_and_keeps_the_items()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261212085934_DigestRuns");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client)
            VALUES ('a', 2, 'https://example.com/a', 'web', 'captured', now(), now(), 'pwa/1')
            """);

        await db.Database.MigrateAsync();

        var store = new PostgresCaptureStore(TestServers.Contexts(db.Database.GetConnectionString()!));
        Assert.Empty((await store.GetAsync("a", CancellationToken.None))!.Steps);
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'captures' AND column_name = 'steps'").SingleAsync());
    }

    /// <summary>#459 (expand release, CLAUDE.md): the ItemOwner migration adds two nullable columns and one index, and nothing else, so the queries of the previous release run on the new schema.</summary>
    [Fact]
    public void The_item_owner_migration_adds_nullable_columns_and_an_index_only()
    {
        var operations = UpOperationsOf("ItemOwner");

        Assert.All(operations, op => Assert.True(op is AddColumnOperation or CreateIndexOperation, $"The ItemOwner migration holds {op.GetType().Name}; it may add columns and an index only."));
        var columns = operations.OfType<AddColumnOperation>().ToList();
        Assert.Equal(["owner_provider", "owner_user_id"], columns.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.All(columns, c => Assert.True(c.IsNullable));
        var index = Assert.Single(operations.OfType<CreateIndexOperation>());
        Assert.Equal("captures", index.Table);
        Assert.Equal(["owner_provider", "owner_user_id", "captured_at"], index.Columns);
        Assert.Equal(new[] { false, false, true }, index.IsDescending);
    }

    [Fact]
    public void The_learnings_migration_adds_tables_and_indexes_only()
    {
        var operations = new Squirrel.Adapters.Postgres.Migrations.Learnings().UpOperations;

        Assert.All(operations, op => Assert.True(
            op is CreateTableOperation or CreateIndexOperation
                || op is SqlOperation sql && (sql.Sql.StartsWith("ALTER TABLE learnings ADD COLUMN search ", StringComparison.Ordinal)
                    || sql.Sql.StartsWith("CREATE INDEX ix_learnings_search ON learnings ", StringComparison.Ordinal)),
            $"The Learnings migration holds {op.GetType().Name}; it may add tables and indexes only."));
        Assert.Equal(["learning_pairs", "learning_sources", "learnings"], operations.OfType<CreateTableOperation>().Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_learning_pair_differs_migration_adds_one_nullable_column_only()
    {
        var column = Assert.IsType<AddColumnOperation>(Assert.Single(new Squirrel.Adapters.Postgres.Migrations.LearningPairDiffers().UpOperations));

        Assert.Equal(("learning_pairs", "differs", true), (column.Table, column.Name, column.IsNullable));
    }

    /// <summary>#469 (expand release, CLAUDE.md): the RecallSearch migration adds one generated search column per
    /// searchable table, the IMMUTABLE tags helper and six GIN indexes, and nothing else, so the queries of the
    /// previous release run on the new schema and the search columns hold the weighted vectors.</summary>
    [Fact]
    public async Task The_recall_search_migration_adds_columns_a_function_and_indexes_only()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261221093907_ItemOwner");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, title, note, tags)
            VALUES ('a', 2, 'https://example.com/a', 'web', 'captured', now(), now(), 'pwa/1', 'Distributed systems', 'Notes on Martin Kleppmann', ARRAY['wachtrij'])
            """);
        var before = await db.Database.SqlQuery<string>($"SELECT table_name || '.' || column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public' ORDER BY 1").ToListAsync();

        await migrator.MigrateAsync("20261221201420_RecallSearch");

        var after = await db.Database.SqlQuery<string>($"SELECT table_name || '.' || column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public' ORDER BY 1").ToListAsync();
        Assert.Empty(before.Except(after)); // no column of the previous release is dropped
        Assert.Equal(
            ["capture_contents.search", "captures.search", "claims.search", "entities.search", "entity_aliases.search", "topics.search"],
            after.Except(before).Order(StringComparer.Ordinal));

        // The previous release still reads and writes items on the new schema.
        var store = new PostgresCaptureStore(TestServers.Contexts(db.Database.GetConnectionString()!));
        Assert.Equal("Distributed systems", (await store.GetAsync("a", CancellationToken.None))!.Title);
        await store.CreateIfAbsentAsync(new CaptureItem("b", 2, "https://example.com/b", null, null, null, "web", "captured", "2026-12-22T00:00:00.000Z",
            "2026-12-22T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-12-22T00:00:00.000Z"), CancellationToken.None);

        // The tags helper is IMMUTABLE, the search column holds the weighted vector and every search column has a GIN index.
        Assert.Equal("i", await db.Database.SqlQuery<string>($"SELECT provolatile::text AS \"Value\" FROM pg_proc WHERE proname = 'recall_tags_to_tsvector'").SingleAsync());
        var search = await db.Database.SqlQuery<string>($"SELECT search::text AS \"Value\" FROM captures WHERE id = 'a'").SingleAsync();
        Assert.Contains("distributed", search);
        Assert.Contains("wachtrij", search);
        var indexes = await db.Database.SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexdef LIKE '%USING gin%' AND indexname LIKE 'ix_%search' ORDER BY 1").ToListAsync();
        Assert.Equal(6, indexes.Count);
        Assert.All(indexes, def => Assert.Contains("(search)", def));
    }

    /// <summary>#469 review: the text artifact is unbounded and to_tsvector fails on a vector over 1048575 bytes,
    /// so the RecallSearch migration indexes only the first 100 000 characters of the text. One large,
    /// high-cardinality document must not fail the migration on existing data, nor a later content write.</summary>
    [Fact]
    public async Task The_recall_search_migration_bounds_the_indexed_text_and_survives_a_large_document()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261221093907_ItemOwner");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, owner_provider, owner_user_id)
            VALUES ('big', 2, 'https://example.com/big', 'web', 'captured', now(), now(), 'pwa/1', 'test', 'a')
            """);
        // 300 000 distinct words: the vector over the whole text is over the 1048575-byte limit, and the
        // migration fails on the unbounded generated column.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO capture_contents (item_id, name, text, updated_at)
            SELECT 'big', 'text', string_agg('w' || g, ' '), now() FROM generate_series(1, 300000) g
            """);

        await db.Database.MigrateAsync();

        // The head of the text is indexed and searchable.
        var contexts = TestServers.Contexts(db.Database.GetConnectionString()!);
        var result = await new PostgresRecallStore(contexts).SearchAsync(
            new OwnerScope(new ItemOwner("test", "a"), IncludeUnowned: false), new RecallQuery("w1", 20), CancellationToken.None);
        Assert.Equal("big", Assert.Single(result.Items).Id);

        // The previous release still writes the content on the new schema.
        Assert.True(await new PostgresContentStore(contexts).SaveAsync("big", "text", "w1 replaced", CancellationToken.None));
    }

    /// <summary>#469: the item query uses the GIN index on captures.search: on a seeded table of 5 000 rows the plan
    /// of the item-fields query is a bitmap scan over the index, not a sequential scan of the table.</summary>
    [Fact]
    public async Task The_item_query_uses_a_gin_index_on_a_seeded_table()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, title, owner_provider, owner_user_id)
            SELECT 'bulk-' || g, 2, 'https://example.com/bulk/' || g, 'web', 'captured', now() - (g || ' minutes')::interval, now(), 'pwa/1', 'bulk row ' || g, 'test', 'a'
            FROM generate_series(1, 5000) g
            """);
        await db.Database.ExecuteSqlAsync($"ANALYZE captures");

        var store = new PostgresRecallStore(TestServers.Contexts(db.Database.GetConnectionString()!));
        var plan = string.Join("\n", await store.ExplainItemQueryAsync(new OwnerScope(new ItemOwner("test", "a"), IncludeUnowned: false), new RecallQuery("quantum", 20), CancellationToken.None));
        output.WriteLine(plan);

        Assert.True(plan.Contains("Bitmap Index Scan on ix_captures_search", StringComparison.Ordinal), plan);
        Assert.DoesNotContain("Seq Scan on captures", plan, StringComparison.Ordinal);
    }

    /// <summary>#478 (expand release, CLAUDE.md): the ReadingQueue migration adds one table with a cascading foreign key and one index, and nothing else.</summary>
    [Fact]
    public void The_reading_queue_migration_adds_a_table_with_a_cascading_foreign_key_and_an_index_only()
    {
        var operations = UpOperationsOf("ReadingQueue");

        Assert.Equal([typeof(CreateTableOperation), typeof(CreateIndexOperation)], operations.Select(op => op.GetType()));
        var table = (CreateTableOperation)operations[0];
        Assert.Equal("reading_queue", table.Name);
        var foreignKey = Assert.Single(table.ForeignKeys);
        Assert.Equal(("captures", ReferentialAction.Cascade), (foreignKey.PrincipalTable, foreignKey.OnDelete));
        Assert.Equal(["item_id"], foreignKey.Columns);
        var index = (CreateIndexOperation)operations[1];
        Assert.Equal("reading_queue", index.Table);
        Assert.Equal(["owner_provider", "owner_user_id", "done_at", "queued_at"], index.Columns);
        Assert.Equal(new[] { false, false, false, true }, index.IsDescending);
    }

    /// <summary>#489 (expand release, CLAUDE.md): the Asks migration adds one table without a foreign key and one index, and nothing else.</summary>
    [Fact]
    public void The_asks_migration_adds_a_table_and_an_index_only()
    {
        var operations = UpOperationsOf("Asks");

        Assert.Equal([typeof(CreateTableOperation), typeof(CreateIndexOperation)], operations.Select(op => op.GetType()));
        var table = (CreateTableOperation)operations[0];
        Assert.Equal("asks", table.Name);
        Assert.Empty(table.ForeignKeys);
        var index = (CreateIndexOperation)operations[1];
        Assert.Equal("asks", index.Table);
        Assert.Equal(["owner_provider", "owner_user_id", "created_at"], index.Columns);
        Assert.Equal(new[] { false, false, true }, index.IsDescending);
    }

    /// <summary>#811 (expand release, CLAUDE.md): the Research migration only adds tables and indexes, so the previous release works on the new schema.</summary>
    [Fact]
    public void The_research_migration_only_adds_tables_and_indexes()
    {
        var operations = UpOperationsOf("Research");

        Assert.All(operations, op => Assert.True(op is CreateTableOperation or CreateIndexOperation, $"The Research migration holds {op.GetType().Name}."));
        var tables = operations.OfType<CreateTableOperation>().ToList();
        Assert.Equal(["research_findings", "research_messages", "research_questions", "researches"], tables.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(operations.OfType<CreateIndexOperation>(), i => Assert.Contains(i.Table, tables.Select(t => t.Name)));
        Assert.All(tables.SelectMany(t => t.ForeignKeys), k => Assert.Equal(ReferentialAction.Cascade, k.OnDelete));
        var running = Assert.Single(operations.OfType<CreateIndexOperation>(), i => i.IsUnique);
        Assert.Equal(("researches", "topic_id", "NOT stopped"), (running.Table, Assert.Single(running.Columns), running.Filter));
    }

    /// <summary>#825 (expand release, CLAUDE.md): only new tables, and new columns that are nullable or have a default.</summary>
    [Fact]
    public void The_research_suggestions_migration_is_additive()
    {
        var operations = UpOperationsOf("ResearchSuggestions");

        Assert.All(operations, op => Assert.True(op is AddColumnOperation or CreateTableOperation or CreateIndexOperation, op.GetType().Name));
        Assert.All(operations.OfType<AddColumnOperation>(), c => Assert.True(c.IsNullable || c.DefaultValue is not null, c.Name));
        var tables = operations.OfType<CreateTableOperation>().Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["research_looks", "research_suggestions"], tables);
        Assert.All(operations.OfType<CreateIndexOperation>(), i => Assert.Contains(i.Table, tables));
    }

    [Fact]
    public async Task Research_from_before_the_web_switch_has_it_off_and_its_questions_are_open()
    {
        var connection = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connection).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261225092746_Research");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO topics (id, provider, user_id, name, name_key, kind, state, created_at, updated_at)
            VALUES ('t', 'github', '1', 'rust', 'rust', 'topic', 'active', now(), now())
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO researches (id, owner_provider, owner_user_id, topic_id, question, status, stopped, citations, run_queued, run_again, created_at)
            VALUES ('r', 'github', '1', 't', 'Why?', 'ready', false, '[]', false, false, now())
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO research_questions (id, research_id, text, origin, position, created_at)
            VALUES ('q', 'r', 'Cost?', 'model', 0, now())
            """);

        await db.Database.MigrateAsync();

        var store = new PostgresResearchStore(TestServers.Contexts(connection), TimeProvider.System);
        var owner = new KnowledgeOwner("github", "1");
        var research = (await store.GetAsync(owner, "r", default))!;
        Assert.Equal((false, (string?)null, 0), (research.Web, research.NextLookAt, research.Changes));
        Assert.Equal("open", Assert.Single((await store.ListQuestionsAsync(owner, "r", default))!).State);
        Assert.Empty(await store.DueForLookAsync(DateTimeOffset.MaxValue.AddDays(-1), 10, default));
    }

    /// <summary>Expand release (CLAUDE.md): the ItemExtracts migration only adds a table, so the previous release works on the new schema.</summary>
    [Fact]
    public void The_item_extracts_migration_only_adds_a_table()
    {
        var table = Assert.IsType<CreateTableOperation>(Assert.Single(UpOperationsOf("ItemExtracts")));

        Assert.Equal("item_extracts", table.Name);
        Assert.Equal(["item_id", "kind", "position"], table.PrimaryKey!.Columns);
        var key = Assert.Single(table.ForeignKeys);
        Assert.Equal(("captures", ReferentialAction.Cascade), (key.PrincipalTable, key.OnDelete));
    }

    [Fact]
    public async Task The_previous_release_deletes_an_item_with_extracts()
    {
        var connection = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connection).CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client)
            VALUES ('a', 2, 'https://example.com/a', 'web', 'captured', now(), now(), 'pwa/1')
            """);
        var store = new PostgresExtractStore(TestServers.Contexts(connection));
        Assert.True(await store.ReplaceAsync("a", "facts", [new ExtractEntry("x", null, null)], 1, CancellationToken.None));

        // A plain DELETE: the previous release does not know the table.
        await db.Database.ExecuteSqlAsync($"DELETE FROM captures WHERE id = 'a'");

        Assert.Empty(await store.ListAsync("a", CancellationToken.None));
    }

    /// <summary>#585 (expand release, CLAUDE.md): the Users migration adds one table without a foreign key, and nothing else, so the previous release works on the new schema.</summary>
    [Fact]
    public void The_users_migration_adds_the_users_table_only()
    {
        var table = Assert.IsType<CreateTableOperation>(Assert.Single(UpOperationsOf("Users")));

        Assert.Equal("users", table.Name);
        Assert.Empty(table.ForeignKeys);
        Assert.Equal(["provider", "user_id"], table.PrimaryKey!.Columns);
    }

    /// <summary>#597 (expand release, CLAUDE.md): the InstanceSettings migration only adds tables, so the previous release works on the new schema.</summary>
    [Fact]
    public void The_instance_settings_migration_only_adds_tables()
    {
        var tables = UpOperationsOf("InstanceSettings").Select(op => Assert.IsType<CreateTableOperation>(op)).ToList();

        Assert.Equal(["instance_settings", "instance_settings_version"], tables.Select(t => t.Name));
        Assert.All(tables, t => Assert.Empty(t.ForeignKeys));
        Assert.Equal(["name", "data", "last4", "updated_at"], tables[0].Columns.Select(c => c.Name));
    }

    /// <summary>#1015 (expand release, CLAUDE.md): the VaultStore migration only adds two tables and the index of the names.</summary>
    [Fact]
    public void The_vault_store_migration_only_adds_tables()
    {
        var operations = UpOperationsOf("VaultStore");

        Assert.All(operations, op => Assert.True(op is CreateTableOperation or CreateIndexOperation, $"The VaultStore migration holds {op.GetType().Name}."));
        var tables = operations.OfType<CreateTableOperation>().ToList();
        Assert.Equal(["onedrive_connections", "vault_notes"], tables.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tables, t => Assert.Empty(t.ForeignKeys));
    }

    /// <summary>#608 (expand release, CLAUDE.md): the SetupState migration only adds a table, so the previous release works on the new schema.</summary>
    [Fact]
    public void The_setup_state_migration_only_adds_a_table()
    {
        var table = Assert.IsType<CreateTableOperation>(Assert.Single(UpOperationsOf("SetupState")));

        Assert.Equal("setup_state", table.Name);
        Assert.Empty(table.ForeignKeys);
    }

    /// <summary>#560: the knowledge rows of another user's item move to that user's graph; both users keep their data.</summary>
    [Fact]
    public async Task The_knowledge_per_item_owner_migration_moves_rows_to_the_item_owner()
    {
        var connection = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connection).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261222172734_Asks");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, owner_provider, owner_user_id)
            SELECT v.id, 2, 'https://example.com/' || v.id, 'web', 'summarised', now(), now(), 'pwa/1', v.p, v.u
            FROM (VALUES ('mine', 'github', '1'), ('theirs', 'github', '2'), ('unowned', NULL, NULL)) AS v(id, p, u)
            """);
        var ct = CancellationToken.None;
        var store = new PostgresKnowledgeStore(TestServers.Contexts(connection));
        var me = new KnowledgeOwner("github", "1");
        var them = new KnowledgeOwner("github", "2");

        // The state the old release wrote: every item in the graph of the first user.
        var shared = (await store.CreateTopicAsync(me, "rust", "topic", "active", null, null, ct))!;
        var onlyTheirs = (await store.CreateTopicAsync(me, "bees", "topic", "proposed", null, null, ct))!;
        var both = await store.UpsertEntityAsync(me, "person", "Both", [], ct);
        var theirEntity = await store.UpsertEntityAsync(me, "person", "Theirs Only", ["T. Only"], ct);
        foreach (var (item, topic) in new[] { ("mine", shared), ("unowned", shared), ("theirs", shared), ("theirs", onlyTheirs) })
        {
            await store.AddLinkAsync(me, new KnowledgeLink("item-topic", item, topic.Id, "model", item), ct);
        }

        foreach (var (item, entity) in new[] { ("mine", both), ("theirs", both), ("theirs", theirEntity) })
        {
            await store.AddLinkAsync(me, new KnowledgeLink("item-entity", item, entity.Id, "model", item), ct);
        }

        await store.AddClaimAsync(me, "mine", "my claim", null, both.Id, ct);
        await store.AddClaimAsync(me, "theirs", "their claim", null, theirEntity.Id, ct);
        await store.SetDigestAsync(me, shared.Id, "holds text of all items", "theirs", 3, ct);
        var (stuck, _) = await store.RequestDigestRunAsync(them, ct);

        await db.Database.MigrateAsync();

        var mine = Assert.Single(await store.ListTopicsAsync(me, null, ct));
        Assert.Equal((shared.Id, 2, "active", null, null), (mine.Topic.Id, mine.ItemCount, mine.Topic.State, mine.Topic.Digest, mine.Topic.DigestLastItemId));
        Assert.Equal(["mine", "unowned"], (await store.ListItemsAfterAsync(me, shared.Id, null, ct)).Select(i => i.Id));
        var theirTopics = await store.ListTopicsAsync(them, null, ct);
        Assert.Equal([("bees", "proposed", 1), ("rust", "proposed", 1)], theirTopics.Select(t => (t.Topic.Name, t.Topic.State, t.ItemCount)));

        Assert.Equal("my claim", Assert.Single(await store.ListClaimsAsync(me, "mine", ct)).Text);
        Assert.Empty(await store.ListClaimsAsync(me, "theirs", ct));
        var claim = Assert.Single(await store.ListClaimsAsync(them, "theirs", ct));
        var moved = (await store.GetEntityAsync(them, claim.SubjectEntityId!, ct))!;
        Assert.Equal(("Theirs Only", "T. Only"), (moved.Name, Assert.Single(moved.Aliases)));
        Assert.Null(await store.GetEntityAsync(me, theirEntity.Id, ct));
        Assert.NotNull(await store.GetEntityAsync(me, both.Id, ct));
        Assert.Equal(2, (await store.NeighboursAsync(them, KnowledgeModel.Item, "theirs", 1, ct)).Count(n => n.Type == KnowledgeModel.Entity));
        Assert.Equal(DigestRunStatus.Failed, (await store.GetDigestRunAsync(them, stuck.Id, ct))!.Status);
    }

    /// <summary>#567: an open digest run without a live job ends, also for a user with topics; a run with a job stays open.</summary>
    [Fact]
    public async Task The_merge_chain_migration_ends_open_digest_runs_without_a_job()
    {
        var connection = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connection).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261223093353_KnowledgePerItemOwner");
        var ct = CancellationToken.None;
        var store = new PostgresKnowledgeStore(TestServers.Contexts(connection));
        var queue = new PostgresProcessingQueue(TestServers.Contexts(connection));
        var stuck = new KnowledgeOwner("github", "1");
        var live = new KnowledgeOwner("github", "2");
        var poisoned = new KnowledgeOwner("github", "3");
        var runs = new Dictionary<KnowledgeOwner, string>();
        foreach (var owner in new[] { stuck, live, poisoned })
        {
            await store.CreateTopicAsync(owner, "rust", "topic", "active", null, null, ct);
            runs[owner] = (await store.RequestDigestRunAsync(owner, ct)).Run.Id;
        }

        await queue.EnqueueAsync(new ProcessingMessage(runs[poisoned], ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest, Lane: QueueLanes.Knowledge), ct);
        Assert.True(await queue.PoisonAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, ct))!, ct));
        await queue.EnqueueAsync(new ProcessingMessage(runs[live], ProcessingReason.Reprocess, Kind: JobKinds.TopicDigest, Lane: QueueLanes.Knowledge), ct);

        await db.Database.MigrateAsync();

        Assert.Equal(DigestRunStatus.Failed, (await store.GetDigestRunAsync(stuck, runs[stuck], ct))!.Status);
        Assert.Equal(DigestRunStatus.Failed, (await store.GetDigestRunAsync(poisoned, runs[poisoned], ct))!.Status);
        Assert.Equal(DigestRunStatus.Requested, (await store.GetDigestRunAsync(live, runs[live], ct))!.Status);
        Assert.True((await store.RequestDigestRunAsync(stuck, ct)).Created);
        Assert.False((await store.RequestDigestRunAsync(live, ct)).Created);
    }

    /// <summary>#567: the first move followed one step of a merge chain; the new migration repoints those rows to the last entity.</summary>
    [Fact]
    public async Task The_merge_chain_migration_repoints_rows_that_name_a_merged_entity()
    {
        var connection = await TestServers.NewPostgresDatabaseAsync();
        await using var db = await TestServers.Contexts(connection).CreateDbContextAsync();
        var migrator = db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync("20261223093353_KnowledgePerItemOwner");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, owner_provider, owner_user_id)
            VALUES ('theirs', 2, 'https://example.com/theirs', 'web', 'summarised', now(), now(), 'pwa/1', 'github', '2')
            """);
        var ct = CancellationToken.None;
        var store = new PostgresKnowledgeStore(TestServers.Contexts(connection));
        var me = new KnowledgeOwner("github", "1");
        var them = new KnowledgeOwner("github", "2");
        var a = await store.UpsertEntityAsync(them, "person", "A", [], ct);
        var b = await store.UpsertEntityAsync(them, "person", "B", [], ct);
        var c = await store.UpsertEntityAsync(them, "person", "C", [], ct);
        Assert.True(await store.MergeEntityAsync(them, a.Id, b.Id, ct));
        Assert.True(await store.MergeEntityAsync(them, b.Id, c.Id, ct));
        var mine = await store.UpsertEntityAsync(me, "person", "A", [], ct);
        await store.AddLinkAsync(me, new KnowledgeLink("item-entity", "theirs", mine.Id, "model", "theirs"), ct);
        await store.AddClaimAsync(me, "theirs", "their claim", null, mine.Id, ct);
        await store.MoveToItemOwnersAsync(ct); // the first version of the function: the rows end on B

        await db.Database.MigrateAsync();

        var ends = await db.Database.SqlQuery<string>($"SELECT to_id AS \"Value\" FROM links UNION ALL SELECT subject_entity_id FROM claims").ToListAsync(ct);
        Assert.Equal([c.Id, c.Id], ends);
    }

    /// <summary>Runs the Up() of one migration and reads the operations it builds, so a test can assert what the migration does.</summary>
    private static IReadOnlyList<MigrationOperation> UpOperationsOf(string migrationName)
    {
        var type = typeof(SquirrelDbContext).Assembly.GetTypes().Single(t => t.Name == migrationName);
        var migration = (Migration)Activator.CreateInstance(type, nonPublic: true)!;
        var builder = new MigrationBuilder("Npgsql");
        type.GetMethod("Up", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(migration, [builder]);
        return builder.Operations;
    }

    [Fact]
    public async Task Data_protection_keys_persist_in_the_database()
    {
        var connectionString = await TestServers.NewPostgresDatabaseAsync();
        await using (var db = await TestServers.Contexts(connectionString).CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        string Protect(string text) => Provider().CreateProtector("test").Protect(text);
        string Unprotect(string text) => Provider().CreateProtector("test").Unprotect(text);
        IDataProtectionProvider Provider()
        {
            var services = new ServiceCollection();
            services.AddDbContext<SquirrelDbContext>(options => SquirrelDbContext.Configure(options, connectionString));
            services.AddDataProtection().SetApplicationName("squirrel").PersistKeysToDbContext<SquirrelDbContext>();
            return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
        }

        // A second provider has no keys in memory, so it can only read the first one's keys from the table.
        Assert.Equal("secret", Unprotect(Protect("secret")));
        await using var check = await TestServers.Contexts(connectionString).CreateDbContextAsync();
        Assert.Single(await check.DataProtectionKeys.ToListAsync());
    }
}

[Trait("Backend", "Postgres")]
public class PostgresAccessTokenStoreTests(PostgresDatabase database) : AccessTokenStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<IAccessTokenStore> EmptyStoreAsync()
    {
        await database.TruncateAsync();
        return new PostgresAccessTokenStore(database.Contexts);
    }
}

[Trait("Backend", "Postgres")]
public class PostgresUserStoreTests(PostgresDatabase database) : UserStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<IUserStore> EmptyStoreAsync()
    {
        await database.TruncateAsync();
        return new PostgresUserStore(database.Contexts);
    }

    [Fact]
    public async Task Role_and_status_are_stored_as_lower_case_text()
    {
        var store = await EmptyStoreAsync();
        await store.AddAsync(new AppUser("github", "1", null, null, UserRole.Admin, UserStatus.Requested, DateTimeOffset.UnixEpoch), CancellationToken.None);

        await using var db = await database.Contexts.CreateDbContextAsync();
        Assert.Equal("admin requested", await db.Database.SqlQuery<string>($"SELECT role || ' ' || status AS \"Value\" FROM users").SingleAsync());
    }

    [Fact]
    public async Task Two_seeds_at_the_same_moment_fill_the_store_once()
    {
        // Repeated, because one run can miss a race.
        for (var run = 0; run < 25; run++)
        {
            var store = await EmptyStoreAsync();
            using var start = new Barrier(2);
            Task<int> Seed(string id) => Task.Run(async () =>
            {
                start.SignalAndWait();
                return await store.SeedAsync([new AppUser("github", id, null, null, UserRole.Admin, UserStatus.Active, DateTimeOffset.UnixEpoch)], CancellationToken.None);
            });

            var stored = await Task.WhenAll(Seed("1"), Seed("2"));

            Assert.Equal(1, stored.Sum());
            Assert.Single(await store.ListAsync(CancellationToken.None));
        }
    }
}

[Trait("Backend", "Postgres")]
public class PostgresUserLoginsTests(PostgresDatabase database) : UserLoginsContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(IUserStore Users, IUserLogins Logins)> EmptyStoresAsync(TimeProvider time)
    {
        await database.TruncateAsync();
        return (new PostgresUserStore(database.Contexts), new PostgresUserLogins(database.Contexts, time));
    }

    /// <summary>A release before the logins deletes the user row only.</summary>
    [Fact]
    public async Task The_logins_of_a_user_that_a_previous_release_deleted_are_deleted_when_they_are_read()
    {
        var (users, logins) = await EmptyStoresAsync(TimeProvider.System);
        var owner = new ItemOwner("github", "1");
        await users.AddAsync(new AppUser("github", "1", null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
        await logins.AddAsync(new UserLogin("aad", "a", owner, null, DateTimeOffset.UnixEpoch, false), default);
        await using var db = await database.Contexts.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM users");

        Assert.Null(await logins.FindAsync("aad", "a", new HashSet<string> { "aad" }, default));
        Assert.Empty(await db.UserLogins.ToListAsync());
    }

    [Fact]
    public async Task A_delete_of_a_user_waits_for_a_change_of_the_logins()
    {
        var (users, _) = await EmptyStoresAsync(TimeProvider.System);
        await users.AddAsync(new AppUser("github", "1", null, null, UserRole.User, UserStatus.Active, DateTimeOffset.UnixEpoch), default);
        await using var db = await database.Contexts.CreateDbContextAsync();
        Task<UserChange> delete;
        await using (var change = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('squirrel.users'))");
            delete = Task.Run(() => users.DeleteAsync("github", "1", default));
            Assert.NotSame(delete, await Task.WhenAny(delete, Task.Delay(TimeSpan.FromMilliseconds(500))));
            await change.CommitAsync();
        }

        Assert.Equal(UserChange.Done, await delete);
    }

    [Fact]
    public async Task The_migration_gives_each_user_a_login_row_with_its_key()
    {
        await using var db = await TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()).CreateDbContextAsync();
        await db.GetService<IMigrator>().MigrateAsync("20261228142703_VaultStore");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO users (provider, user_id, login, name, role, status, created_at)
            VALUES ('github', '1', 'octocat', 'The Octocat', 'admin', 'active', '2026-12-01T10:00:00Z'),
                ('aad', 't:o', NULL, NULL, 'user', 'blocked', '2026-12-02T10:00:00Z')
            """);

        await db.Database.MigrateAsync();

        var rows = await db.UserLogins.AsNoTracking().OrderBy(l => l.AddedAt).ToListAsync();
        Assert.Equal(
            [
                new UserLoginRow("github", "1", "github", "1", "octocat", new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), null, null),
                new UserLoginRow("aad", "t:o", "aad", "t:o", null, new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero), null, null),
            ],
            rows);
    }

    /// <summary>CLAUDE.md, expand/contract: the previous release does not know the table, so the migration may only add it.</summary>
    [Fact]
    public void The_user_logins_migration_adds_a_table_its_index_and_its_rows_only()
    {
        var operations = new Squirrel.Adapters.Postgres.Migrations.UserLogins().UpOperations;

        Assert.Equal("user_logins", Assert.Single(operations.OfType<CreateTableOperation>()).Name);
        Assert.All(operations, op => Assert.True(
            op is CreateTableOperation
                || op is CreateIndexOperation { Table: "user_logins" }
                || op is SqlOperation sql && sql.Sql.StartsWith("INSERT INTO user_logins ", StringComparison.Ordinal),
            $"The UserLogins migration holds {op.GetType().Name}; it may add the table only."));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresVaultStoreTests(PostgresDatabase database) : VaultStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<IVaultStore> EmptyStoreAsync(Func<CancellationToken, Task<SettingsCipher?>> cipher)
    {
        await database.TruncateAsync();
        return new PostgresVaultStore(database.Contexts, cipher);
    }
}

[Trait("Backend", "Postgres")]
public class PostgresSettingsStoreTests(PostgresDatabase database) : SettingsStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<ISettingsStore> EmptyStoreAsync()
    {
        await database.TruncateAsync();
        return new PostgresSettingsStore(database.Contexts);
    }

    /// <summary>D119: the table holds only what the cipher gives, so a backup of the database holds no readable secret.</summary>
    [Fact]
    public async Task A_stored_secret_does_not_appear_in_the_raw_table_data()
    {
        const string secret = "sk-ant-test-0123456789-not-a-real-token";
        var cipher = new SettingsCipher(new byte[32]);
        var store = await EmptyStoreAsync();
        await store.WriteAsync(new Dictionary<string, StoredSetting?>
        {
            ["claude.token"] = new("claude.token", cipher.Protect("claude.token", secret), secret[^4..], DateTimeOffset.UnixEpoch),
        }, CancellationToken.None);

        await using var db = await database.Contexts.CreateDbContextAsync();
        // The escape form shows printable bytes as they are, so a value stored as plain text would be visible.
        var raw = await db.Database.SqlQuery<string>(
            $"SELECT concat_ws('|', name, encode(data, 'escape'), last4, updated_at) AS \"Value\" FROM instance_settings").SingleAsync();

        Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-", raw, StringComparison.Ordinal);
        var stored = Assert.Single((await store.ReadAsync(CancellationToken.None)).Settings);
        Assert.Equal(secret, cipher.TryUnprotect(stored.Name, stored.Data));
    }
}

internal sealed class StatementRecorder : DbCommandInterceptor
{
    private readonly Dictionary<string, NpgsqlParameter[]> statements = new(StringComparer.Ordinal);

    public void Clear() => statements.Clear();

    public IReadOnlyList<(string Sql, NpgsqlParameter[] Parameters)> Take() => statements.Select(s => (s.Key, s.Value)).ToList();

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        statements[command.CommandText] = command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray();
        return ValueTask.FromResult(result);
    }
}
