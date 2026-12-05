using System.Net;
using System.Net.Sockets;

namespace Squirrel.Pipeline;

/// <summary>The fetch target is not a public address (SEC-1). The step fails with error "blocked-address: ...".</summary>
public sealed class BlockedAddressException(string host) : Exception($"blocked-address: {host} is not a public address.");

/// <summary>
/// SSRF guard (SEC-1): the fetch reaches only public unicast addresses. Blocked: loopback, RFC 1918, CGNAT, link-local
/// (with 169.254.169.254), multicast, reserved and documentation ranges, 0.0.0.0/8, and in IPv6 everything outside
/// global unicast 2000::/3 (loopback, ULA, link-local, multicast, NAT64) plus Teredo and documentation prefixes.
/// IPv4-mapped and 6to4 addresses are checked by their IPv4 address.
/// </summary>
public static class PublicAddress
{
    private static readonly IPNetwork[] BlockedV4 = Networks(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24",
        "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4");

    private static readonly IPNetwork GlobalUnicastV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork[] BlockedV6 = Networks("2001::/23", "2001:db8::/32", "3fff::/20");

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => !BlockedV4.Any(network => network.Contains(address)),
            AddressFamily.InterNetworkV6 when SixToFour.Contains(address) => IsPublic(new IPAddress(address.GetAddressBytes()[2..6])),
            AddressFamily.InterNetworkV6 => GlobalUnicastV6.Contains(address) && !BlockedV6.Any(network => network.Contains(address)),
            _ => false,
        };
    }

    private static IPNetwork[] Networks(params string[] cidrs) => [.. cidrs.Select(IPNetwork.Parse)];
}

/// <summary>
/// The ConnectCallback of the fetch handler: resolve the host once, keep only allowed addresses, and connect to one of them.
/// The connection goes to the checked address, so DNS cannot change the answer between check and connect (no rebinding window).
/// </summary>
public sealed class SafeConnect(Func<string, CancellationToken, Task<IPAddress[]>> resolve, Func<IPAddress, bool> isAllowed)
{
    /// <summary>System DNS; only public addresses unless Fetch:AllowPrivateAddresses is on.</summary>
    public static SafeConnect For(FetchOptions options) =>
        new(Dns.GetHostAddressesAsync, options.AllowPrivateAddresses ? _ => true : PublicAddress.IsPublic);

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, cancellationToken);
        var allowed = addresses.Where(isAllowed).ToArray();
        if (allowed.Length == 0)
        {
            throw new BlockedAddressException(host);
        }

        for (var i = 0; ; i++)
        {
            var socket = new Socket(allowed[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(allowed[i], context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) when (i < allowed.Length - 1)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
