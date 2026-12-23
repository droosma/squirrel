using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Squirrel.Adapters;
using Squirrel.Core;

var builder = FunctionsApplication.CreateBuilder(args);

// Clients are created on first use, so the host starts without connection strings.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ICaptureStore>(sp => new CosmosCaptureStore(AdapterConfiguration.CosmosContainer(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton<IProcessingQueue>(sp => AdapterConfiguration.StorageProcessingQueue(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<CaptureService>();
builder.Services.AddSingleton<CaptureEndpoints>();
builder.Services.AddSingleton<IAccessPolicy>(sp => AllowList.Parse(sp.GetRequiredService<IConfiguration>()["Auth:AllowedUsers"]));
// The instance owner for the read-time rule on items with no owner (D98, D99, D101); the shared endpoint code scopes its reads by it.
builder.Services.AddSingleton(sp => OwnerPolicy.FromConfiguration(sp.GetRequiredService<IConfiguration>()["Auth:Owner"], sp.GetRequiredService<IConfiguration>()["Knowledge:Owner"]));

builder.Services.AddSingleton(sp => ExtensionOrigins.Parse(sp.GetRequiredService<IConfiguration>()["Auth:ExtensionOrigins"]));

var app = builder.Build();

// D98, D101: with neither instance-owner setting, items stored without an owner are visible to nobody. The operator must notice (contract v8, "Items stored before v8").
InstanceOwnerNotice.WarnIfNoInstanceOwner(app.Services.GetRequiredService<OwnerPolicy>(),
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Squirrel.Api"));

app.Run();
