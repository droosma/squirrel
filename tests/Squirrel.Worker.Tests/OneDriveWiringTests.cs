using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Adapters.OneDrive;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Worker.Tests;

public class OneDriveWiringTests
{
    [Fact]
    public void The_worker_reaches_microsoft_through_the_egress_rules()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory" });
        builder.Services.AddLogging();
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        using var services = builder.Services.BuildServiceProvider();

        Assert.IsType<OneDriveClient>(services.GetRequiredService<IOneDrive>());
        var handler = Assert.IsType<SocketsHttpHandler>(services.GetRequiredKeyedService<HttpMessageHandler>(OneDriveClientExtensions.HttpHandlerKey));
        Assert.IsType<SafeConnect>(handler.ConnectCallback!.Target);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
    }

    [Theory]
    [InlineData("InMemory", true)]
    [InlineData("StorageQueue", false)]
    public void The_notes_are_synced_only_with_a_queue_that_answers_questions_about_jobs(string queue, bool synced)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Provider"] = "InMemory", ["Queue:Provider"] = queue });
        builder.Services.AddLogging();
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);

        Assert.Equal(synced, builder.Services.Any(s => s.ImplementationType == typeof(VaultSyncSchedule)));
        Assert.Equal(synced, builder.Services.Any(s => s.ImplementationType == typeof(VaultSyncJob)));
    }

    [Fact]
    public async Task The_worker_queues_the_notes_of_each_connected_user_once_and_runs_the_job()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        using var folder = new TempFolder("onedrive");
        var key = folder.At("settings.key");
        await File.WriteAllBytesAsync(key, new byte[32]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory", ["Settings:KeyFile"] = key,
        });
        builder.Services.AddLogging();
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        await using var services = builder.Services.BuildServiceProvider();
        var store = services.GetRequiredService<IVaultStore>();
        var ct = CancellationToken.None;
        var ok = new ItemOwner("github", "1");
        var refused = new ItemOwner("github", "2");
        foreach (var owner in new[] { ok, refused })
        {
            Assert.True(await store.SignInAsync(owner, "account", "", "token", DateTimeOffset.UtcNow, ct));
        }

        await store.SaveRunAsync((await store.GetConnectionAsync(refused, ct))!,
            new VaultRunResult(VaultTrouble.Refused, null, null, null, null, 0), ct);
        var schedule = Assert.Single(services.GetServices<IHostedService>().OfType<VaultSyncSchedule>());

        await schedule.CheckAsync(ct);
        await schedule.CheckAsync(ct);

        var queue = services.GetRequiredService<InMemoryProcessingQueue>();
        Assert.Equal(JobKinds.VaultSyncMessage(ok), Assert.Single(queue.Messages));
        Assert.Contains(services.GetServices<IKindJob>(), j => j is VaultSyncJob);
    }
}
