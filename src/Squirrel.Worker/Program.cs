using Squirrel.Adapters;
using Squirrel.Worker;

if (args is ["try", .. var rest])
{
    return await TryCommand.RunProcessAsync(rest);
}

// The pipeline worker (D5): same Store, Queue and Postgres keys as the web host. Run: dotnet run --project src/Squirrel.Worker --launch-profile postgres
var builder = Host.CreateApplicationBuilder(args);
// Before any registration reads the configuration: a stored setting wins over every other source (D118).
await builder.Configuration.AddStoredSettingsAsync(CancellationToken.None);
builder.Services.AddSquirrelStorage(builder.Configuration);
builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
// A settings change restarts the worker between jobs (D120).
builder.Services.AddSettingsWatcher(builder.Configuration, sp => sp.GetRequiredService<PipelineWorker>().DrainAsync);
var host = builder.Build();
builder.Configuration.LogStoredSettingsWarnings(host.Services.GetRequiredService<ILogger<Program>>());
host.Run();
return 0;
