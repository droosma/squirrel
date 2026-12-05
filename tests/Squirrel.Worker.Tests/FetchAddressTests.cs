using System.Net;
using System.Net.Sockets;
using System.Text;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>SEC-1: the address rules, and the real socket handler with a fake resolver and a tiny HTTP server on loopback.</summary>
public class FetchAddressTests
{
    [Theory]
    [InlineData("1.1.1.1", true)]
    [InlineData("93.184.215.14", true)]
    [InlineData("100.63.255.255", true)]
    [InlineData("100.128.0.1", true)]
    [InlineData("172.15.255.255", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700:4700::1111", false)]
    [InlineData("2002:101:101::1", false)]
    [InlineData("::ffff:1.1.1.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("0.1.2.3", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("100.127.255.255", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.255.255.254", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.0.0.170", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("224.0.0.251", false)]
    [InlineData("239.255.255.250", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("::127.0.0.1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fec0::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", false)]
    [InlineData("2002:7f00:1::1", false)]
    [InlineData("2002:a9fe:a9fe::1", false)]
    public void Only_public_ipv4_addresses_are_public(string address, bool expected) =>
        Assert.Equal(expected, PublicAddress.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public async Task The_connection_goes_to_the_resolved_and_checked_address()
    {
        await using var server = new TinyServer(_ => Page("<p>public</p>"));
        var resolved = new List<string>();
        var fetch = Fetch(host =>
        {
            resolved.Add(host);
            return host == "public.test" ? [IPAddress.Loopback] : [];
        });
        var context = new PipelineContext(Items.New("a", url: $"http://public.test:{server.Port}/"));

        var outcome = await fetch.RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("<p>public</p>", context.Page!.Html);
        Assert.Equal(["public.test"], resolved);
    }

    [Fact]
    public async Task A_host_name_that_resolves_only_to_private_addresses_fails_without_a_connection()
    {
        await using var server = new TinyServer(_ => Page("<p>secret</p>"));
        var fetch = Fetch(_ => [IPAddress.Parse("10.0.0.5"), IPAddress.Parse("fd00::5")]);

        var outcome = await fetch.RunAsync(new PipelineContext(Items.New("a", url: $"http://private.test:{server.Port}/")), CancellationToken.None);

        Assert.Equal((StepStatus.Failed, "blocked-address: private.test is not a public address."), (outcome.Status, outcome.Error));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task A_host_with_only_AAAA_records_fails_with_a_clear_error_and_no_connection()
    {
        await using var server = new TinyServer(_ => Page("<p>x</p>"));
        var fetch = Fetch(_ => [IPAddress.Parse("2606:4700:4700::1111")]);

        var outcome = await fetch.RunAsync(new PipelineContext(Items.New("a", url: $"http://v6only.test:{server.Port}/")), CancellationToken.None);

        Assert.Equal((StepStatus.Failed, "no-ipv4-address: v6only.test has no IPv4 address."), (outcome.Status, outcome.Error));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task A_redirect_to_a_host_with_only_AAAA_records_fails_after_one_request()
    {
        await using var server = new TinyServer(port => $"HTTP/1.1 302 Found\r\nLocation: http://v6only.test:{port}/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var fetch = Fetch(host => host == "public.test" ? [IPAddress.Loopback] : [IPAddress.Parse("2606:4700:4700::1111")]);

        var outcome = await fetch.RunAsync(new PipelineContext(Items.New("a", url: $"http://public.test:{server.Port}/")), CancellationToken.None);

        Assert.Equal((StepStatus.Failed, "no-ipv4-address: v6only.test has no IPv4 address."), (outcome.Status, outcome.Error));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task A_mixed_answer_connects_only_to_an_allowed_address()
    {
        await using var server = new TinyServer(_ => Page("<p>ok</p>"));
        var fetch = Fetch(_ => [IPAddress.Parse("2606:4700:4700::1111"), IPAddress.Parse("192.168.1.10"), IPAddress.Loopback]);

        var outcome = await fetch.RunAsync(new PipelineContext(Items.New("a", url: $"http://mixed.test:{server.Port}/")), CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
    }

    [Fact]
    public async Task A_redirect_from_a_public_to_a_private_host_name_fails_after_one_request()
    {
        await using var server = new TinyServer(port => $"HTTP/1.1 302 Found\r\nLocation: http://private.test:{port}/admin\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var fetch = Fetch(host => host == "public.test" ? [IPAddress.Loopback] : [IPAddress.Parse("192.168.1.1")]);

        var outcome = await fetch.RunAsync(new PipelineContext(Items.New("a", url: $"http://public.test:{server.Port}/")), CancellationToken.None);

        Assert.Equal((StepStatus.Failed, "blocked-address: private.test is not a public address."), (outcome.Status, outcome.Error));
        Assert.Equal(1, server.Requests);
    }

    /// <summary>The real handler with a fake resolver. The test server is on 127.0.0.1, so this test treats 127.0.0.1 (only) as public.</summary>
    private static GenericHttpFetch Fetch(Func<string, IPAddress[]> resolve)
    {
        var options = new FetchOptions { MinInterval = TimeSpan.Zero, Timeout = TimeSpan.FromSeconds(10) };
        var connect = new SafeConnect((host, _) => Task.FromResult(resolve(host)), ip => ip.Equals(IPAddress.Loopback) || PublicAddress.IsPublic(ip));
        return new GenericHttpFetch(new HttpClient(GenericHttpFetch.CreateHttpHandler(options, connect)), options, TimeProvider.System);
    }

    private static string Page(string html) =>
        $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\nConnection: close\r\n\r\n{html}";

    /// <summary>An HTTP/1.1 server on 127.0.0.1 that answers every request with the raw response from <paramref name="respond"/> (given the port).</summary>
    private sealed class TinyServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;
        private int requests;

        public TinyServer(Func<int, string> respond)
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            loop = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    var stream = client.GetStream();
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, stop.Token);
                        if (read == 0)
                        {
                            break;
                        }

                        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    Interlocked.Increment(ref requests);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(respond(Port)), stop.Token);
                }
            });
        }

        public int Port { get; }

        public int Requests => Volatile.Read(ref requests);

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            listener.Stop();
            await loop.ContinueWith(_ => { }, TaskScheduler.Default);
            stop.Dispose();
        }
    }
}
