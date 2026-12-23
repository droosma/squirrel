using System.Text.RegularExpressions;
using Npgsql;

namespace Squirrel.Tests;

/// <summary>
/// A database with the roles and rights of a Proxmox install (INST-2, #570): the migrations run as the database owner, the services connect as
/// a role that has CONNECT and the grants of <c>grant_app_role</c> in deploy/proxmox/install/squirrel.sh, and nothing else (no TEMP, no DDL).
/// </summary>
public sealed record InstalledPostgres(string OwnerConnectionString, string AppConnectionString, string AdminConnectionString)
{
    private static readonly Lazy<Task<(Role Owner, Role App)>> Roles = new(CreateRolesAsync);

    /// <summary>A new, empty database, as squirrel-install.sh creates it.</summary>
    public static async Task<InstalledPostgres> CreateAsync()
    {
        var (owner, app) = await Roles.Value;
        var admin = await TestServers.NewPostgresDatabaseAsync();
        var database = new NpgsqlConnectionStringBuilder(admin).Database;
        await ExecuteAsync(admin, $"""
            ALTER DATABASE {database} OWNER TO {owner.Name};
            REVOKE ALL ON DATABASE {database} FROM PUBLIC;
            GRANT CONNECT ON DATABASE {database} TO {app.Name};
            """);
        return new InstalledPostgres(As(admin, owner), As(admin, app), admin);
    }

    /// <summary>The grant step of the installer. Like there, it runs after the migrations.</summary>
    public async Task GrantAppRoleAsync()
    {
        var (_, app) = await Roles.Value;
        await ExecuteAsync(AdminConnectionString, GrantAppRoleSql().Replace("squirrel_app", app.Name, StringComparison.Ordinal));
    }

    private static string GrantAppRoleSql()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Squirrel.slnx")))
        {
            folder = folder.Parent ?? throw new InvalidOperationException("Squirrel.slnx was not found above the test folder.");
        }

        var script = File.ReadAllText(Path.Combine(folder.FullName, "deploy", "proxmox", "install", "squirrel.sh"));
        var match = Regex.Match(script, @"^grant_app_role\(\) \{\n[^\n]*<<'SQL'\n(?<sql>.*?)\nSQL$", RegexOptions.Multiline | RegexOptions.Singleline);
        return match.Success ? match.Groups["sql"].Value : throw new InvalidOperationException("grant_app_role was not found in squirrel.sh.");
    }

    private static async Task<(Role Owner, Role App)> CreateRolesAsync()
    {
        // Roles belong to the whole server, and a CI server can outlive one run: new names and passwords each time.
        var owner = Role.New("test_owner_");
        var app = Role.New("test_app_");
        await ExecuteAsync(await TestServers.NewPostgresDatabaseAsync(), $"""
            CREATE ROLE {owner.Name} LOGIN PASSWORD '{owner.Password}';
            CREATE ROLE {app.Name} LOGIN PASSWORD '{app.Password}';
            """);
        return (owner, app);
    }

    private static string As(string connectionString, Role role) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Username = role.Name, Password = role.Password }.ConnectionString;

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Role(string Name, string Password)
    {
        public static Role New(string prefix) => new(prefix + Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
    }
}
