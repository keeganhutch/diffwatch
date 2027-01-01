using System.Globalization;
using System.Text.Json;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;

namespace DiffWatch.Client.Services;

public static class RunFormatting
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    public static string FormatRelativeTime(DateTimeOffset? value, DateTimeOffset? nowUtc = null)
    {
        if (!value.HasValue)
        {
            return "never";
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var delta = now - value.Value;
        var absDelta = delta.Duration();

        if (absDelta < TimeSpan.FromSeconds(45))
        {
            return delta.TotalSeconds >= 0 ? "just now" : "in <1m";
        }

        if (absDelta < TimeSpan.FromHours(1))
        {
            var mins = Math.Max(1, (int)Math.Round(absDelta.TotalMinutes));
            return delta.TotalSeconds >= 0 ? $"{mins}m ago" : $"in {mins}m";
        }

        if (absDelta < TimeSpan.FromHours(24))
        {
            var hrs = Math.Max(1, (int)Math.Round(absDelta.TotalHours));
            return delta.TotalSeconds >= 0 ? $"{hrs}h ago" : $"in {hrs}h";
        }

        var localValue = value.Value.ToLocalTime();
        var localNow = now.ToLocalTime();
        return localValue.Date == localNow.Date.AddDays(-1)
            ? "Yesterday"
            : localValue.ToString("MMM d", CultureInfo.InvariantCulture);
    }

    public static string FormatLocalTimestamp(DateTimeOffset value) =>
        value.ToLocalTime().ToString("MMM d, yyyy '·' h:mm tt", CultureInfo.InvariantCulture);

    public static string FormatDuration(int durationMs)
    {
        var clampedMs = Math.Max(0, durationMs);
        if (clampedMs < 1000)
        {
            return $"{clampedMs}ms";
        }

        var seconds = clampedMs / 1000.0;
        return seconds < 10.0
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds:0.00}s")
            : string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0}s");
    }

    public static string FormatStatusLabel(CheckRunStatus status) => status switch
    {
        CheckRunStatus.Baseline => "Baseline",
        CheckRunStatus.Unchanged => "Unchanged",
        CheckRunStatus.Changed => "Changed",
        CheckRunStatus.ChangedFiltered => "Filtered",
        CheckRunStatus.Failed => "Failed",
        _ => status.ToString()
    };

    public static string GetStatusPillClass(CheckRunStatus? status) => status switch
    {
        CheckRunStatus.Failed => "pill pill-err tabular",
        CheckRunStatus.Changed => "pill pill-warn tabular",
        CheckRunStatus.ChangedFiltered => "pill pill-filtered tabular",
        _ => "pill pill-neutral tabular"
    };

    public static string FormatStatusPill(CheckRunStatus? status, double? pixelDiffPercent)
    {
        if (!status.HasValue)
        {
            return "Pending";
        }

        var label = FormatStatusLabel(status.Value);
        if (status.Value == CheckRunStatus.Failed || status.Value == CheckRunStatus.Baseline || !pixelDiffPercent.HasValue)
        {
            return label;
        }

        return $"{label} · {pixelDiffPercent.Value:0.00}%";
    }

    public static List<TextDiffLineDto> ParseTextDiff(string? textDiffJson)
    {
        if (string.IsNullOrWhiteSpace(textDiffJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<TextDiffLineDto>>(textDiffJson, WebJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static (int Added, int Deleted) CountTextDiffChanges(IReadOnlyList<TextDiffLineDto> lines)
    {
        var added = 0;
        var deleted = 0;

        foreach (var line in lines)
        {
            if (string.Equals(line.Type, "inserted", StringComparison.OrdinalIgnoreCase))
            {
                added++;
            }
            else if (string.Equals(line.Type, "deleted", StringComparison.OrdinalIgnoreCase))
            {
                deleted++;
            }
        }

        return (added, deleted);
    }
}
