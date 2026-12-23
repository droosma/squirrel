using Microsoft.Extensions.Configuration;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// <c>dotnet Squirrel.Api.Web.dll new-setup-key [--reopen]</c>: the command behind <c>squirrel-setup</c> (DESIGN.md D124, D127).
/// It starts no host and has no log provider: the key goes to <c>output</c> only.
/// </summary>
public static class SetupKeyCommand
{
    public const string Name = "new-setup-key";

    /// <summary>The exit code when an active admin exists and <c>--reopen</c> is not given. No key is made.</summary>
    public const int HasAdmin = 3;

    /// <summary>How long a key works (D124).</summary>
    public static readonly TimeSpan KeyLifetime = TimeSpan.FromHours(24);

    public static async Task<int> RunAsync(string[] args, IConfiguration config, TextWriter output, TextWriter error)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSquirrelAdapters(config);
        await using var provider = services.BuildServiceProvider();
        return await RunAsync(args, provider, output, error);
    }

    /// <summary>The same command on the stores of <paramref name="provider"/>.</summary>
    public static async Task<int> RunAsync(string[] args, IServiceProvider provider, TextWriter output, TextWriter error)
    {
        if (provider.GetService<ISetupStore>() is not { } setup || provider.GetService<IUserStore>() is not { } users)
        {
            await error.WriteLineAsync("This store has no setup.");
            return 1;
        }

        if (!args.Contains("--reopen") && (await users.ListAsync(CancellationToken.None)).Any(u => u.IsAdmin && u.Status == UserStatus.Active))
        {
            return HasAdmin;
        }

        await output.WriteLineAsync(await setup.NewKeyAsync(KeyLifetime, CancellationToken.None));
        return 0;
    }
}
