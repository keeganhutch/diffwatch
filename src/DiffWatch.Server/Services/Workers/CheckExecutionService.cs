using System.Diagnostics;
using DiffWatch.Server.Api;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Server.Services.Ai;
using DiffWatch.Server.Services.Alerting;
using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DiffWatch.Server.Services.Workers;

public interface ICheckExecutionService
{
    Task ExecuteCheckAsync(Guid watchId, CancellationToken cancellationToken = default);
}

// executes a single claimed watch end-to-end: capture, diff, optional AI eval, atomic save, and SignalR broadcast
public sealed class CheckExecutionService(
    IDbContextFactory<DiffWatchDbContext> dbFactory,
    IPageCaptureService captureService,
    IDualDiffEngine dualDiffEngine,
    IDiffEvaluator diffEvaluator,
    ISnapshotStore snapshotStore,
    IHubContext<WatchUpdatesHub, IWatchUpdatesClient> hubContext,
    IOptions<SmtpOptions> smtpOptions,
    TimeProvider timeProvider,
    ILogger<CheckExecutionService> logger,
    TimeSpan? captureRetryDelay = null) : ICheckExecutionService
{
    public const int MaxCaptureAttempts = 3; // 1 initial attempt + 2 retries
    private static readonly TimeSpan DefaultCaptureRetryDelay = TimeSpan.FromSeconds(2);
    private readonly TimeSpan _captureRetryDelay = captureRetryDelay ?? DefaultCaptureRetryDelay;

    public async Task ExecuteCheckAsync(Guid watchId, CancellationToken cancellationToken = default)
    {
        Watch? initialWatch;
        await using (var readDb = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            initialWatch = await readDb.Watches
                .AsNoTracking()
                .SingleOrDefaultAsync(w => w.Id == watchId, cancellationToken);
        }

        if (initialWatch is null)
        {
            logger.LogDebug("Watch {WatchId} no longer exists; skipping check execution.", watchId);
            return;
        }

        var startedAt = timeProvider.GetUtcNow();
        var stopwatch = Stopwatch.StartNew();
        var claimedManualTriggerAt = initialWatch.ManualTriggerRequestedAt;

        await BroadcastCheckStartedSafelyAsync(initialWatch.Id, initialWatch.Name, startedAt);

        var (capture, errorMessage) = await CaptureWithRetriesAsync(BuildCaptureRequest(initialWatch), watchId, cancellationToken);
        if (capture is null)
        {
            await PersistFailureAndBroadcastAsync(watchId, errorMessage ?? "Capture failed.", claimedManualTriggerAt, (int)stopwatch.ElapsedMilliseconds, cancellationToken);
            return;
        }

        // capture is done, so Playwright's browser context and concurrency slot are already released before diff/AI run
        var isInitialBaseline = initialWatch.BaselineRunId is null || string.IsNullOrWhiteSpace(initialWatch.BaselineSnapshotPath);
        byte[]? baselinePng = null;
        if (!isInitialBaseline)
        {
            baselinePng = await ReadSnapshotBytesAsync(initialWatch.BaselineSnapshotPath!, cancellationToken);
            if (baselinePng is null)
            {
                // self-heal if a baseline file was deleted externally instead of failing forever
                logger.LogWarning("Baseline snapshot '{BaselinePath}' for watch {WatchId} was missing on disk; re-baselining.", initialWatch.BaselineSnapshotPath, watchId);
                isInitialBaseline = true;
            }
        }

        DualDiffResult? diffResult = null;
        DiffEvalResult? evalResult = null;
        BaselineDecision decision;

        if (isInitialBaseline)
        {
            decision = dualDiffEngine.ResolveRunOutcome(isInitialBaseline: true, isChanged: false);
        }
        else
        {
            diffResult = dualDiffEngine.Evaluate(new DualDiffRequest(
                baselinePng!, capture.ScreenshotPng, initialWatch.BaselineText, capture.ExtractedText, initialWatch.PixelThresholdPercent));

            if (diffResult.IsChanged)
            {
                evalResult = await diffEvaluator.EvaluateAsync(new DiffEvalRequest(
                    initialWatch.Name, initialWatch.Url, initialWatch.AiPrompt, diffResult.Pixel.DiffPercent, diffResult.Text.SummaryExcerpt, diffResult.Pixel.DiffOverlayPng),
                    cancellationToken);
            }

            decision = dualDiffEngine.ResolveRunOutcome(isInitialBaseline: false, isChanged: diffResult.IsChanged, aiShouldAlert: evalResult?.ShouldAlert);
        }

        await PersistSuccessAndBroadcastAsync(watchId, capture, diffResult, evalResult, decision, claimedManualTriggerAt, (int)stopwatch.ElapsedMilliseconds, cancellationToken);
    }

    private static CaptureRequest BuildCaptureRequest(Watch watch) =>
        watch.SelectorMode == SelectorMode.Box
            ? new CaptureRequest(watch.Url, SelectorMode.Box, new CaptureBoundingBox(watch.CropX ?? 0, watch.CropY ?? 0, watch.CropW ?? 0, watch.CropH ?? 0), SettleDelayMs: watch.SettleDelayMs)
            : new CaptureRequest(watch.Url, SelectorMode.Css, CssSelector: watch.CssSelector, SettleDelayMs: watch.SettleDelayMs);

    // retries transient capture errors up to twice; rethrows host shutdown cancellation immediately
    private async Task<(CaptureResult? Result, string? ErrorMessage)> CaptureWithRetriesAsync(
        CaptureRequest request,
        Guid watchId,
        CancellationToken cancellationToken)
    {
        var lastError = "Capture failed.";
        for (var attempt = 1; attempt <= MaxCaptureAttempts; attempt++)
        {
            try
            {
                return (await captureService.CaptureAsync(request, cancellationToken), null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ArgumentException ex)
            {
                // invalid watch config will fail identically on every retry
                logger.LogWarning(ex, "Capture configuration invalid for watch {WatchId}.", watchId);
                return (null, ex.Message);
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                if (attempt == MaxCaptureAttempts)
                {
                    logger.LogWarning(ex, "Capture failed for watch {WatchId} after {Attempts} attempts.", watchId, attempt);
                    break;
                }

                var delay = _captureRetryDelay * attempt;
                logger.LogWarning(ex, "Capture attempt {Attempt}/{MaxAttempts} failed for watch {WatchId}; retrying in {DelayMs}ms.", attempt, MaxCaptureAttempts, watchId, (int)delay.TotalMilliseconds);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken);
                }
            }
        }

        return (null, lastError);
    }

    private async Task<byte[]?> ReadSnapshotBytesAsync(string relativePath, CancellationToken cancellationToken)
    {
        await using var stream = snapshotStore.OpenRead(relativePath);
        if (stream is null)
        {
            return null;
        }

        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, cancellationToken);
        return memoryStream.ToArray();
    }

    // writes PNGs before committing the DB transaction; Dispose() removes newly written files if commit fails
    private async Task PersistSuccessAndBroadcastAsync(
        Guid watchId,
        CaptureResult capture,
        DualDiffResult? diffResult,
        DiffEvalResult? evalResult,
        BaselineDecision decision,
        DateTimeOffset? claimedManualTriggerAt,
        int durationMs,
        CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();
        var completedAt = timeProvider.GetUtcNow();
        var hasDiffChanges = diffResult is not null && diffResult.IsChanged;

        using var batch = snapshotStore.BeginWriteBatch();
        var snapshotPath = decision.ShouldKeepSnapshot
            ? await batch.SaveSnapshotAsync(watchId, runId, capture.ScreenshotPng, cancellationToken)
            : null;
        var diffImagePath = hasDiffChanges
            ? await batch.SaveDiffOverlayAsync(watchId, runId, diffResult!.Pixel.DiffOverlayPng, cancellationToken)
            : null;

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var watch = await db.Watches.SingleOrDefaultAsync(w => w.Id == watchId, cancellationToken);
        if (watch is null)
        {
            // watch was deleted while this check was running; let batch.Dispose() remove staged PNGs
            logger.LogDebug("Watch {WatchId} was deleted before check run could commit.", watchId);
            return;
        }

        var run = new CheckRun
        {
            Id = runId,
            WatchId = watchId,
            Status = decision.Status,
            PixelDiffPercent = diffResult?.Pixel.DiffPercent,
            SnapshotPath = snapshotPath,
            DiffImagePath = diffImagePath,
            ExtractedText = capture.ExtractedText,
            TextDiffJson = hasDiffChanges ? diffResult!.Text.DiffJson : null,
            AiSummary = evalResult?.Summary,
            AiShouldAlert = evalResult?.ShouldAlert,
            DurationMs = durationMs,
            CreatedAt = completedAt
        };

        // insert CheckRun first so watches.baseline_run_id and alert_deliveries.check_run_id FK targets exist
        db.CheckRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);

        if (decision.ShouldAdvanceBaseline)
        {
            watch.BaselineRunId = run.Id;
            watch.BaselineSnapshotPath = snapshotPath;
            watch.BaselineText = capture.ExtractedText;
        }

        watch.ConsecutiveFailures = 0;
        ReleaseScheduleAndLease(watch, claimedManualTriggerAt, completedAt);

        if (decision.ShouldEnqueueAlert)
        {
            db.AlertDeliveries.Add(CreatePendingAlert(watch, run.Id, AlertType.Change, completedAt));
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        batch.Keep();

        await BroadcastCompletedSafelyAsync(watch, run, completedAt);
    }

    private async Task PersistFailureAndBroadcastAsync(
        Guid watchId,
        string errorMessage,
        DateTimeOffset? claimedManualTriggerAt,
        int durationMs,
        CancellationToken cancellationToken)
    {
        var completedAt = timeProvider.GetUtcNow();

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var watch = await db.Watches.SingleOrDefaultAsync(w => w.Id == watchId, cancellationToken);
        if (watch is null)
        {
            logger.LogDebug("Watch {WatchId} was deleted before failure run could commit.", watchId);
            return;
        }

        var failedRun = new CheckRun
        {
            Id = Guid.NewGuid(),
            WatchId = watchId,
            Status = CheckRunStatus.Failed,
            ErrorMessage = errorMessage,
            DurationMs = durationMs,
            CreatedAt = completedAt
        };

        db.CheckRuns.Add(failedRun);
        await db.SaveChangesAsync(cancellationToken);

        watch.ConsecutiveFailures += 1;
        var autoPaused = watch.Enabled && watch.ConsecutiveFailures >= EndpointMappings.AutoPauseFailureThreshold;
        if (autoPaused)
        {
            watch.Enabled = false;
            db.AlertDeliveries.Add(CreatePendingAlert(watch, failedRun.Id, AlertType.AutoPaused, completedAt));
        }

        ReleaseScheduleAndLease(watch, claimedManualTriggerAt, completedAt);

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        await BroadcastFailedSafelyAsync(watch, failedRun, autoPaused, completedAt);
    }

    private AlertDelivery CreatePendingAlert(Watch watch, Guid checkRunId, AlertType alertType, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        CheckRunId = checkRunId,
        WatchId = watch.Id,
        AlertType = alertType,
        RecipientEmail = AlertEmailComposer.ResolveRecipient(watch.RecipientEmailOverride, smtpOptions.Value),
        Status = AlertDeliveryStatus.Pending,
        AttemptCount = 0,
        NextAttemptAt = now,
        CreatedAt = now
    };

    private static void ReleaseScheduleAndLease(Watch watch, DateTimeOffset? claimedManualTriggerAt, DateTimeOffset completedAt)
    {
        watch.NextRunAt = completedAt.AddMinutes(watch.IntervalMinutes);

        // only clear manual trigger if it still matches what we claimed so a newer click isn't lost
        if (watch.ManualTriggerRequestedAt == claimedManualTriggerAt)
        {
            watch.ManualTriggerRequestedAt = null;
        }

        watch.LockedBy = null;
        watch.LeaseExpiresAt = null;
        watch.UpdatedAt = completedAt;
    }

    private async Task BroadcastCheckStartedSafelyAsync(Guid watchId, string watchName, DateTimeOffset startedAt)
    {
        try
        {
            await hubContext.Clients.All.CheckStarted(new CheckStartedEvent(watchId, watchName, startedAt));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast CheckStarted for watch {WatchId}.", watchId);
        }
    }

    private async Task BroadcastCompletedSafelyAsync(Watch watch, CheckRun run, DateTimeOffset completedAt)
    {
        try
        {
            await hubContext.Clients.All.CheckCompleted(new CheckCompletedEvent(
                watch.Id, run.Id, run.Status, run.PixelDiffPercent,
                EndpointMappings.ToArtifactUrl(run.SnapshotPath), EndpointMappings.ToArtifactUrl(run.DiffImagePath),
                run.AiSummary, run.AiShouldAlert, run.DurationMs, run.CreatedAt));

            await hubContext.Clients.All.WatchUpdated(new WatchUpdatedEvent(
                watch.Id, "check_completed", EndpointMappings.ToSummaryDto(watch, run, completedAt), completedAt));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast CheckCompleted for watch {WatchId}.", watch.Id);
        }
    }

    private async Task BroadcastFailedSafelyAsync(Watch watch, CheckRun failedRun, bool autoPaused, DateTimeOffset completedAt)
    {
        try
        {
            await hubContext.Clients.All.CheckFailed(new CheckFailedEvent(
                watch.Id, failedRun.Id, failedRun.ErrorMessage ?? "Capture failed.",
                watch.ConsecutiveFailures, autoPaused, failedRun.DurationMs, completedAt));

            await hubContext.Clients.All.WatchUpdated(new WatchUpdatedEvent(
                watch.Id, autoPaused ? "auto_paused" : "check_failed", EndpointMappings.ToSummaryDto(watch, failedRun, completedAt), completedAt));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to broadcast CheckFailed for watch {WatchId}.", watch.Id);
        }
    }
}

public static class WorkerServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchWorkers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ICheckExecutionService, CheckExecutionService>();
        services.AddHostedService<CheckSchedulerWorker>();
        services.AddHostedService<AlertDispatcherWorker>();
        return services;
    }
}
