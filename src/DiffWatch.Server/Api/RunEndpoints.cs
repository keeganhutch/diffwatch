using DiffWatch.Server.Data;
using DiffWatch.Shared.Enums;
using Microsoft.EntityFrameworkCore;

namespace DiffWatch.Server.Api;

public static class RunEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    public static IEndpointRouteBuilder MapRunEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/watches/{id:guid}/runs", ListRunsForWatchAsync);
        app.MapGet("/api/runs/{id:guid}", GetRunAsync);

        return app;
    }

    private static async Task<IResult> ListRunsForWatchAsync(
        Guid id,
        int? limit,
        int? offset,
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        CancellationToken ct)
    {
        var effectiveLimit = limit ?? DefaultLimit;
        var effectiveOffset = offset ?? 0;

        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (effectiveLimit < 1 || effectiveLimit > MaxLimit)
        {
            errors["limit"] = [$"Limit must be between 1 and {MaxLimit}."];
        }

        if (effectiveOffset < 0)
        {
            errors["offset"] = ["Offset must be 0 or greater."];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var watchExists = await db.Watches.AsNoTracking().AnyAsync(w => w.Id == id, ct);
        if (!watchExists)
        {
            return Results.NotFound();
        }

        var runs = await db.CheckRuns
            .AsNoTracking()
            .Where(r => r.WatchId == id)
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Skip(effectiveOffset)
            .Take(effectiveLimit)
            .ToListAsync(ct);

        return Results.Ok(runs.Select(EndpointMappings.ToSummaryDto).ToList());
    }

    private static async Task<IResult> GetRunAsync(
        Guid id,
        IDbContextFactory<DiffWatchDbContext> dbFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var run = await db.CheckRuns
            .AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == id, ct);

        if (run is null)
        {
            return Results.NotFound();
        }

        // resolve the most recent prior run that kept a snapshot (skipping unchanged runs)
        string? previousSnapshotPath = null;
        if (run.Status != CheckRunStatus.Baseline)
        {
            previousSnapshotPath = await db.CheckRuns
                .AsNoTracking()
                .Where(r => r.WatchId == run.WatchId
                            && (r.CreatedAt < run.CreatedAt || (r.CreatedAt == run.CreatedAt && r.Id != run.Id))
                            && r.SnapshotPath != null
                            && (r.Status == CheckRunStatus.Baseline
                                || r.Status == CheckRunStatus.Changed
                                || r.Status == CheckRunStatus.ChangedFiltered))
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .Select(r => r.SnapshotPath)
                .FirstOrDefaultAsync(ct);
        }

        return Results.Ok(EndpointMappings.ToDetailDto(run, previousSnapshotPath));
    }
}
