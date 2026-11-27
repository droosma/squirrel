using Azure.Storage.Queues;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Api;
using Squirrel.Core;

var builder = FunctionsApplication.CreateBuilder(args);

// Clients are created on first use, so the host starts without connection strings.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new CosmosClient(
    Required(sp, "Cosmos:ConnectionString"),
    CosmosCaptureStore.ClientOptions(sp.GetRequiredService<IConfiguration>()["Cosmos:ConnectionMode"])));
builder.Services.AddSingleton<ICaptureStore>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var container = sp.GetRequiredService<CosmosClient>().GetContainer(
        config["Cosmos:DatabaseName"] ?? "squirrel",
        config["Cosmos:ContainerName"] ?? "items");
    return new CosmosCaptureStore(container);
});
builder.Services.AddSingleton<IProcessingQueue>(sp => new StorageProcessingQueue(new QueueClient(
    Required(sp, "Storage:ConnectionString"),
    sp.GetRequiredService<IConfiguration>()["Storage:QueueName"] ?? "captures",
    new QueueClientOptions { MessageEncoding = QueueMessageEncoding.None })));
builder.Services.AddSingleton<CaptureService>();
builder.Services.AddSingleton(sp => AllowList.Parse(sp.GetRequiredService<IConfiguration>()["Auth:AllowedUsers"]));

builder.Build().Run();

static string Required(IServiceProvider sp, string key) =>
    sp.GetRequiredService<IConfiguration>()[key] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configuration value '{key}' is missing.");
