using DiffWatch.Server.Services.Ai;
using DiffWatch.Server.Services.Alerting;
using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Api;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Server.Services.Workers;
using DiffWatch.Shared.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.Services.AddDiffWatchOptions(builder.Configuration);
builder.Services.AddDiffWatchCapture();
builder.Services.AddDiffWatchStorage();
builder.Services.AddDiffWatchDiff();
builder.Services.AddDiffWatchAi();
builder.Services.AddDiffWatchAlerting();
builder.Services.AddDiffWatchWorkers();
builder.Services.AddDbContextFactory<DiffWatchDbContext>((sp, options) =>
{
    var dbOptions = sp.GetRequiredService<IOptions<DatabaseOptions>>().Value;
    options.UseNpgsql(dbOptions.Default);
});
// register a scoped DbContext so HTTP endpoints can inject it directly
builder.Services.AddScoped(sp =>
    sp.GetRequiredService<IDbContextFactory<DiffWatchDbContext>>().CreateDbContext());
builder.Services.AddSingleton<IWorkerLeaseStore, WorkerLeaseStore>();
builder.Services.AddHostedService<DatabaseMigrationHostedService>();
builder.Services.AddSignalR();

var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    app.UseWebAssemblyDebugging();
}
app.MapStaticAssets();

// initial healthcheck to check if app setup correctly
app.MapGet("/api/health", async (DiffWatchDbContext db, CancellationToken ct) =>
{
    try
    {
        var connected = await db.Database.CanConnectAsync(ct);
        if (connected)
        {
            return Results.Ok(new { status = "ok", database = "connected", utc = DateTime.UtcNow });
        }
    }
    catch
    {
        // fall through to unhealthy response.
    }
    return Results.Json(
        new { status = "unhealthy", database = "disconnected", utc = DateTime.UtcNow },
        statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapPreviewEndpoints();
app.MapWatchEndpoints();
app.MapRunEndpoints();
app.MapArtifactEndpoints();
app.MapSettingsEndpoints();

app.MapHub<WatchUpdatesHub>(WatchUpdateEventNames.HubPath);
app.MapFallbackToFile("index.html");

await app.RunAsync();
