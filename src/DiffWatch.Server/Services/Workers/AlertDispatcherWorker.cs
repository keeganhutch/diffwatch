using DiffWatch.Server.Data;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Server.Services.Alerting;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Shared.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DiffWatch.Server.Services.Workers;

// polls the alert_deliveries outbox via SKIP LOCKED and sends emails with exponential backoff
public sealed class AlertDispatcherWorker(
    IWorkerLeaseStore leaseStore,
    IDbContextFactory<DiffWatchDbContext> dbFactory,
    ISnapshotStore snapshotStore,
    IEmailSender emailSender,
    TimeProvider timeProvider,
    ILogger<AlertDispatcherWorker> logger,
    TimeSpan? pollInterval = null,
    TimeSpan? claimLockDuration = null,
    TimeSpan? baseRetryDelay = null) : BackgroundService
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultClaimLockDuration = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan DefaultBaseRetryDelay = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _pollInterval = pollInterval ?? DefaultPollInterval;
    private readonly TimeSpan _claimLockDuration = claimLockDuration ?? DefaultClaimLockDuration;
    private readonly TimeSpan _baseRetryDelay = baseRetryDelay ?? DefaultBaseRetryDelay;

    public TimeSpan CalculateBackoffDelay(int attemptCount)
    {
        var multiplier = 1 << Math.Clamp(attemptCount - 1, 0, 10);
        return _baseRetryDelay * multiplier;
    }

    // claims and processes a single due outbox alert; returns false when no alert is due
    public async Task<bool> ProcessNextDueAlertAsync(CancellationToken cancellationToken)
    {
        // ClaimNextDueAlertAsync atomically bumps attempt_count and pushes next_attempt_at forward as a lease
        var alertId = await leaseStore.ClaimNextDueAlertAsync(
            _claimLockDuration, timeProvider.GetUtcNow(), cancellationToken);
        if (!alertId.HasValue)
        {
            return false;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var alert = await db.AlertDeliveries
            .Include(a => a.Watch)
            .Include(a => a.CheckRun)
            .SingleOrDefaultAsync(a => a.Id == alertId.Value, cancellationToken);

        if (alert is null)
        {
            logger.LogDebug("Claimed alert {AlertId} no longer exists; skipping.", alertId.Value);
            return true;
        }

        try
        {
            await SendAlertEmailAsync(alert, cancellationToken);

            alert.Status = AlertDeliveryStatus.Sent;
            alert.SentAt = timeProvider.GetUtcNow();
            alert.LastError = null;

            logger.LogInformation(
                "Sent {AlertType} alert {AlertId} for watch {WatchId} on attempt {AttemptCount}.",
                alert.AlertType, alert.Id, alert.WatchId, alert.AttemptCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // leave the alert pending so it retries after restart once the claim lock expires
            throw;
        }
        catch (Exception ex)
        {
            alert.LastError = ex.Message;
            if (alert.AttemptCount >= MaxAttempts)
            {
                alert.Status = AlertDeliveryStatus.Failed;
                logger.LogError(
                    ex,
                    "Alert {AlertId} for watch {WatchId} permanently failed after {AttemptCount} attempts.",
                    alert.Id, alert.WatchId, alert.AttemptCount);
            }
            else
            {
                var delay = CalculateBackoffDelay(alert.AttemptCount);
                alert.NextAttemptAt = timeProvider.GetUtcNow().Add(delay);
                logger.LogWarning(
                    ex,
                    "Alert {AlertId} for watch {WatchId} failed on attempt {AttemptCount}/{MaxAttempts}; retrying in {DelaySeconds}s.",
                    alert.Id, alert.WatchId, alert.AttemptCount, MaxAttempts, (int)delay.TotalSeconds);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("AlertDispatcherWorker started (poll={PollMs}ms).", (int)_pollInterval.TotalMilliseconds);

        try
        {
            await TryDrainDueAlertsAsync(stoppingToken);

            using var timer = new PeriodicTimer(_pollInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await TryDrainDueAlertsAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
        finally
        {
            logger.LogInformation("AlertDispatcherWorker stopped.");
        }
    }

    private async Task TryDrainDueAlertsAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested && await ProcessNextDueAlertAsync(stoppingToken))
            {
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // keep the dispatcher loop alive across transient DB errors
            logger.LogError(ex, "AlertDispatcherWorker failed during dispatch tick.");
        }
    }

    private async Task SendAlertEmailAsync(AlertDelivery alert, CancellationToken cancellationToken)
    {
        var eventTime = alert.CheckRun?.CreatedAt ?? alert.CreatedAt;

        if (alert.AlertType == AlertType.Change)
        {
            var overlayPng = await ReadOverlayBytesSafelyAsync(alert.CheckRun?.DiffImagePath, alert.Id, cancellationToken);
            var textDiffExcerpt = DiffPlexDomDiffService.BuildSummaryExcerptFromJson(alert.CheckRun?.TextDiffJson);

            await emailSender.SendDiffAlertAsync(
                new DiffAlertEmailRequest(
                    WatchName: alert.Watch.Name,
                    WatchUrl: alert.Watch.Url,
                    PixelDiffPercent: alert.CheckRun?.PixelDiffPercent,
                    AiSummary: alert.CheckRun?.AiSummary,
                    TextDiffExcerpt: textDiffExcerpt,
                    DiffOverlayPng: overlayPng,
                    RecipientEmailOverride: alert.RecipientEmail,
                    DetectedAt: eventTime),
                cancellationToken);
            return;
        }

        if (alert.AlertType == AlertType.AutoPaused)
        {
            await emailSender.SendAutoPausedAlertAsync(
                new AutoPausedAlertEmailRequest(
                    WatchName: alert.Watch.Name,
                    WatchUrl: alert.Watch.Url,
                    ConsecutiveFailures: alert.Watch.ConsecutiveFailures,
                    LastError: alert.CheckRun?.ErrorMessage,
                    RecipientEmailOverride: alert.RecipientEmail,
                    PausedAt: eventTime),
                cancellationToken);
            return;
        }

        throw new InvalidOperationException($"Unsupported alert type '{alert.AlertType}'.");
    }

    // a missing or unreadable overlay PNG should not block sending the change alert email
    private async Task<byte[]?> ReadOverlayBytesSafelyAsync(
        string? diffImagePath,
        Guid alertId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(diffImagePath))
        {
            return null;
        }

        try
        {
            await using var stream = snapshotStore.OpenRead(diffImagePath);
            if (stream is null)
            {
                logger.LogWarning("Diff overlay '{DiffImagePath}' for alert {AlertId} was not found on disk; sending email without image.", diffImagePath, alertId);
                return null;
            }

            using var memoryStream = new MemoryStream();
            await stream.CopyToAsync(memoryStream, cancellationToken);
            return memoryStream.ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read diff overlay '{DiffImagePath}' for alert {AlertId}; sending email without image.", diffImagePath, alertId);
            return null;
        }
    }
}
