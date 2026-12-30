using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Shared.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DiffWatch.Server.Services.Workers;

public sealed record CleanupPassResult(
    int PrunedPreviews,
    int PrunedRetentionFiles,
    int DeletedOrphanFiles);

// periodically prunes expired previews, enforces changed-run retention, and deletes orphaned snapshot files
public sealed class SnapshotCleanupWorker(
    IDbContextFactory<DiffWatchDbContext> dbFactory,
    ISnapshotStore snapshotStore,
    IPreviewCache previewCache,
    TimeProvider timeProvider,
    ILogger<SnapshotCleanupWorker> logger) : BackgroundService
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DefaultOrphanGracePeriod = TimeSpan.FromMinutes(5);

    public async Task<CleanupPassResult> RunCleanupPassAsync(CancellationToken cancellationToken)
    {
        var prunedPreviews = previewCache.PruneExpired();
        var prunedRetentionFiles = await PruneOldChangedRunsAsync(cancellationToken);
        var deletedOrphanFiles = await DeleteOrphanedFilesAsync(cancellationToken);

        if (prunedPreviews > 0 || prunedRetentionFiles > 0 || deletedOrphanFiles > 0)
        {
            logger.LogInformation(
                "Cleanup pass completed: prunedPreviews={PrunedPreviews}, prunedRetentionFiles={PrunedRetentionFiles}, deletedOrphanFiles={DeletedOrphanFiles}.",
                prunedPreviews, prunedRetentionFiles, deletedOrphanFiles);
        }

        return new CleanupPassResult(prunedPreviews, prunedRetentionFiles, deletedOrphanFiles);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("SnapshotCleanupWorker started (poll={PollMs}ms).", (int)DefaultPollInterval.TotalMilliseconds);

        using var timer = new PeriodicTimer(DefaultPollInterval);
        try
        {
            do
            {
                try
                {
                    await RunCleanupPassAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // keep the cleanup loop alive across transient DB or filesystem errors
                    logger.LogError(ex, "SnapshotCleanupWorker failed during cleanup pass.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
        finally
        {
            logger.LogInformation("SnapshotCleanupWorker stopped.");
        }
    }

    // keeps the newest RetentionChangedRuns changed runs per watch and always preserves active baselines
    private async Task<int> PruneOldChangedRunsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        var watches = await db.Watches
            .AsNoTracking()
            .Select(w => new { w.Id, w.BaselineRunId, w.BaselineSnapshotPath })
            .ToListAsync(cancellationToken);

        var pathsToDelete = new HashSet<string>(StringComparer.Ordinal);

        foreach (var watch in watches)
        {
            var oldRuns = await db.CheckRuns
                .Where(r => r.WatchId == watch.Id
                            && (r.Status == CheckRunStatus.Changed || r.Status == CheckRunStatus.ChangedFiltered)
                            && (r.SnapshotPath != null || r.DiffImagePath != null))
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .Skip(RuntimeOptions.RetentionChangedRuns)
                .ToListAsync(cancellationToken);

            foreach (var run in oldRuns)
            {
                var isActiveBaseline =
                    watch.BaselineRunId == run.Id
                    || string.Equals(run.SnapshotPath, watch.BaselineSnapshotPath, StringComparison.Ordinal);

                if (!isActiveBaseline && !string.IsNullOrWhiteSpace(run.SnapshotPath))
                {
                    pathsToDelete.Add(run.SnapshotPath);
                    run.SnapshotPath = null;
                }

                if (!string.IsNullOrWhiteSpace(run.DiffImagePath))
                {
                    pathsToDelete.Add(run.DiffImagePath);
                    run.DiffImagePath = null;
                }
            }
        }

        if (pathsToDelete.Count == 0)
        {
            return 0;
        }

        // clear DB references before deleting files so the DB never points to deleted artifacts
        await db.SaveChangesAsync(cancellationToken);

        var deletedCount = 0;
        foreach (var relativePath in pathsToDelete)
        {
            if (DeleteStoredFileSafely(relativePath, "retention"))
            {
                deletedCount++;
            }
        }

        return deletedCount;
    }

    // removes unreferenced files older than the grace window so in-flight write batches are never touched
    private async Task<int> DeleteOrphanedFilesAsync(CancellationToken cancellationToken)
    {
        HashSet<string> referencedPaths;

        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var baselinePaths = await db.Watches
                .AsNoTracking()
                .Where(w => w.BaselineSnapshotPath != null)
                .Select(w => w.BaselineSnapshotPath!)
                .ToListAsync(cancellationToken);

            referencedPaths = new HashSet<string>(baselinePaths, StringComparer.Ordinal);

            var runPaths = await db.CheckRuns
                .AsNoTracking()
                .Where(r => r.SnapshotPath != null || r.DiffImagePath != null)
                .Select(r => new { r.SnapshotPath, r.DiffImagePath })
                .ToListAsync(cancellationToken);

            foreach (var run in runPaths)
            {
                if (run.SnapshotPath is not null)
                {
                    referencedPaths.Add(run.SnapshotPath);
                }

                if (run.DiffImagePath is not null)
                {
                    referencedPaths.Add(run.DiffImagePath);
                }
            }
        }

        var orphanCutoff = timeProvider.GetUtcNow() - DefaultOrphanGracePeriod;
        var deletedCount = 0;

        foreach (var relativePath in snapshotStore.EnumerateStoredRelativePaths(modifiedBeforeUtc: orphanCutoff))
        {
            if (referencedPaths.Contains(relativePath))
            {
                continue;
            }

            if (DeleteStoredFileSafely(relativePath, "orphan"))
            {
                deletedCount++;
            }
        }

        return deletedCount;
    }

    private bool DeleteStoredFileSafely(string relativePath, string reason)
    {
        try
        {
            return snapshotStore.DeleteIfExists(relativePath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete {Reason} snapshot file '{RelativePath}'.", reason, relativePath);
            return false;
        }
    }
}
