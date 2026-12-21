using DiffWatch.Shared.Enums;

namespace DiffWatch.Shared.DTOs;

public static class WatchUpdateEventNames
{
    public const string HubPath = "/hubs/watch-updates";
    public const string CheckStarted = "CheckStarted";
    public const string CheckCompleted = "CheckCompleted";
    public const string CheckFailed = "CheckFailed";
    public const string WatchUpdated = "WatchUpdated";
}

public interface IWatchUpdatesClient
{
    Task CheckStarted(CheckStartedEvent payload);
    Task CheckCompleted(CheckCompletedEvent payload);
    Task CheckFailed(CheckFailedEvent payload);
    Task WatchUpdated(WatchUpdatedEvent payload);
}

public sealed record CheckStartedEvent(
    Guid WatchId,
    string WatchName,
    DateTimeOffset StartedAt);

public sealed record CheckCompletedEvent(
    Guid WatchId,
    Guid CheckRunId,
    CheckRunStatus Status,
    double? PixelDiffPercent,
    string? SnapshotUrl,
    string? DiffImageUrl,
    string? AiSummary,
    bool? AiShouldAlert,
    int DurationMs,
    DateTimeOffset CreatedAt);

public sealed record CheckFailedEvent(
    Guid WatchId,
    Guid? CheckRunId,
    string ErrorMessage,
    int ConsecutiveFailures,
    bool AutoPaused,
    int DurationMs,
    DateTimeOffset OccurredAt);

public sealed record WatchUpdatedEvent(
    Guid WatchId,
    string Reason,
    WatchSummaryDto? Watch,
    DateTimeOffset UpdatedAt);
