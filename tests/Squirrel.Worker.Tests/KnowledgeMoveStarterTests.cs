using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>#567: the move of the knowledge rows to their item owners at worker start.</summary>
[Trait("Backend", "Postgres")]
public class KnowledgeMoveStarterTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task A_row_in_the_wrong_graph_moves_at_the_next_start_and_a_second_start_changes_nothing()
    {
        var connection = await TestServers.NewPostgresDatabaseAsync();
        var contexts = TestServers.Contexts(connection);
        await using var db = await contexts.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        var items = new PostgresCaptureStore(contexts);
        var knowledge = new PostgresKnowledgeStore(contexts);
        var me = new KnowledgeOwner("github", "1");
        var them = new KnowledgeOwner("github", "2");
        await items.CreateIfAbsentAsync(Items.New("theirs") with { Owner = new ItemOwner(them.Provider, them.UserId) }, Ct);
        // Written after the migration by the previous release, which distils every item into one graph.
        var topic = (await knowledge.CreateTopicAsync(me, "rust", "topic", "proposed", null, null, Ct))!;
        await knowledge.AddLinkAsync(me, new KnowledgeLink("item-topic", "theirs", topic.Id, "model", "theirs"), Ct);
        await knowledge.AddClaimAsync(me, "theirs", "their claim", null, null, Ct);

        async Task<List<string>> RowsAsync() => await db.Database.SqlQuery<string>($"""
            SELECT concat_ws('|', 'link', id, user_id, from_id, to_id) AS "Value" FROM links
            UNION ALL SELECT concat_ws('|', 'claim', id, user_id) FROM claims
            UNION ALL SELECT concat_ws('|', 'topic', id, user_id, updated_at) FROM topics
            ORDER BY 1
            """).ToListAsync(Ct);

        await StartWorkerServiceAsync(connection);

        var theirTopic = Assert.Single(await knowledge.ListTopicsAsync(them, null, Ct));
        Assert.Equal(("rust", 1), (theirTopic.Topic.Name, theirTopic.ItemCount));
        Assert.Single(await knowledge.ListClaimsAsync(them, "theirs", Ct));
        Assert.Empty(await knowledge.ListTopicsAsync(me, null, Ct));
        var moved = await RowsAsync();

        await StartWorkerServiceAsync(connection);

        Assert.Equal(moved, await RowsAsync());
    }

    [Fact]
    public async Task A_failed_move_is_logged_and_does_not_stop_the_start()
    {
        var log = new RecordingLogger();
        // A database without the schema: the move function does not exist.
        var store = new PostgresKnowledgeStore(TestServers.Contexts(await TestServers.NewPostgresDatabaseAsync()));

        await new KnowledgeMoveStarter(store, log).StartAsync(Ct);

        var (level, error) = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.NotNull(error);
    }

    /// <summary>Starts the move service of the real worker registration.</summary>
    private static async Task StartWorkerServiceAsync(string connection)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "Postgres",
            ["Queue:Provider"] = "Postgres",
            ["Postgres:ConnectionString"] = connection,
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var host = builder.Build();
        await Assert.Single(host.Services.GetServices<IHostedService>().OfType<KnowledgeMoveStarter>()).StartAsync(Ct);
    }

    private sealed class RecordingLogger : ILogger<KnowledgeMoveStarter>
    {
        public List<(LogLevel Level, Exception? Error)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception));
    }
}
