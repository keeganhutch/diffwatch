using DiffWatch.Shared.Enums;

namespace DiffWatch.Server.Services.Diff;

public sealed record PixelDiffOptions(
    double ColorThreshold = 0.1,
    bool DetectAntiAliasing = true);

public sealed record PixelDiffResult(
    double DiffPercent,
    int ChangedPixels,
    int TotalPixels,
    byte[] DiffOverlayPng,
    bool DimensionsChanged);

public sealed record TextDiffResult(
    bool HasChanges,
    string? DiffJson,
    string? SummaryExcerpt);

public sealed record DualDiffRequest(
    byte[] BaselinePng,
    byte[] CurrentPng,
    string? BaselineText,
    string? CurrentText,
    double PixelThresholdPercent);

public sealed record DualDiffResult(
    bool IsChanged,
    bool PixelTriggered,
    bool TextTriggered,
    PixelDiffResult Pixel,
    TextDiffResult Text);

public sealed record BaselineDecision(
    CheckRunStatus Status,
    bool ShouldAdvanceBaseline,
    bool ShouldKeepSnapshot,
    bool ShouldEnqueueAlert);

public interface IPixelDiffService
{
    PixelDiffResult Compare(
        byte[] baselinePng,
        byte[] currentPng,
        PixelDiffOptions? options = null);
}

public interface IDomDiffService
{
    string Normalize(string? text);
    TextDiffResult Compare(string? baselineText, string? currentText);
}

public interface IDualDiffEngine
{
    DualDiffResult Evaluate(DualDiffRequest request);

    BaselineDecision ResolveRunOutcome(
        bool isInitialBaseline,
        bool isChanged,
        bool? aiShouldAlert = null);
}
