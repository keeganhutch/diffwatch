using System.Globalization;
using DiffWatch.Client.Services;
using DiffWatch.Shared.Enums;

namespace DiffWatch.Tests.Client;

public sealed class RunFormattingTests
{
    private static readonly DateTimeOffset NowUtc = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FormatRelativeTime_FormatsPastFutureNullAndYesterday()
    {
        Assert.Equal("never", RunFormatting.FormatRelativeTime(null, NowUtc));
        Assert.Equal("just now", RunFormatting.FormatRelativeTime(NowUtc.AddSeconds(-20), NowUtc));
        Assert.Equal("in <1m", RunFormatting.FormatRelativeTime(NowUtc.AddSeconds(20), NowUtc));
        Assert.Equal("5m ago", RunFormatting.FormatRelativeTime(NowUtc.AddMinutes(-5), NowUtc));
        Assert.Equal("in 3m", RunFormatting.FormatRelativeTime(NowUtc.AddMinutes(3), NowUtc));
        Assert.Equal("2h ago", RunFormatting.FormatRelativeTime(NowUtc.AddHours(-2), NowUtc));
        Assert.Equal("in 4h", RunFormatting.FormatRelativeTime(NowUtc.AddHours(4), NowUtc));

        // use a mid-day local anchor so Yesterday stays on the previous calendar day across timezones
        var localNoon = CreateLocalTime(2026, 12, 31, 12, 0);
        Assert.Equal("Yesterday", RunFormatting.FormatRelativeTime(localNoon.AddHours(-25), localNoon));

        var older = localNoon.AddDays(-5);
        Assert.Equal(older.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture), RunFormatting.FormatRelativeTime(older, localNoon));
    }

    [Fact]
    public void FormatLocalTimestamp_FormatsDateAndTime()
    {
        var localTime = CreateLocalTime(2026, 12, 31, 14, 11);

        Assert.Equal("Dec 31, 2026 · 2:11 PM", RunFormatting.FormatLocalTimestamp(localTime));
    }

    [Theory]
    [InlineData(-10, "0ms")]
    [InlineData(0, "0ms")]
    [InlineData(420, "420ms")]
    [InlineData(999, "999ms")]
    [InlineData(1000, "1.00s")]
    [InlineData(1420, "1.42s")]
    [InlineData(9990, "9.99s")]
    [InlineData(10000, "10.0s")]
    [InlineData(45000, "45.0s")]
    public void FormatDuration_FormatsMillisecondsAndSeconds(int durationMs, string expected)
    {
        Assert.Equal(expected, RunFormatting.FormatDuration(durationMs));
    }

    [Fact]
    public void FormatStatusPillAndClass_MapsAllStatuses()
    {
        Assert.Equal("Pending", RunFormatting.FormatStatusPill(null, null));
        Assert.Equal("pill pill-neutral tabular", RunFormatting.GetStatusPillClass(null));

        Assert.Equal("Baseline", RunFormatting.FormatStatusPill(CheckRunStatus.Baseline, 0.0));
        Assert.Equal("Failed", RunFormatting.FormatStatusPill(CheckRunStatus.Failed, 5.0));
        Assert.Equal("pill pill-err tabular", RunFormatting.GetStatusPillClass(CheckRunStatus.Failed));

        Assert.Equal("Changed · 1.84%", RunFormatting.FormatStatusPill(CheckRunStatus.Changed, 1.84));
        Assert.Equal("pill pill-warn tabular", RunFormatting.GetStatusPillClass(CheckRunStatus.Changed));

        Assert.Equal("Filtered · 0.42%", RunFormatting.FormatStatusPill(CheckRunStatus.ChangedFiltered, 0.42));
        Assert.Equal("pill pill-filtered tabular", RunFormatting.GetStatusPillClass(CheckRunStatus.ChangedFiltered));

        Assert.Equal("Unchanged · 0.03%", RunFormatting.FormatStatusPill(CheckRunStatus.Unchanged, 0.03));
        Assert.Equal("Unchanged", RunFormatting.FormatStatusPill(CheckRunStatus.Unchanged, null));
    }

    private static DateTimeOffset CreateLocalTime(int year, int month, int day, int hour, int minute)
    {
        var wallTime = new DateTime(year, month, day, hour, minute, 0);
        return new DateTimeOffset(wallTime, TimeZoneInfo.Local.GetUtcOffset(wallTime));
    }
}
