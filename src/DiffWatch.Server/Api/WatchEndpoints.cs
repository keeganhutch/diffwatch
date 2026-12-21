using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DiffWatch.Server.Api;

public static class WatchEndpoints
{
    public static IEndpointRouteBuilder MapWatchEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/watches");

        group.MapGet("/", ListWatchesAsync);
        group.MapGet("/{id:guid}", GetWatchAsync);
        group.MapPost("/", CreateWatchAsync);
        group.MapPut("/{id:guid}", UpdateWatchAsync);
        group.MapDelete("/{id:guid}", DeleteWatchAsync);

        MapWatchAction(group, "/{id:guid}/check-now", "check_queued", (w, now) => w.ManualTriggerRequestedAt = now);
        MapWatchAction(group, "/{id:guid}/pause", "paused", (w, _) => w.Enabled = false);
        MapWatchAction(group, "/{id:guid}/resume", "resumed", (w, now) =>
        {
            w.Enabled = true;
            w.ConsecutiveFailures = 0;
            if (w.NextRunAt > now)
            {
                w.NextRunAt = now;
            }
        });
        MapWatchAction(group, "/{id:guid}/reset-baseline", "baseline_reset", ResetBaseline);

        return app;
    }

    private static void MapWatchAction(
        RouteGroupBuilder group,
        string pattern,
        string reason,
        Action<Watch, DateTimeOffset> mutate) =>
        group.MapPost(pattern, (
            Guid id,
            IDbContextFactory<DiffWatchDbContext> dbFactory,
            TimeProvider timeProvider,
            IHubContext<WatchUpdatesHub, IWatchUpdatesClient> hubContext,
            CancellationToken ct) =>
            MutateWatchAsync(id, reason, mutate, dbFactory, timeProvider, hubContext, ct));

    private static async Task<IResult> ListWatchesAsync(
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var items = await db.Watches
            .AsNoTracking()
            .OrderByDescending(w => w.CreatedAt)
            .ThenBy(w => w.Id)
            .Select(w => new
            {
                Watch = w,
                LatestRun = w.CheckRuns
                    .OrderByDescending(r => r.CreatedAt)
                    .ThenByDescending(r => r.Id)
                    .FirstOrDefault()
            })
            .ToListAsync(ct);

        return Results.Ok(items.Select(x => EndpointMappings.ToSummaryDto(x.Watch, x.LatestRun, now)).ToList());
    }

    private static async Task<IResult> GetWatchAsync(
        Guid id,
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var watch = await db.Watches
            .AsNoTracking()
            .SingleOrDefaultAsync(w => w.Id == id, ct);

        return watch is null
            ? Results.NotFound()
            : Results.Ok(EndpointMappings.ToDetailDto(watch, now));
    }

    private static async Task<IResult> CreateWatchAsync(
        CreateWatchRequest request,
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        IOptions<RuntimeOptions> runtimeOptions,
        TimeProvider timeProvider,
        IHubContext<WatchUpdatesHub, IWatchUpdatesClient> hubContext,
        CancellationToken ct)
    {
        var validationErrors = EndpointMappings.ValidateWatch(request, runtimeOptions.Value);
        if (validationErrors.Count > 0)
        {
            return Results.ValidationProblem(validationErrors);
        }

        var now = timeProvider.GetUtcNow();
        var watch = new Watch
        {
            Id = Guid.NewGuid(),
            NextRunAt = now.AddMinutes(request.IntervalMinutes),
            CreatedAt = now,
            UpdatedAt = now
        };
        ApplyRequest(watch, request);
        ResetBaseline(watch, now);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.Watches.Add(watch);
        await db.SaveChangesAsync(ct);

        await BroadcastWatchUpdatedAsync(hubContext, watch, null, "created", now);
        return Results.Created($"/api/watches/{watch.Id:D}", EndpointMappings.ToDetailDto(watch, now));
    }

    private static async Task<IResult> UpdateWatchAsync(
        Guid id,
        UpdateWatchRequest request,
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        IOptions<RuntimeOptions> runtimeOptions,
        TimeProvider timeProvider,
        IHubContext<WatchUpdatesHub, IWatchUpdatesClient> hubContext,
        CancellationToken ct)
    {
        var validationErrors = EndpointMappings.ValidateWatch(request, runtimeOptions.Value);
        if (validationErrors.Count > 0)
        {
            return Results.ValidationProblem(validationErrors);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var watch = await db.Watches.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (watch is null)
        {
            return Results.NotFound();
        }

        // changing URL, selector mode, crop box, or CSS selector invalidates the pinned baseline
        var normalizedUrl = request.Url.Trim();
        var normalizedCssSelector = request.SelectorMode == SelectorMode.Css
            ? request.CssSelector!.Trim()
            : null;
        var targetChanged =
            !string.Equals(watch.Url, normalizedUrl, StringComparison.Ordinal)
            || watch.SelectorMode != request.SelectorMode
            || (request.SelectorMode == SelectorMode.Box
                && (watch.CropX != request.CropX
                    || watch.CropY != request.CropY
                    || watch.CropW != request.CropW
                    || watch.CropH != request.CropH))
            || (request.SelectorMode == SelectorMode.Css
                && !string.Equals(watch.CssSelector, normalizedCssSelector, StringComparison.Ordinal));

        var now = timeProvider.GetUtcNow();
        ApplyRequest(watch, request);
        watch.UpdatedAt = now;

        var maxNextRunAt = now.AddMinutes(request.IntervalMinutes);
        if (watch.NextRunAt > maxNextRunAt)
        {
            watch.NextRunAt = maxNextRunAt;
        }

        if (targetChanged)
        {
            ResetBaseline(watch, now);
        }

        await db.SaveChangesAsync(ct);

        var latestRun = await LoadLatestRunAsync(db, watch.Id, ct);
        await BroadcastWatchUpdatedAsync(hubContext, watch, latestRun, "updated", now);
        return Results.Ok(EndpointMappings.ToDetailDto(watch, now));
    }

    private static async Task<IResult> DeleteWatchAsync(
        Guid id,
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        ISnapshotStore snapshotStore,
        TimeProvider timeProvider,
        IHubContext<WatchUpdatesHub, IWatchUpdatesClient> hubContext,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var watch = await db.Watches.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (watch is null)
        {
            return Results.NotFound();
        }

        var runPaths = await db.CheckRuns
            .AsNoTracking()
            .Where(r => r.WatchId == id)
            .Select(r => new { r.SnapshotPath, r.DiffImagePath })
            .ToListAsync(ct);

        var pathsToDelete = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(watch.BaselineSnapshotPath))
        {
            pathsToDelete.Add(watch.BaselineSnapshotPath);
        }

        foreach (var run in runPaths)
        {
            if (!string.IsNullOrWhiteSpace(run.SnapshotPath))
            {
                pathsToDelete.Add(run.SnapshotPath);
            }

            if (!string.IsNullOrWhiteSpace(run.DiffImagePath))
            {
                pathsToDelete.Add(run.DiffImagePath);
            }
        }

        db.Watches.Remove(watch);
        await db.SaveChangesAsync(ct);

        // delete disk artifacts only after the DB cascade delete commits
        var logger = loggerFactory.CreateLogger(typeof(WatchEndpoints).FullName!);
        foreach (var relativePath in pathsToDelete)
        {
            try
            {
                await snapshotStore.DeleteIfExistsAsync(relativePath, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to delete artifact '{RelativePath}' while deleting watch {WatchId}.", relativePath, id);
            }
        }

        await hubContext.Clients.All.WatchUpdated(new WatchUpdatedEvent(id, "deleted", null, timeProvider.GetUtcNow()));
        return Results.NoContent();
    }

    private static async Task<IResult> MutateWatchAsync(
        Guid id,
        string reason,
        Action<Watch, DateTimeOffset> mutate,
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        TimeProvider timeProvider,
        IHubContext<WatchUpdatesHub, IWatchUpdatesClient> hubContext,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var watch = await db.Watches.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (watch is null)
        {
            return Results.NotFound();
        }

        var now = timeProvider.GetUtcNow();
        mutate(watch, now);
        watch.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        var latestRun = await LoadLatestRunAsync(db, watch.Id, ct);
        await BroadcastWatchUpdatedAsync(hubContext, watch, latestRun, reason, now);
        return Results.Ok(EndpointMappings.ToDetailDto(watch, now));
    }

    private static void ApplyRequest(Watch watch, WatchWriteRequest request)
    {
        watch.Name = request.Name.Trim();
        watch.Url = request.Url.Trim();
        watch.SelectorMode = request.SelectorMode;
        watch.CropX = request.SelectorMode == SelectorMode.Box ? request.CropX : null;
        watch.CropY = request.SelectorMode == SelectorMode.Box ? request.CropY : null;
        watch.CropW = request.SelectorMode == SelectorMode.Box ? request.CropW : null;
        watch.CropH = request.SelectorMode == SelectorMode.Box ? request.CropH : null;
        watch.CssSelector = request.SelectorMode == SelectorMode.Css ? request.CssSelector!.Trim() : null;
        watch.SettleDelayMs = request.SettleDelayMs;
        watch.PixelThresholdPercent = request.PixelThresholdPercent;
        watch.Enabled = request.Enabled;
        watch.IntervalMinutes = request.IntervalMinutes;
        watch.AiPrompt = EndpointMappings.NormalizeOptionalText(request.AiPrompt);
        watch.RecipientEmailOverride = EndpointMappings.NormalizeOptionalText(request.RecipientEmailOverride);
    }

    private static void ResetBaseline(Watch watch, DateTimeOffset now)
    {
        watch.BaselineRunId = null;
        watch.BaselineSnapshotPath = null;
        watch.BaselineText = null;
        watch.ConsecutiveFailures = 0;
        watch.ManualTriggerRequestedAt = now;
    }

    private static Task BroadcastWatchUpdatedAsync(
        IHubContext<WatchUpdatesHub, IWatchUpdatesClient> hubContext,
        Watch watch,
        CheckRun? latestRun,
        string reason,
        DateTimeOffset now) =>
        hubContext.Clients.All.WatchUpdated(
            new WatchUpdatedEvent(watch.Id, reason, EndpointMappings.ToSummaryDto(watch, latestRun, now), now));

    private static Task<CheckRun?> LoadLatestRunAsync(DiffWatchDbContext db, Guid watchId, CancellationToken ct) =>
        db.CheckRuns
            .AsNoTracking()
            .Where(r => r.WatchId == watchId)
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
}
