using System.ComponentModel.DataAnnotations;
using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;

namespace DiffWatch.Server.Api;

internal static class EndpointMappings
{
    public const int AutoPauseFailureThreshold = 10;
    public const int MaxSettleDelayMs = 30_000;
    public const int MaxIntervalMinutes = 10_080;

    private const int MaxNameLength = 200;
    private const int MaxUrlLength = 2048;
    private const int MaxCssSelectorLength = 1024;
    private const int MaxEmailLength = 320;

    private static readonly EmailAddressAttribute EmailValidator = new();

    // maps stored relative snapshot paths to the artifact streaming endpoint
    public static string? ToArtifactUrl(string? relativePath) =>
        string.IsNullOrWhiteSpace(relativePath) ? null : $"/api/artifacts/{relativePath}";

    public static string ToPreviewUrl(Guid previewId) =>
        $"/api/preview/{previewId:D}";

    // derives running/auto-paused flags from lease expiry and consecutive failures
    public static WatchSummaryDto ToSummaryDto(Watch watch, CheckRun? latestRun, DateTimeOffset now) =>
        new(
            Id: watch.Id,
            Name: watch.Name,
            Url: watch.Url,
            SelectorMode: watch.SelectorMode,
            Enabled: watch.Enabled,
            IntervalMinutes: watch.IntervalMinutes,
            NextRunAt: watch.NextRunAt,
            IsRunning: watch.LeaseExpiresAt.HasValue && watch.LeaseExpiresAt.Value > now,
            ConsecutiveFailures: watch.ConsecutiveFailures,
            IsAutoPaused: !watch.Enabled && watch.ConsecutiveFailures >= AutoPauseFailureThreshold,
            BaselineRunId: watch.BaselineRunId,
            LatestRunId: latestRun?.Id,
            LatestRunStatus: latestRun?.Status,
            LatestPixelDiffPercent: latestRun?.PixelDiffPercent,
            LatestRunAt: latestRun?.CreatedAt,
            LatestAiSummary: latestRun?.AiSummary,
            LatestErrorMessage: latestRun?.ErrorMessage);

    public static WatchDetailDto ToDetailDto(Watch watch, DateTimeOffset now) =>
        new(
            Id: watch.Id,
            Name: watch.Name,
            Url: watch.Url,
            SelectorMode: watch.SelectorMode,
            CropX: watch.CropX,
            CropY: watch.CropY,
            CropW: watch.CropW,
            CropH: watch.CropH,
            CssSelector: watch.CssSelector,
            SettleDelayMs: watch.SettleDelayMs,
            PixelThresholdPercent: watch.PixelThresholdPercent,
            Enabled: watch.Enabled,
            IntervalMinutes: watch.IntervalMinutes,
            NextRunAt: watch.NextRunAt,
            ManualTriggerRequestedAt: watch.ManualTriggerRequestedAt,
            IsRunning: watch.LeaseExpiresAt.HasValue && watch.LeaseExpiresAt.Value > now,
            ConsecutiveFailures: watch.ConsecutiveFailures,
            IsAutoPaused: !watch.Enabled && watch.ConsecutiveFailures >= AutoPauseFailureThreshold,
            BaselineRunId: watch.BaselineRunId,
            BaselineSnapshotUrl: ToArtifactUrl(watch.BaselineSnapshotPath),
            AiPrompt: watch.AiPrompt,
            RecipientEmailOverride: watch.RecipientEmailOverride,
            CreatedAt: watch.CreatedAt,
            UpdatedAt: watch.UpdatedAt);

    public static CheckRunSummaryDto ToSummaryDto(CheckRun run) =>
        new(
            Id: run.Id,
            WatchId: run.WatchId,
            Status: run.Status,
            PixelDiffPercent: run.PixelDiffPercent,
            SnapshotUrl: ToArtifactUrl(run.SnapshotPath),
            DiffImageUrl: ToArtifactUrl(run.DiffImagePath),
            AiSummary: run.AiSummary,
            AiShouldAlert: run.AiShouldAlert,
            ErrorMessage: run.ErrorMessage,
            DurationMs: run.DurationMs,
            CreatedAt: run.CreatedAt);

    public static CheckRunDetailDto ToDetailDto(CheckRun run, string? previousSnapshotPath) =>
        new(
            Id: run.Id,
            WatchId: run.WatchId,
            Status: run.Status,
            PixelDiffPercent: run.PixelDiffPercent,
            SnapshotUrl: ToArtifactUrl(run.SnapshotPath),
            DiffImageUrl: ToArtifactUrl(run.DiffImagePath),
            PreviousSnapshotUrl: ToArtifactUrl(previousSnapshotPath),
            ExtractedText: run.ExtractedText,
            TextDiffJson: run.TextDiffJson,
            AiSummary: run.AiSummary,
            AiShouldAlert: run.AiShouldAlert,
            ErrorMessage: run.ErrorMessage,
            DurationMs: run.DurationMs,
            CreatedAt: run.CreatedAt);

