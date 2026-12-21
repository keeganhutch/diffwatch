using DiffWatch.Shared.Enums;

namespace DiffWatch.Shared.DTOs;

public sealed record WatchSummaryDto(
    Guid Id,
    string Name,
    string Url,
    SelectorMode SelectorMode,
    bool Enabled,
    int IntervalMinutes,
    DateTimeOffset NextRunAt,
    bool IsRunning,
    int ConsecutiveFailures,
    bool IsAutoPaused,
    Guid? BaselineRunId,
    Guid? LatestRunId,
    CheckRunStatus? LatestRunStatus,
    double? LatestPixelDiffPercent,
    DateTimeOffset? LatestRunAt,
    string? LatestAiSummary,
    string? LatestErrorMessage);

public sealed record WatchDetailDto(
    Guid Id,
    string Name,
    string Url,
    SelectorMode SelectorMode,
    int? CropX,
    int? CropY,
    int? CropW,
    int? CropH,
    string? CssSelector,
    int SettleDelayMs,
    double PixelThresholdPercent,
    bool Enabled,
    int IntervalMinutes,
    DateTimeOffset NextRunAt,
    DateTimeOffset? ManualTriggerRequestedAt,
    bool IsRunning,
    int ConsecutiveFailures,
    bool IsAutoPaused,
    Guid? BaselineRunId,
    string? BaselineSnapshotUrl,
    string? AiPrompt,
    string? RecipientEmailOverride,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public abstract record WatchWriteRequest
{
    public string Name { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public SelectorMode SelectorMode { get; init; } = SelectorMode.Box;
    public int? CropX { get; init; }
    public int? CropY { get; init; }
    public int? CropW { get; init; }
    public int? CropH { get; init; }
    public string? CssSelector { get; init; }
    public int SettleDelayMs { get; init; } = 1500;
    public double PixelThresholdPercent { get; init; } = 0.1;
    public int IntervalMinutes { get; init; } = 5;
    public bool Enabled { get; init; } = true;
    public string? AiPrompt { get; init; }
    public string? RecipientEmailOverride { get; init; }
}

public sealed record CreateWatchRequest : WatchWriteRequest;

public sealed record UpdateWatchRequest : WatchWriteRequest;
