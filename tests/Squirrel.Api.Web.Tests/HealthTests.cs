using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squirrel.Adapters.Postgres;
using Testcontainers.PostgreSql;

namespace Squirrel.Tests;

internal static class HealthBody
{
    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    /// <summary>GET /health from 127.0.0.1, like the installer's health check on the LXC: the body has the details (SEC-6).</summary>
    public static async Task<(HttpStatusCode Status, JsonElement Body)> LocalAsync(WebHostFactory factory)
    {
        factory.Client();
        var context = await factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = "/health";
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
        });
        return ((HttpStatusCode)context.Response.StatusCode, JsonDocument.Parse(await new StreamReader(context.Response.Body).ReadToEndAsync()).RootElement);
    }
}

/// <summary>
/// /health on a real Postgres (D37): migrations applied and queue depth. One Testcontainers server per run.
/// SQUIRREL_TEST_POSTGRES (a server connection string) uses a running Postgres instead.
/// </summary>
[Trait("Backend", "Postgres")]
public class PostgresHealthTests
{
    private static readonly Lazy<Task<string>> Server = new(async () =>
    {
        if (Environment.GetEnvironmentVariable("SQUIRREL_TEST_POSTGRES") is { Length: > 0 } server)
        {
            return server;
        }

        var container = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await container.StartAsync();
        return container.GetConnectionString();
    });

    [Fact]
    public async Task Migrated_database_is_healthy_and_reports_the_queue_depth()
    {
        var connectionString = await NewDatabaseAsync();
        await using (var db = Context(connectionString))
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO queue_jobs (item_id, reason, attempts) VALUES ('a', 'captured', 0), ('b', 'captured', 0), ('c', 'captured', 3)");
            await db.Database.ExecuteSqlRawAsync("UPDATE queue_jobs SET poisoned_at = now() WHERE item_id = 'c'");
        }

        using var factory = Factory(connectionString);
        var (status, body) = await HealthBody.LocalAsync(factory);

        // No worker runs in this test, so the worker check is degraded (D52), which still gives 200.
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("""{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"degraded","disk":"healthy"}""", body.GetProperty("checks").GetRawText());
        Assert.Equal("""{"depth":2,"poisoned":1}""", body.GetProperty("data").GetProperty("queue").GetRawText());
        Assert.Equal("""{"pending":0}""", body.GetProperty("data").GetProperty("migrations").GetRawText());
    }

    [Fact]
    public async Task Database_without_the_migrations_is_unhealthy()
    {
        var connectionString = await NewDatabaseAsync();
        await using var db = Context(connectionString);

        using var factory = Factory(connectionString);
        var (status, body) = await HealthBody.LocalAsync(factory);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("healthy", body.GetProperty("checks").GetProperty("store").GetString());
        Assert.Equal("unhealthy", body.GetProperty("checks").GetProperty("migrations").GetString());
        Assert.Equal(db.Database.GetMigrations().Count(), body.GetProperty("data").GetProperty("migrations").GetProperty("pending").GetInt32());
    }

    private static WebHostFactory Factory(string connectionString) => new("Development", false,
        ("Store:Provider", "Postgres"),
        ("Queue:Provider", "Postgres"),
        ("Postgres:ConnectionString", connectionString));

    private static SquirrelDbContext Context(string connectionString)
    {
        var builder = new DbContextOptionsBuilder<SquirrelDbContext>();
        SquirrelDbContext.Configure(builder, connectionString);
        return new SquirrelDbContext(builder.Options);
    }

    private static async Task<string> NewDatabaseAsync()
    {
        var server = await Server.Value;
        var name = "health_" + Guid.NewGuid().ToString("N");
        await using (var connection = new NpgsqlConnection(server))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
    }
}
