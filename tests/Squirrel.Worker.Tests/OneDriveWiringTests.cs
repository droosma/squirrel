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
}
