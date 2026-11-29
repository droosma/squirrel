using Squirrel.Adapters;
using Squirrel.Worker;

// The pipeline worker (D5): same Store, Queue and Postgres keys as the web host. Run: dotnet run --project src/Squirrel.Worker --launch-profile postgres
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSquirrelStorage(builder.Configuration);
builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
builder.Build().Run();