    // validates shared create/update watch fields against capture and runtime bounds
    public static Dictionary<string, string[]> ValidateWatch(WatchWriteRequest request, RuntimeOptions runtimeOptions)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            AddError(errors, "name", "Name is required.");
        }
        else if (request.Name.Trim().Length > MaxNameLength)
        {
            AddError(errors, "name", $"Name must be {MaxNameLength} characters or fewer.");
        }

        ValidateHttpUrl(request.Url, errors);

        if (!Enum.IsDefined(request.SelectorMode))
        {
            AddError(errors, "selectorMode", "Selector mode must be 'Box' or 'Css'.");
        }
        else if (request.SelectorMode == SelectorMode.Box)
        {
            if (request.CropX is null || request.CropX.Value < 0 || request.CropX.Value >= PlaywrightPageCaptureService.ViewportWidth)
            {
                AddError(errors, "cropX", $"CropX must be between 0 and {PlaywrightPageCaptureService.ViewportWidth - 1}.");
            }

            if (request.CropY is null || request.CropY.Value < 0 || request.CropY.Value >= PlaywrightPageCaptureService.MaxFullPageHeight)
            {
                AddError(errors, "cropY", $"CropY must be between 0 and {PlaywrightPageCaptureService.MaxFullPageHeight - 1}.");
            }

            if (request.CropW is null || request.CropW.Value <= 0)
            {
                AddError(errors, "cropW", "CropW must be greater than 0.");
            }
            else if (request.CropX is >= 0 and < PlaywrightPageCaptureService.ViewportWidth
                     && (long)request.CropX.Value + request.CropW.Value > PlaywrightPageCaptureService.ViewportWidth)
            {
                AddError(errors, "cropW", $"CropX + CropW must not exceed {PlaywrightPageCaptureService.ViewportWidth}.");
            }

            if (request.CropH is null || request.CropH.Value <= 0)
            {
                AddError(errors, "cropH", "CropH must be greater than 0.");
            }
            else if (request.CropY is >= 0 and < PlaywrightPageCaptureService.MaxFullPageHeight
                     && (long)request.CropY.Value + request.CropH.Value > PlaywrightPageCaptureService.MaxFullPageHeight)
            {
                AddError(errors, "cropH", $"CropY + CropH must not exceed {PlaywrightPageCaptureService.MaxFullPageHeight}.");
            }
        }
        else if (request.SelectorMode == SelectorMode.Css)
        {
            ValidateCssSelector(request.CssSelector, errors);
        }

        ValidateSettleDelay(request.SettleDelayMs, errors);

        if (double.IsNaN(request.PixelThresholdPercent)
            || double.IsInfinity(request.PixelThresholdPercent)
            || request.PixelThresholdPercent < 0
            || request.PixelThresholdPercent > 100)
        {
            AddError(errors, "pixelThresholdPercent", "Pixel threshold must be between 0 and 100.");
        }

        if (request.IntervalMinutes < runtimeOptions.MinIntervalMinutes || request.IntervalMinutes > MaxIntervalMinutes)
        {
            AddError(
                errors,
                "intervalMinutes",
                $"Interval must be between {runtimeOptions.MinIntervalMinutes} and {MaxIntervalMinutes} minutes.");
        }

        if (!string.IsNullOrWhiteSpace(request.RecipientEmailOverride))
        {
            var trimmedEmail = request.RecipientEmailOverride.Trim();
            if (trimmedEmail.Length > MaxEmailLength || !EmailValidator.IsValid(trimmedEmail))
            {
                AddError(errors, "recipientEmailOverride", "Recipient email override must be a valid email address.");
            }
        }

        return errors.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    public static void ValidateHttpUrl(string? url, Dictionary<string, List<string>> errors)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            AddError(errors, "url", "URL is required.");
            return;
        }

        var trimmed = url.Trim();
        if (trimmed.Length > MaxUrlLength)
        {
            AddError(errors, "url", $"URL must be {MaxUrlLength} characters or fewer.");
            return;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            AddError(errors, "url", "URL must be a valid absolute http or https URL.");
        }
    }

    public static void ValidateCssSelector(string? cssSelector, Dictionary<string, List<string>> errors)
    {
        if (string.IsNullOrWhiteSpace(cssSelector))
        {
            AddError(errors, "cssSelector", "CSS selector is required.");
        }
        else if (cssSelector.Trim().Length > MaxCssSelectorLength)
        {
            AddError(errors, "cssSelector", $"CSS selector must be {MaxCssSelectorLength} characters or fewer.");
        }
    }

    public static void ValidateSettleDelay(int settleDelayMs, Dictionary<string, List<string>> errors)
    {
        if (settleDelayMs < 0 || settleDelayMs > MaxSettleDelayMs)
        {
            AddError(errors, "settleDelayMs", $"Settle delay must be between 0 and {MaxSettleDelayMs} milliseconds.");
        }
    }

    public static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static void AddError(Dictionary<string, List<string>> errors, string key, string message)
    {
        if (!errors.TryGetValue(key, out var list))
        {
            list = [];
            errors[key] = list;
        }

        list.Add(message);
    }
}
