using DiffWatch.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DiffWatch.Server.Services.Diff;

// combines pixel and DOM diffs using OR trigger logic and resolves baseline progression rules
public sealed class DualDiffEngine : IDualDiffEngine
{
    private readonly IPixelDiffService _pixelDiff;
    private readonly IDomDiffService _domDiff;

    public DualDiffEngine(IPixelDiffService pixelDiff, IDomDiffService domDiff)
    {
        ArgumentNullException.ThrowIfNull(pixelDiff);
        ArgumentNullException.ThrowIfNull(domDiff);

        _pixelDiff = pixelDiff;
        _domDiff = domDiff;
    }

    public DualDiffResult Evaluate(DualDiffRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (double.IsNaN(request.PixelThresholdPercent)
            || double.IsInfinity(request.PixelThresholdPercent)
            || request.PixelThresholdPercent < 0.0
            || request.PixelThresholdPercent > 100.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                "PixelThresholdPercent must be finite and between 0 and 100.");
        }

        var pixel = _pixelDiff.Compare(request.BaselinePng, request.CurrentPng);
        var text = _domDiff.Compare(request.BaselineText, request.CurrentText);

        // require at least one changed pixel so a 0.0% threshold does not trigger on identical PNGs
        var pixelTriggered = pixel.ChangedPixels > 0 && pixel.DiffPercent >= request.PixelThresholdPercent;
        var textTriggered = text.HasChanges;
        var isChanged = pixelTriggered || textTriggered;

        return new DualDiffResult(
            IsChanged: isChanged,
            PixelTriggered: pixelTriggered,
            TextTriggered: textTriggered,
            Pixel: pixel,
            Text: text);
    }

    public BaselineDecision ResolveRunOutcome(
        bool isInitialBaseline,
        bool isChanged,
        bool? aiShouldAlert = null)
    {
        if (isInitialBaseline)
        {
            return new BaselineDecision(
                Status: CheckRunStatus.Baseline,
                ShouldAdvanceBaseline: true,
                ShouldKeepSnapshot: true,
                ShouldEnqueueAlert: false);
        }

        if (!isChanged)
        {
            return new BaselineDecision(
                Status: CheckRunStatus.Unchanged,
                ShouldAdvanceBaseline: false,
                ShouldKeepSnapshot: false,
                ShouldEnqueueAlert: false);
        }

        // always advance baseline on changed runs, even when AI suppresses the alert email
        if (aiShouldAlert == false)
        {
            return new BaselineDecision(
                Status: CheckRunStatus.ChangedFiltered,
                ShouldAdvanceBaseline: true,
                ShouldKeepSnapshot: true,
                ShouldEnqueueAlert: false);
        }

        return new BaselineDecision(
            Status: CheckRunStatus.Changed,
            ShouldAdvanceBaseline: true,
            ShouldKeepSnapshot: true,
            ShouldEnqueueAlert: true);
    }
}

public static class DiffServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchDiff(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IPixelDiffService, StubPixelDiffService>();
        services.TryAddSingleton<IDomDiffService, DiffPlexDomDiffService>();
        services.TryAddSingleton<IDualDiffEngine, DualDiffEngine>();
        return services;
    }
}
