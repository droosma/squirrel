using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public sealed class FakeYtDlp(Func<IReadOnlyList<string>, YtDlpResult> respond) : IYtDlpRunner
{
    public List<IReadOnlyList<string>> Calls { get; } = [];

    public Task<YtDlpResult> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Add(arguments);
        return Task.FromResult(respond(arguments));
    }

    public Task<string> VersionAsync(CancellationToken cancellationToken) => Task.FromResult("2026.11.23");
}

public sealed class YouTubeMetadataTests : IDisposable
{
    private const string Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";

    private readonly PublicAddressProxy proxy = new(new SafeConnect((_, _) => Task.FromResult<IPAddress[]>([]), PublicAddress.IsPublic));

    public void Dispose() => proxy.Dispose();

    private static YtDlpResult Json(object info) => new(0, JsonSerializer.Serialize(info), "");

    private static object Info(int duration = 212, bool live = false, object? subtitles = null, string id = "dQw4w9WgXcQ") => new
    {
        id, title = "A talk", uploader = "Ann", duration, is_live = live, live_status = live ? "is_live" : "not_live",
        subtitles = subtitles ?? new { }, automatic_captions = new { },
    };

    private Task<StepOutcome> Run(FakeYtDlp fake, PipelineContext context, int max = 90) =>
        new YouTubeMetadata(fake, proxy, new MediaOptions { MaxDurationMinutes = max }).RunAsync(context, CancellationToken.None);

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=5s", "dQw4w9WgXcQ")]
    [InlineData("https://m.youtube.com/watch?feature=share&v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?si=abc", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/embed/dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=short", null)]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQx", null)]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXc!", null)]
    [InlineData("https://www.youtube.com/watch?v=--proxy=xxxx", null)]
    [InlineData("https://www.youtube.com/watch?v=file:///etc/p", null)]
    [InlineData("https://www.youtube.com/@channel", null)]
    [InlineData("https://youtu.be/", null)]
    [InlineData("not a url", null)]
    public void The_video_id_is_taken_from_the_url_and_validated(string url, string? expected) =>
        Assert.Equal(expected, YouTubeMetadata.VideoId(url));

    [Fact]
    public void It_handles_only_youtube_items()
    {
        var handler = new YouTubeMetadata(new FakeYtDlp(_ => Json(Info())), proxy, new MediaOptions());

        Assert.True(handler.CanHandle(Items.New("a", url: Url)));
        Assert.False(handler.CanHandle(Items.New("b", url: "https://example.com/watch?v=dQw4w9WgXcQ")));
        Assert.False(handler.CanHandle(Items.New("c", url: "https://www.youtube.com/@channel")));
        Assert.False(handler.CanHandle(Items.New("d", url: "https://www.youtube.com/playlist?list=PLx")));
    }

    [Fact]
    public async Task Metadata_gives_video_json_title_and_a_result_with_the_version()
    {
        var fake = new FakeYtDlp(_ => Json(Info(subtitles: new { en = new object[0] })));
        var context = new PipelineContext(Items.New("a", url: Url + "&list=PLx"));

        var outcome = await Run(fake, context);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("A talk", context.Title);
        var video = JsonDocument.Parse(context.Get(Artifacts.VideoJson)!).RootElement;
        Assert.Equal("dQw4w9WgXcQ", video.GetProperty("id").GetString());
        Assert.Equal(212, video.GetProperty("duration").GetInt32());
        Assert.Equal("Ann", video.GetProperty("uploader").GetString());
        Assert.Equal("en", video.GetProperty("captionLanguages")[0].GetString());
        Assert.False(video.GetProperty("isLive").GetBoolean());
        var result = JsonSerializer.SerializeToElement(outcome.Result);
        Assert.Equal("dQw4w9WgXcQ", result.GetProperty("videoId").GetString());
        Assert.Equal("2026.11.23", result.GetProperty("ytDlpVersion").GetString());
    }

    public static TheoryData<string?, string> Descriptions => new()
    {
        { "Code: https://github.com/droosma/squirrel", "Code: https://github.com/droosma/squirrel" },
        { null, "" },
        { new string('a', 6000), new string('a', 5000) },
        { new string('a', 4999) + "\U0001F43F", new string('a', 4999) },
    };

