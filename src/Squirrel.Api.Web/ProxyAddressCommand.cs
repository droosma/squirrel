using Squirrel.Adapters;

namespace Squirrel.Api.Web;

public static class ProxyAddressCommand
{
    public const string Name = "proxy-address";

    public static async Task<int> RunAsync(ConfigurationManager config, TextWriter output)
    {
        await config.AddStoredSettingsAsync(CancellationToken.None);
        return await WriteAsync(config, output);
    }

    public static async Task<int> WriteAsync(IConfiguration config, TextWriter output)
    {
        if (config["ProxyAddress"] is not { Length: > 0 } address)
        {
            return 1;
        }

        await output.WriteLineAsync(address);
        return 0;
    }
}
