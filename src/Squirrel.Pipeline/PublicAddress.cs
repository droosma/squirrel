using System.Net;
using System.Net.Sockets;

namespace Squirrel.Pipeline;

/// <summary>The fetch target is not a public address (SEC-1). The step fails with error "blocked-address: ...".</summary>
public class BlockedAddressException(string message) : Exception(message)
{
    public BlockedAddressException(string host, bool _) : this($"blocked-address: {host} is not a public address.") { }
}

/// <summary>The host has no IPv4 address (D66). The step fails with error "no-ipv4-address: ...".</summary>
public sealed class NoIpv4AddressException(string host) : BlockedAddressException($"no-ipv4-address: {host} has no IPv4 address.");

/// <summary>
/// SSRF guard (SEC-1, D66): the fetch reaches only public IPv4 unicast addresses. Blocked: loopback, RFC 1918, CGNAT,
/// link-local (with 169.254.169.254), multicast, reserved and documentation ranges, 0.0.0.0/8, and every IPv6 address.
/// An IPv4-mapped IPv6 address is checked by its IPv4 address.
/// </summary>
public static class PublicAddress
{
    private static readonly IPNetwork[] BlockedV4 = Networks(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24",
        "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4");

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetwork && !BlockedV4.Any(network => network.Contains(address));
    }

    private static IPNetwork[] Networks(params string[] cidrs) => [.. cidrs.Select(IPNetwork.Parse)];
}

/// <summary>
/// The ConnectCallback of the fetch handler: resolve the host once, keep only allowed IPv4 addresses, and connect to one of them.
/// The connection goes to the checked address, so DNS cannot change the answer between check and connect (no rebinding window).
/// </summary>
public sealed class SafeConnect(Func<string, CancellationToken, Task<IPAddress[]>> resolve, Func<IPAddress, bool> isAllowed)
{
    /// <summary>System DNS; only public addresses unless Fetch:AllowPrivateAddresses is on.</summary>
    public static SafeConnect For(FetchOptions options) =>
        new(Dns.GetHostAddressesAsync, options.AllowPrivateAddresses ? _ => true : PublicAddress.IsPublic);

    public ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken) =>
        ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken);

    /// <summary>The same check for a caller without an HttpClient (the yt-dlp proxy).</summary>
    public async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        host = host.Trim('[', ']');
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, cancellationToken);
        addresses = [.. addresses.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Where(a => a.AddressFamily == AddressFamily.InterNetwork)];
        if (addresses.Length == 0)
        {
            throw new NoIpv4AddressException(host);
        }

        var allowed = addresses.Where(isAllowed).ToArray();
        if (allowed.Length == 0)
        {
            throw new BlockedAddressException(host, true);
        }

        for (var i = 0; ; i++)
        {
            var socket = new Socket(allowed[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(allowed[i], port), cancellationToken);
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
