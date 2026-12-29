using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Squirrel.Adapters.Postgres;
using Testcontainers.Azurite;
using Testcontainers.PostgreSql;

namespace Squirrel.Tests;

/// <summary>
/// One container per backing service for the whole test run (Testcontainers), started on first use. Ryuk removes them when the run ends.
/// SQUIRREL_TEST_POSTGRES (a server connection string) uses a running Postgres instead, for example a CI service container.
/// </summary>
public static class TestServers
{
    private static readonly Lazy<Task<string>> Postgres = new(StartPostgresAsync);
    private static readonly Lazy<Task<string>> Cosmos = new(StartCosmosAsync);
    private static readonly Lazy<Task<string>> Azurite = new(StartAzuriteAsync);
    private static PostgreSqlContainer? postgresContainer;

    /// <summary>A new, empty database on the shared server. Returns its connection string.</summary>
    public static async Task<string> NewPostgresDatabaseAsync()
    {
        var server = await Postgres.Value;
        var name = "test_" + Guid.NewGuid().ToString("N");
        await using (var connection = new NpgsqlConnection(server))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
    }

    /// <summary>
    /// A new database with the dump of another one, made as squirrel-export makes it and restored as squirrel-import does.
    /// Needs the container of this run, so not SQUIRREL_TEST_POSTGRES.
    /// </summary>
    public static async Task<string> ExportAndImportPostgresDatabaseAsync(string connectionString)
    {
        var target = await NewPostgresDatabaseAsync();
        var container = postgresContainer ?? throw new InvalidOperationException("Export and import need the Postgres container of the tests.");
        var from = new NpgsqlConnectionStringBuilder(connectionString);
        var to = new NpgsqlConnectionStringBuilder(target);
        var result = await container.ExecAsync(["sh", "-c",
            $"pg_dump -U {from.Username} --format=custom --exclude-table-data=public.onedrive_connections --file=/tmp/{to.Database}.dump {from.Database}"
            + $" && pg_restore -U {to.Username} --no-owner --exit-on-error -d {to.Database} /tmp/{to.Database}.dump"]);
        return result.ExitCode == 0 ? target : throw new InvalidOperationException(result.Stderr);
    }

    public static IDbContextFactory<SquirrelDbContext> Contexts(string connectionString, params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<SquirrelDbContext>();
        SquirrelDbContext.Configure(builder, connectionString);
        builder.AddInterceptors(interceptors);
        return new PooledDbContextFactory<SquirrelDbContext>(builder.Options);
    }

    /// <summary>The Cosmos DB emulator (vNext, https, gateway mode only).</summary>
    public static Task<string> CosmosConnectionStringAsync() => Cosmos.Value;

    public static Task<string> AzuriteConnectionStringAsync() => Azurite.Value;

    private static async Task<string> StartPostgresAsync()
    {
        if (Environment.GetEnvironmentVariable("SQUIRREL_TEST_POSTGRES") is { Length: > 0 } server)
        {
            return server;
        }

        // Each test database has its own connection pool, so the whole run comes close to the default limit of 100.
        var container = new PostgreSqlBuilder("postgres:16").WithCommand("-c", "max_connections=300").Build();
        await container.StartAsync();
        postgresContainer = container;
        return container.GetConnectionString();
    }

    private static async Task<string> StartCosmosAsync()
    {
        var container = new ContainerBuilder("mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-preview")
            .WithCommand("--protocol", "https")
            .WithPortBinding(8081, assignRandomHostPort: true)
            .WithPortBinding(8080, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(request => request
                .ForPort(8080)
                .ForPath("/ready")
                .ForResponseMessageMatching(async response =>
                    JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.TryGetProperty("ready", out var ready) && ready.GetBoolean())))
            .Build();
        await container.StartAsync();
        // Well-known emulator key (public, not a secret). The emulator uses a self-signed certificate.
        return $"AccountEndpoint=https://127.0.0.1:{container.GetMappedPublicPort(8081)}/;"
            + "AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU9DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==;DisableServerCertificateValidation=True";
    }

    private static async Task<string> StartAzuriteAsync()
    {
        var container = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").WithCommand("--skipApiVersionCheck").Build();
        await container.StartAsync();
        return container.GetConnectionString();
    }
}