    [Theory]
    [MemberData(nameof(Descriptions))]
    public async Task Video_json_holds_the_description_cut_to_5000_characters(string? description, string expected)
    {
        var info = new { id = "dQw4w9WgXcQ", title = "A talk", description };
        var context = new PipelineContext(Items.New("a", url: Url));

        await Run(new FakeYtDlp(_ => Json(info)), context);

        Assert.Equal(expected, JsonDocument.Parse(context.Get(Artifacts.VideoJson)!).RootElement.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Yt_dlp_gets_the_fixed_flags_the_proxy_and_a_url_built_from_the_id()
    {
        var fake = new FakeYtDlp(_ => Json(Info()));

        await Run(fake, new PipelineContext(Items.New("a", url: Url + "&list=PLx")));

        var args = fake.Calls.Single();
        Assert.Equal(["--proxy", $"http://127.0.0.1:{proxy.Port}"], args.SkipWhile(a => a != "--proxy").Take(2));
        Assert.Equal(["--", Url], args.TakeLast(2).ToArray());
        foreach (var flag in new[] { "--ignore-config", "--no-config-locations", "-4", "--no-playlist", "--sleep-requests", "--socket-timeout", "--dump-single-json", "--skip-download" })
        {
            Assert.Contains(flag, args);
        }

        Assert.DoesNotContain(args, a => a.Contains("cookies") || a.Contains("enable-file-urls"));
    }

    [Fact]
    public async Task A_live_video_stops_with_needs_extractor()
    {
        var outcome = await Run(new FakeYtDlp(_ => Json(Info(live: true))), new PipelineContext(Items.New("a", url: Url)));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("youtube-live:", outcome.Error);
    }

    [Fact]
    public async Task A_long_video_without_captions_stops_and_one_with_captions_goes_on()
    {
        var tooLong = await Run(new FakeYtDlp(_ => Json(Info(duration: 91 * 60))), new PipelineContext(Items.New("a", url: Url)));
        var withCaptions = await Run(new FakeYtDlp(_ => Json(Info(duration: 91 * 60, subtitles: new { nl = new object[0] }))), new PipelineContext(Items.New("b", url: Url)));
        var atLimit = await Run(new FakeYtDlp(_ => Json(Info(duration: 90 * 60))), new PipelineContext(Items.New("c", url: Url)));

        Assert.Equal((StepStatus.NeedsExtractor, "youtube-too-long: 91 min, limit 90"), (tooLong.Status, tooLong.Error));
        Assert.Equal(StepStatus.Done, withCaptions.Status);
        Assert.Equal(StepStatus.Done, atLimit.Status);
    }

    [Theory]
    [InlineData("ERROR: [youtube] dQw4w9WgXcQ: Video unavailable\nmore", "youtube-extractor-failed: ERROR: [youtube] dQw4w9WgXcQ: Video unavailable")]
    [InlineData("\nERROR: Sign in to confirm you're not a bot", "youtube-extractor-failed: ERROR: Sign in to confirm you're not a bot")]
    public async Task A_yt_dlp_error_stops_with_the_first_line(string stderr, string expected)
    {
        var outcome = await Run(new FakeYtDlp(_ => new YtDlpResult(1, "", stderr)), new PipelineContext(Items.New("a", url: Url)));

        Assert.Equal((StepStatus.NeedsExtractor, expected), (outcome.Status, outcome.Error));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"id\":\"zzzzzzzzzzz\",\"title\":\"x\"}")]
    [InlineData("{\"id\":\"dQw4w9WgXcQ\"}")]
    public async Task Unusable_metadata_stops(string stdout)
    {
        var outcome = await Run(new FakeYtDlp(_ => new YtDlpResult(0, stdout, "")), new PipelineContext(Items.New("a", url: Url)));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.StartsWith("youtube-extractor-failed:", outcome.Error);
    }

    [Fact]
    public async Task A_network_error_throws_so_the_worker_retries()
    {
        var fake = new FakeYtDlp(_ => new YtDlpResult(1, "", "ERROR: Unable to download webpage: <urlopen error timed out>"));

        await Assert.ThrowsAsync<HttpRequestException>(() => Run(fake, new PipelineContext(Items.New("a", url: Url))));
    }

    [Fact]
    public async Task An_invalid_id_never_reaches_yt_dlp()
    {
        var fake = new FakeYtDlp(_ => Json(Info()));

        var outcome = await Run(fake, new PipelineContext(Items.New("a", url: "https://www.youtube.com/watch?v=--exec=x")));

        Assert.Equal(StepStatus.NeedsExtractor, outcome.Status);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task A_host_the_proxy_refused_during_the_run_fails_the_step()
    {
        var fake = new FakeYtDlp(_ =>
        {
            Connect(proxy.Port, "169.254.169.254:443").GetAwaiter().GetResult();
            return new YtDlpResult(1, "", "ERROR: proxy said 403");
        });

        var outcome = await Run(fake, new PipelineContext(Items.New("a", url: Url)));

        Assert.Equal((StepStatus.Failed, "blocked-address: 169.254.169.254 is not a public address."), (outcome.Status, outcome.Error));
    }

    [Fact]
    public void The_config_hash_changes_with_the_limit()
    {
        var a = new YouTubeMetadata(new FakeYtDlp(_ => Json(Info())), proxy, new MediaOptions { MaxDurationMinutes = 90 });
        var b = new YouTubeMetadata(new FakeYtDlp(_ => Json(Info())), proxy, new MediaOptions { MaxDurationMinutes = 60 });

        Assert.NotEqual(StepConfig.Hash(a), StepConfig.Hash(b));
    }

    /// <summary>Sends a CONNECT to the proxy and returns the status line of the answer.</summary>
    internal static async Task<string> Connect(int port, string target, string? afterHead = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n"));
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer);
        return Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
    }
}

/// <summary>D75: the loopback proxy refuses hosts that are not public IPv4 and tunnels allowed ones.</summary>
public class PublicAddressProxyTests
{
    private static PublicAddressProxy Strict(Func<string, IPAddress[]>? resolve = null) =>
        new(new SafeConnect((host, _) => Task.FromResult(resolve?.Invoke(host) ?? []), PublicAddress.IsPublic));

