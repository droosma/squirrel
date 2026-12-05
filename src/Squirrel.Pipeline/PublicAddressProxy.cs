using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Squirrel.Pipeline;

/// <summary>
/// Loopback HTTP CONNECT proxy for child processes such as yt-dlp (D75). Every tunnel goes through <see cref="SafeConnect"/>,
/// so a host that is not public IPv4 is refused with 403, also when yt-dlp follows a redirect or a manifest URL.
/// Only ports 80 and 443 are tunnelled (tests may set others). A refused host is recorded; the handler turns it into "blocked-address: ...".
/// </summary>
public sealed class PublicAddressProxy(SafeConnect connect, int[]? allowedPorts = null) : IDisposable
{
    private readonly int[] ports = allowedPorts ?? [80, 443];

    private readonly object gate = new();
    private readonly List<string> blocked = [];
    private TcpListener? listener;
    private readonly CancellationTokenSource stop = new();

    /// <summary>The loopback port. Starts the proxy on first use.</summary>
    public int Port
    {
        get
        {
            lock (gate)
            {
                if (listener is null)
                {
                    listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    _ = AcceptLoopAsync(listener);
                }

                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
        }
    }

    /// <summary>How many refusals happened so far. Take it before a run, then read <see cref="BlockedSince"/> after it.</summary>
    public int Mark
    {
        get
        {
            lock (gate)
            {
                return blocked.Count;
            }
        }
    }

    /// <summary>The refusal messages after <paramref name="mark"/>.</summary>
    public IReadOnlyList<string> BlockedSince(int mark)
    {
        lock (gate)
        {
            return [.. blocked.Skip(mark)];
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener?.Stop();
        stop.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener server)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await server.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var down = client.GetStream();
            var (head, rest) = await ReadHeadAsync(down, stop.Token);
            var parts = head.Split("\r\n")[0].Split(' ');
            if (parts.Length != 3 || parts[0] != "CONNECT")
            {
                await ReplyAsync(down, "405 Method Not Allowed");
                return;
            }

            if (!TryParseTarget(parts[1], out var host, out var port) || !ports.Contains(port))
            {
                await ReplyAsync(down, "403 Forbidden");
                return;
            }

            Stream up;
            try
            {
                up = await connect.ConnectAsync(host, port, stop.Token);
            }
            catch (BlockedAddressException ex)
            {
                lock (gate)
                {
                    blocked.Add(ex.Message);
                }

                await ReplyAsync(down, "403 Forbidden");
                return;
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                await ReplyAsync(down, "502 Bad Gateway");
                return;
            }

            await using (up)
            {
                await ReplyAsync(down, "200 Connection Established");
                if (rest.Length > 0)
                {
                    await up.WriteAsync(rest, stop.Token);
                }

                await Task.WhenAny(down.CopyToAsync(up, stop.Token), up.CopyToAsync(down, stop.Token));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // The client or the server closed the tunnel.
        }
    }

    private static bool TryParseTarget(string target, out string host, out int port)
    {
        host = "";
        port = 0;
        var colon = target.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(target[(colon + 1)..], out port))
        {
            return false;
        }

        host = target[..colon];
        return host.Length > 0;
    }

    /// <summary>Reads up to the blank line after the request head (at most 8 KB). Returns the head and any bytes after it.</summary>
    private static async Task<(string Head, byte[] Extra)> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                throw new IOException("The client closed before the request head ended.");
            }

            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                return (Encoding.ASCII.GetString(buffer, 0, end), buffer[(end + 4)..length]);
            }
        }

        throw new IOException("The request head is too large.");
    }

    private static Task ReplyAsync(Stream stream, string status) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")).AsTask();
}
