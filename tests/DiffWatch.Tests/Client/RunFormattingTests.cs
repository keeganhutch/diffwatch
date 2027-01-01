using System.Globalization;
using DiffWatch.Client.Services;
using DiffWatch.Shared.DTOs;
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

    // parses camelCase line and word-level diff JSON and falls back cleanly on blank or invalid payloads
    [Fact]
    public void ParseTextDiff_HandlesValidBlankAndMalformedJson()
    {
        const string json = """
            [
              {"type":"unchanged","text":"Pro Tier"},
              {"type":"deleted","text":"$29 / month","words":[{"type":"deleted","text":"$29"},{"type":"unchanged","text":" / month"}]},
              {"type":"inserted","text":"$49 / month","words":[{"type":"inserted","text":"$49"},{"type":"unchanged","text":" / month"}]}
            ]
            """;

        var lines = RunFormatting.ParseTextDiff(json);

        Assert.Equal(3, lines.Count);
        Assert.Equal("unchanged", lines[0].Type);
        Assert.Null(lines[0].Words);
        Assert.Equal("deleted", lines[1].Type);
        Assert.Equal(2, lines[1].Words!.Count);
        Assert.Equal("$49", lines[2].Words![0].Text);

        Assert.Empty(RunFormatting.ParseTextDiff(null));
        Assert.Empty(RunFormatting.ParseTextDiff("   "));
        Assert.Empty(RunFormatting.ParseTextDiff("{not valid json"));
    }

    [Fact]
    public void CountTextDiffChanges_CountsInsertedAndDeletedLines()
    {
        var lines = new List<TextDiffLineDto>
        {
            new("unchanged", "Header"),
            new("deleted", "$29 / month"),
            new("inserted", "$49 / month"),
            new("inserted", "Annual billing available")
        };

        var (added, deleted) = RunFormatting.CountTextDiffChanges(lines);

        Assert.Equal(2, added);
        Assert.Equal(1, deleted);
        Assert.Equal((0, 0), RunFormatting.CountTextDiffChanges([]));
    }

    private static DateTimeOffset CreateLocalTime(int year, int month, int day, int hour, int minute)
    {
        var wallTime = new DateTime(year, month, day, hour, minute, 0);
        return new DateTimeOffset(wallTime, TimeZoneInfo.Local.GetUtcOffset(wallTime));
    }
}
