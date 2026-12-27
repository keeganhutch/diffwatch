namespace DiffWatch.Server.Services.Alerting;

public sealed record DiffAlertEmailRequest(
    string WatchName,
    string WatchUrl,
    double? PixelDiffPercent,
    string? AiSummary,
    string? TextDiffExcerpt,
    byte[]? DiffOverlayPng,
    string? RecipientEmailOverride,
    DateTimeOffset DetectedAt);

public sealed record AutoPausedAlertEmailRequest(
    string WatchName,
    string WatchUrl,
    int ConsecutiveFailures,
    string? LastError,
    string? RecipientEmailOverride,
    DateTimeOffset PausedAt);

public interface IEmailSender
{
    Task SendTestEmailAsync(CancellationToken cancellationToken = default);

    Task SendDiffAlertAsync(
        DiffAlertEmailRequest request,
        CancellationToken cancellationToken = default);

    Task SendAutoPausedAlertAsync(
        AutoPausedAlertEmailRequest request,
        CancellationToken cancellationToken = default);
}
