using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>D129: the worker with media on, with and without its speech model.</summary>
public sealed class WorkerMediaTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory().FullName;

    private string Model => Path.Combine(folder, "ggml-small.bin");

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private IHost Build(bool mediaEnabled = true)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory",
            ["Queue:Provider"] = "InMemory",
            ["Worker:PollInterval"] = "00:00:00.050",
            ["Media:Enabled"] = mediaEnabled ? "true" : "false",
            ["Media:WhisperModelPath"] = Model,
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(new FakeClaudeCli(() => FakeClaudeCli.Success("A summary."))));
        // First in the list, so it wins the fetch step: a fake page, no network.
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHandler>(new FakeHandler(PipelineSteps.Fetch, "FakeFetch", c =>
        {
            c.Page = new FetchedPage(new Uri(c.Item.Url), "text/html", ReadabilityExtractTests.Article(ReadabilityExtractTests.ArticleText));
            return StepOutcome.Done([]);
        })));
        return builder.Build();
    }

    private static bool HasMedia(IHost host) => host.Services.GetServices<IHandler>().Any(h => h is YouTubeTranscript or PodcastTranscript);

    private static async Task<MediaStatus?> BeatAsync(IHost host)
    {
        var heartbeats = host.Services.GetRequiredService<IHeartbeatStore>();
        for (var i = 0; i < 100; i++)
        {
            if (await heartbeats.LastBeatAsync(WorkerHeartbeat.Pipeline, CancellationToken.None) is { } beat)
            {
                return beat.Media;
            }

            await Task.Delay(50);
        }

        return null;
    }

    [Theory]
    [InlineData(true, true, MediaState.Ready, true)]
    [InlineData(true, false, MediaState.Downloading, false)]
    [InlineData(false, false, MediaState.Off, false)]
    public async Task The_model_decides_whether_the_media_handlers_run(bool enabled, bool model, MediaState state, bool handlers)
    {
        if (model)
        {
            File.WriteAllText(Model, "model");
        }

        using var host = Build(enabled);
        await host.StartAsync();

        Assert.Equal(new MediaStatus(state), await BeatAsync(host));
        Assert.Equal(handlers, HasMedia(host));
        await host.StopAsync();
    }

    [Fact]
    public async Task A_failed_download_is_reported_with_its_reason()
    {
        File.WriteAllText(Model + ".failed", "not enough free disk space for the model: 500 MB free, 1024 MB needed\n");

        using var host = Build();
        await host.StartAsync();

        Assert.Equal(new MediaStatus(MediaState.Failed, "not enough free disk space for the model: 500 MB free, 1024 MB needed"), await BeatAsync(host));
        await host.StopAsync();
    }

    [Fact]
    public async Task Without_the_model_pages_are_processed_and_the_worker_stops_when_the_model_arrives()
    {
        using var host = Build();
        var store = host.Services.GetRequiredService<ICaptureStore>();
        var capture = new CaptureService(store, host.Services.GetRequiredService<IProcessingQueue>(), TimeProvider.System, NullLogger<CaptureService>.Instance);
        var id = Guid.NewGuid().ToString();
        await capture.CaptureAsync(new CaptureRequest(2, id, "https://example.com/a", null, null, null, "2026-11-29T10:00:00Z", "test/1"), new ItemOwner("test", "test"), CancellationToken.None);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        await host.StartAsync();

        var status = "";
        for (var i = 0; i < 200 && status != "summarised"; i++)
        {
            await Task.Delay(50);
            status = (await store.GetAsync(id, CancellationToken.None))!.Status;
        }

        Assert.Equal("summarised", status);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);

        File.WriteAllText(Model, "model");
        var stopping = new TaskCompletionSource();
        using var registration = lifetime.ApplicationStopping.Register(stopping.SetResult);
        await stopping.Task.WaitAsync(MediaModelWatcher.Interval * 4);
        await host.StopAsync();
    }
}
