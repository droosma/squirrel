using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The stores and the queue of one adapter for the orders of events: empty for each order.</summary>
public sealed class OrderStores(string provider)
{
    public const string InMemory = "InMemory";
    public const string Postgres = "Postgres";

    private string? connectionString;
    private string? tables;

    /// <summary>The settings that select this adapter, with an empty database for Postgres.</summary>
    public async Task<(string Key, string? Value)[]> EmptySettingsAsync()
    {
        if (provider == Postgres)
        {
            await EmptyDatabaseAsync();
        }

        return [("Store:Provider", provider), ("Queue:Provider", provider), ("Postgres:ConnectionString", connectionString)];
    }

    public async Task<ServiceProvider> EmptyAsync(Action<IServiceCollection> configure)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection((await EmptySettingsAsync()).ToDictionary(s => s.Key, s => s.Value)).Build();
        var services = new ServiceCollection();
        // One logger factory for all orders: with a new one, EF builds its model again for each order.
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSquirrelStorage(config);
        configure(services);
        return services.BuildServiceProvider();
    }

    private async Task EmptyDatabaseAsync()
    {
        if (connectionString is null)
        {
            connectionString = await TestServers.NewPostgresDatabaseAsync();
            await using var db = await TestServers.Contexts(connectionString).CreateDbContextAsync();
            await db.Database.MigrateAsync();
            // The data of an order does not have to outlive a crash.
            await using var durability = new NpgsqlConnection(connectionString);
            await durability.OpenAsync();
            await using var off = new NpgsqlCommand($"ALTER DATABASE {durability.Database} SET synchronous_commit = off", durability);
            await off.ExecuteNonQueryAsync();
            // Only a new connection gets the setting.
            NpgsqlConnection.ClearPool(durability);
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        if (tables is null)
        {
            await using var list = new NpgsqlCommand(
                "SELECT string_agg(quote_ident(tablename), ',') FROM pg_tables WHERE schemaname = 'public' AND tablename <> '__EFMigrationsHistory'", connection);
            tables = (string)(await list.ExecuteScalarAsync())!;
        }

        // DELETE is much faster than TRUNCATE on tables with few rows.
        await using var empty = new NpgsqlCommand(
            "SET session_replication_role = replica; " + string.Concat(tables.Split(',').Select(t => $"DELETE FROM {t}; "))
            + "SET session_replication_role = DEFAULT", connection);
        await empty.ExecuteNonQueryAsync();
    }
}