    [Theory]
    [InlineData("127.0.0.1:443")]
    [InlineData("10.1.2.3:443")]
    [InlineData("169.254.169.254:80")]
    [InlineData("[::1]:443")]
    [InlineData("internal.test:443")]
    public async Task A_host_that_is_not_public_is_refused_with_403_and_recorded(string target)
    {
        using var proxy = Strict(_ => [IPAddress.Parse("10.0.0.5")]);
        var mark = proxy.Mark;

        var status = await YouTubeMetadataTests.Connect(proxy.Port, target);

        Assert.Equal("HTTP/1.1 403 Forbidden", status);
        Assert.Single(proxy.BlockedSince(mark));
    }

    [Fact]
    public async Task A_host_with_only_an_ipv6_address_is_refused()
    {
        using var proxy = Strict(_ => [IPAddress.Parse("2606:4700::1111")]);

        Assert.Equal("HTTP/1.1 403 Forbidden", await YouTubeMetadataTests.Connect(proxy.Port, "v6.test:443"));
        Assert.StartsWith("no-ipv4-address:", proxy.BlockedSince(0)[0]);
    }

    [Theory]
    [InlineData("example.com:22")]
    [InlineData("example.com")]
    [InlineData(":443")]
    public async Task Other_ports_and_malformed_targets_are_refused(string target)
    {
        using var proxy = Strict();

        Assert.Equal("HTTP/1.1 403 Forbidden", await YouTubeMetadataTests.Connect(proxy.Port, target));
    }

    [Fact]
    public async Task A_method_other_than_connect_is_refused()
    {
        using var proxy = Strict();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET http://example.com/ HTTP/1.1\r\n\r\n"));
        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer);

        Assert.StartsWith("HTTP/1.1 405", Encoding.ASCII.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task An_allowed_host_is_tunnelled_both_ways()
    {
        // The stub resolves to a loopback echo server; this fence allows it, as Fetch:AllowPrivateAddresses does in Development.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var echo = Task.Run(async () =>
        {
            using var peer = await server.AcceptTcpClientAsync();
            var buffer = new byte[16];
            var read = await peer.GetStream().ReadAsync(buffer);
            await peer.GetStream().WriteAsync(buffer.AsMemory(0, read));
        });
        using var proxy = new PublicAddressProxy(new SafeConnect((_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]), _ => true), [((IPEndPoint)server.LocalEndpoint).Port]);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT stub.test:{((IPEndPoint)server.LocalEndpoint).Port} HTTP/1.1\r\n\r\nping"));

        var all = new StringBuilder();
        var buffer = new byte[256];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!all.ToString().EndsWith("ping"))
        {
            all.Append(Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer, timeout.Token)));
        }

        await echo;
        Assert.StartsWith("HTTP/1.1 200 Connection Established", all.ToString());
        Assert.Empty(proxy.BlockedSince(0));
    }
}
