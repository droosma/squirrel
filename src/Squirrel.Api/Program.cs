using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squirrel.Adapters;
using Squirrel.Core;

var builder = FunctionsApplication.CreateBuilder(args);

// Clients are created on first use, so the host starts without connection strings.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ICaptureStore>(sp => new CosmosCaptureStore(AdapterConfiguration.CosmosContainer(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton<IProcessingQueue>(sp => AdapterConfiguration.StorageProcessingQueue(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<CaptureService>();
builder.Services.AddSingleton<CaptureEndpoints>();
builder.Services.AddSingleton(sp => AllowList.Parse(sp.GetRequiredService<IConfiguration>()["Auth:AllowedUsers"]));

builder.Services.AddSingleton(sp => ExtensionOrigins.Parse(sp.GetRequiredService<IConfiguration>()["Auth:ExtensionOrigins"]));

builder.Build().Run();
