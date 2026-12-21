using DiffWatch.Shared.Enums;

namespace DiffWatch.Shared.DTOs;

public sealed record CheckRunSummaryDto(
    Guid Id,
    Guid WatchId,
    CheckRunStatus Status,
    double? PixelDiffPercent,
    string? SnapshotUrl,
    string? DiffImageUrl,
    string? AiSummary,
    bool? AiShouldAlert,
    string? ErrorMessage,
    int DurationMs,
    DateTimeOffset CreatedAt);

public sealed record CheckRunDetailDto(
    Guid Id,
    Guid WatchId,
    CheckRunStatus Status,
    double? PixelDiffPercent,
    string? SnapshotUrl,
    string? DiffImageUrl,
    string? PreviousSnapshotUrl,
    string? ExtractedText,
    string? TextDiffJson,
    string? AiSummary,
    bool? AiShouldAlert,
    string? ErrorMessage,
    int DurationMs,
    DateTimeOffset CreatedAt);
