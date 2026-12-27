using System.Net;

namespace Squirrel.Api.Web;

public sealed record ProxyChange(string State, string Address, string? Previous, string? Until);

public static class ProxyTrial
{
    private const string DefaultStateFile = "/var/lib/squirrel/proxy-state.json";

    public static ProxyChange? Read(IConfiguration config, ILogger logger) =>
        RootState.Read<ProxyChange>(config["Proxy:StateFile"] is { Length: > 0 } path ? path : DefaultStateFile, logger);

    public static void Confirm(IConfiguration config, IReadOnlyList<IPAddress> proxies, ILogger logger)
    {
        if (Read(config, logger) is { State: "pending" } change && proxies.Any(p => p.ToString() == change.Address))
        {
            RootRequest.Leave(config, "keep-proxy", logger);
        }
    }
}
