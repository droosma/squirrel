using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Adapters;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The command <c>new-setup-key</c> behind <c>squirrel-setup</c> (DESIGN.md D124, D127).</summary>
public sealed class SetupKeyCommandTests : IDisposable
{
    private readonly ServiceProvider services = new ServiceCollection()
        .AddSingleton<ISetupStore>(new InMemorySetupStore(TimeProvider.System, new InMemoryUserStore(), new InMemorySettingsStore()))
        .AddSingleton<IUserStore, InMemoryUserStore>()
        .BuildServiceProvider();

    private readonly StringWriter output = new();
    private readonly StringWriter error = new();

    public void Dispose() => services.Dispose();

    private ISetupStore Setup => services.GetRequiredService<ISetupStore>();

    private Task<int> Run(params string[] args) => SetupKeyCommand.RunAsync([SetupKeyCommand.Name, .. args], services, output, error);

    private Task AddUser(UserRole role, UserStatus status) => services.GetRequiredService<IUserStore>()
        .AddAsync(new AppUser("github", "42", null, null, role, status, DateTimeOffset.UnixEpoch), default);

    [Fact]
    public async Task It_prints_only_a_key_that_unlocks_setup()
    {
        Assert.Equal(0, await Run());

        Assert.Matches("^[0-9a-f]{32}\r?\n$", output.ToString());
        Assert.Empty(error.ToString());
        Assert.Equal(KeyResult.Ok, (await Setup.UnlockAsync(output.ToString(), default)).Result);
    }

    [Theory]
    [InlineData(UserRole.Admin, UserStatus.Blocked)]
    [InlineData(UserRole.User, UserStatus.Active)]
    public async Task A_user_that_is_no_active_admin_needs_no_confirmation(UserRole role, UserStatus status)
    {
        await AddUser(role, status);

        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task With_an_active_admin_it_makes_no_key_without_reopen()
    {
        await AddUser(UserRole.Admin, UserStatus.Active);

        Assert.Equal(SetupKeyCommand.HasAdmin, await Run());

        Assert.Empty(output.ToString());
        Assert.Null((await Setup.GetAsync(default)).Epoch);
    }

    [Fact]
    public async Task With_an_active_admin_reopen_opens_setup_again()
    {
        await AddUser(UserRole.Admin, UserStatus.Active);

        Assert.Equal(0, await Run("--reopen"));

        Assert.True((await Setup.GetAsync(default)).Reopened);
    }

    [Fact]
    public async Task It_builds_its_stores_from_the_configuration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory" })
            .Build();

        Assert.Equal(0, await SetupKeyCommand.RunAsync([SetupKeyCommand.Name], config, output, error));

        Assert.Matches("^[0-9a-f]{32}\r?\n$", output.ToString());
    }
}
