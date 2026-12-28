using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Adapters;
using Squirrel.Adapters.Postgres;
using Squirrel.Core;

namespace Squirrel.Tests;

public class AdapterConfigurationTests
{
    // A syntactically valid emulator-style connection string. Creating a client does not connect.
    private const string CosmosConnection = "AccountEndpoint=https://localhost:8081/;AccountKey=C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Cosmos_container_uses_default_names()
    {
        var container = AdapterConfiguration.CosmosContainer(Config(("Cosmos:ConnectionString", CosmosConnection), ("Cosmos:ConnectionMode", "Gateway")));
        Assert.Equal("squirrel", container.Database.Id);
        Assert.Equal("items", container.Id);
        Assert.Equal(Microsoft.Azure.Cosmos.ConnectionMode.Gateway, container.Database.Client.ClientOptions.ConnectionMode);
    }

    [Fact]
    public void Cosmos_container_uses_configured_names()
    {
        var container = AdapterConfiguration.CosmosContainer(Config(("Cosmos:ConnectionString", CosmosConnection), ("Cosmos:DatabaseName", "db"), ("Cosmos:ContainerName", "c")));
        Assert.Equal("db", container.Database.Id);
        Assert.Equal("c", container.Id);
    }

    [Fact]
    public void Storage_queue_uses_default_or_configured_name()
    {
        Assert.Equal("captures", AdapterConfiguration.StorageQueue(Config(("Storage:ConnectionString", "UseDevelopmentStorage=true"))).Name);
        Assert.Equal("q", AdapterConfiguration.StorageQueue(Config(("Storage:ConnectionString", "UseDevelopmentStorage=true"), ("Storage:QueueName", "q"))).Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Missing_connection_string_fails_with_the_key_name(string? value)
    {
        var cosmos = Assert.Throws<InvalidOperationException>(() => AdapterConfiguration.CosmosContainer(Config(("Cosmos:ConnectionString", value))));
        var storage = Assert.Throws<InvalidOperationException>(() => AdapterConfiguration.StorageQueue(Config(("Storage:ConnectionString", value))));
        Assert.Contains("'Cosmos:ConnectionString'", cosmos.Message);
        Assert.Contains("'Storage:ConnectionString'", storage.Message);
    }

    [Theory]
    [InlineData("InMemory", typeof(InMemoryUserStore), typeof(InMemoryUserStore))]
    [InlineData("Postgres", typeof(PostgresUserStore), typeof(PostgresUserLogins))]
    [InlineData("Cosmos", null, null)]
    public void The_user_store_and_the_logins_follow_the_store_provider(string provider, Type? store, Type? logins)
    {
        var services = new ServiceCollection();
        services.AddSquirrelStorage(Config(("Store:Provider", provider), ("Queue:Provider", "InMemory"), ("Postgres:ConnectionString", "Host=localhost;Database=squirrel")));
        using var built = services.BuildServiceProvider();

        Assert.Equal(store, built.GetService<IUserStore>()?.GetType());
        Assert.Equal(logins, built.GetService<IUserLogins>()?.GetType());
    }

    [Theory]
    [InlineData("InMemory", typeof(InMemorySettingsStore))]
    [InlineData("Postgres", typeof(PostgresSettingsStore))]
    [InlineData("Cosmos", null)]
    public void The_settings_store_follows_the_store_provider(string provider, Type? expected)
    {
        var services = new ServiceCollection();

        services.AddSquirrelStorage(Config(("Store:Provider", provider), ("Queue:Provider", "InMemory"), ("Postgres:ConnectionString", "Host=localhost;Database=squirrel")));

        Assert.Equal(expected, services.SingleOrDefault(s => s.ServiceType == typeof(ISettingsStore))?.ImplementationType);
    }

    [Theory]
    [InlineData("InMemory", typeof(InMemoryVaultStore))]
    [InlineData("Postgres", typeof(PostgresVaultStore))]
    [InlineData("Cosmos", null)]
    public void The_vault_store_follows_the_store_provider(string provider, Type? expected)
    {
        var services = new ServiceCollection();
        services.AddSquirrelStorage(Config(("Store:Provider", provider), ("Queue:Provider", "InMemory"), ("Postgres:ConnectionString", "Host=localhost;Database=squirrel")));
        using var built = services.BuildServiceProvider();

        Assert.Equal(expected, built.GetService<IVaultStore>()?.GetType());
    }

    [Theory]
    [InlineData("InMemory", true)]
    [InlineData("Postgres", true)]
    [InlineData("Cosmos", false)]
    public void The_setup_store_follows_the_store_provider(string provider, bool registered)
    {
        var services = new ServiceCollection();

        services.AddSquirrelStorage(Config(("Store:Provider", provider), ("Queue:Provider", "InMemory"), ("Postgres:ConnectionString", "Host=localhost;Database=squirrel")));

        Assert.Equal(registered, services.Any(s => s.ServiceType == typeof(ISetupStore)));
    }

    [Theory]
    [InlineData("InMemory", typeof(InMemoryLearningStore))]
    [InlineData("Postgres", typeof(PostgresLearningStore))]
    public void The_learning_store_follows_the_store_provider(string provider, Type expected)
    {
        var services = new ServiceCollection();
        services.AddSquirrelStorage(Config(("Store:Provider", provider), ("Queue:Provider", "InMemory"), ("Postgres:ConnectionString", "Host=localhost;Database=squirrel")));
        using var built = services.BuildServiceProvider();

        Assert.IsType(expected, built.GetRequiredService<ILearningStore>());
        Assert.Equal(expected == typeof(PostgresLearningStore) ? typeof(PostgresExtractStore) : typeof(InMemoryExtractStore),
            built.GetRequiredService<IExtractStore>().GetType());
        Assert.Same(ExtractKinds.Default, built.GetRequiredService<ExtractKinds>());
    }
}
