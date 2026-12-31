using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Components;

namespace DiffWatch.Client.Components;

public partial class DiffViewer : ComponentBase
{
    [Parameter] public CheckRunDetailDto? Run { get; set; }
    [Parameter] public double PixelThresholdPercent { get; set; }
    [Parameter] public bool IsActiveBaseline { get; set; }
    [Parameter] public bool IsWatchRunning { get; set; }
    [Parameter] public bool IsLoading { get; set; }
    [Parameter] public string? ErrorMessage { get; set; }
    [Parameter] public string EditUrl { get; set; } = string.Empty;
    [Parameter] public EventCallback OnCheckNow { get; set; }
    [Parameter] public EventCallback OnRetry { get; set; }

    private Guid? _lastRunId;
    private bool _showBaselineText;

    protected override void OnParametersSet()
    {
        var currentRunId = Run?.Id;
        if (currentRunId == _lastRunId)
        {
            return;
        }

        _lastRunId = currentRunId;
        _showBaselineText = false;
    }

    private static bool IsDiffRun(CheckRunDetailDto run) =>
        run.Status == CheckRunStatus.Changed || run.Status == CheckRunStatus.ChangedFiltered;

    private static bool HasVisualArtifacts(CheckRunDetailDto run) =>
        !string.IsNullOrWhiteSpace(run.DiffImageUrl) || !string.IsNullOrWhiteSpace(run.SnapshotUrl);

    private static string FormatExtractedText(string? extractedText) =>
        string.IsNullOrWhiteSpace(extractedText) ? "(no visible text extracted)" : extractedText;

    private static (string Label, string ModifierClass) GetAiVerdict(CheckRunDetailDto run)
    {
        if (!string.IsNullOrWhiteSpace(run.AiSummary)
            && run.AiSummary.Contains("fail-open", StringComparison.OrdinalIgnoreCase))
        {
            return ("AI fallback", string.Empty);
        }

        if (run.Status == CheckRunStatus.ChangedFiltered || run.AiShouldAlert == false)
        {
            return ("Filtered by AI", "is-filtered");
        }

        if (run.AiShouldAlert == true)
        {
            return ("AI alert", "is-alert");
        }

        return ("AI evaluation", string.Empty);
    }
}
