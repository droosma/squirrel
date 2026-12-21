using System.Reflection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>A new database with all migrations applied, for one test class. Each test empties the tables first.</summary>
public sealed class PostgresDatabase : IAsyncLifetime
{
    public IDbContextFactory<SquirrelDbContext> Contexts { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Contexts = TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync());
        await using var db = await Contexts.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public async Task TruncateAsync()
    {
        await using var db = await Contexts.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE captures, queue_jobs, capture_contents, capture_steps, worker_heartbeats, access_tokens, topics, entities, entity_aliases, claims, links");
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
public class PostgresStepStoreTests(PostgresDatabase database) : StepStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(ICaptureStore Items, IStepStore Steps)> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return (new PostgresCaptureStore(database.Contexts), new PostgresStepStore(database.Contexts));
    }
}

[Trait("Backend", "Postgres")]
public class PostgresKnowledgeStoreTests(PostgresDatabase database) : KnowledgeStoreContract, IClassFixture<PostgresDatabase>
{
    protected override async Task<(ICaptureStore Items, IKnowledgeStore Knowledge)> EmptyStoresAsync()
    {
        await database.TruncateAsync();
        return (new PostgresCaptureStore(database.Contexts), new PostgresKnowledgeStore(database.Contexts));
    }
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
public class PostgresSchemaTests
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
        Assert.All(added, c => Assert.Contains(c.Split('.')[0], new[] { "topics", "entities", "entity_aliases", "claims", "links", "digest_runs" }));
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
