using DiffWatch.Client.Services;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;

namespace DiffWatch.Tests.Client;

public sealed class WatchUpdatesClientTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static WatchSummaryDto CreateSummary(Guid id, string name = "Pricing", Guid? baselineRunId = null) =>
        new(
            Id: id,
            Name: name,
            Url: "https://example.com",
            SelectorMode: SelectorMode.Box,
            Enabled: true,
            IntervalMinutes: 5,
            NextRunAt: BaseTime.AddMinutes(5),
            IsRunning: false,
            ConsecutiveFailures: 0,
            IsAutoPaused: false,
            BaselineRunId: baselineRunId,
            LatestRunId: baselineRunId,
            LatestRunStatus: baselineRunId.HasValue ? CheckRunStatus.Baseline : null,
            LatestPixelDiffPercent: null,
            LatestRunAt: baselineRunId.HasValue ? BaseTime : null,
            LatestAiSummary: null,
            LatestErrorMessage: null);

    [Fact]
    public void ApplyCheckStarted_MarksMatchingWatchRunning()
    {
        var id = Guid.NewGuid();
        var watches = new List<WatchSummaryDto> { CreateSummary(id) };

        WatchUpdatesClient.Apply(watches, new CheckStartedEvent(id, "Pricing", BaseTime));

        Assert.True(watches[0].IsRunning);
    }

    // baseline/changed/changed_filtered advance baseline; unchanged keeps existing baseline
    [Fact]
    public void ApplyCheckCompleted_UpdatesStatusAndBaselineRules()
    {
        var id = Guid.NewGuid();
        var initialBaseline = Guid.NewGuid();
        var watches = new List<WatchSummaryDto>
        {
            CreateSummary(id, baselineRunId: initialBaseline) with { IsRunning = true, ConsecutiveFailures = 2, LatestErrorMessage = "timeout" }
        };

        var unchangedRunId = Guid.NewGuid();
        WatchUpdatesClient.Apply(watches, new CheckCompletedEvent(
            id, unchangedRunId, CheckRunStatus.Unchanged, 0.01, null, null, null, null, 120, BaseTime.AddMinutes(1)));

        Assert.False(watches[0].IsRunning);
        Assert.Equal(unchangedRunId, watches[0].LatestRunId);
        Assert.Equal(initialBaseline, watches[0].BaselineRunId);
        Assert.Equal(0, watches[0].ConsecutiveFailures);
        Assert.Null(watches[0].LatestErrorMessage);

        var filteredRunId = Guid.NewGuid();
        WatchUpdatesClient.Apply(watches, new CheckCompletedEvent(
            id, filteredRunId, CheckRunStatus.ChangedFiltered, 2.5, "/api/artifacts/a.png", "/api/artifacts/d.png", "Noise only", false, 300, BaseTime.AddMinutes(2)));

        Assert.Equal(filteredRunId, watches[0].BaselineRunId);
        Assert.Equal(CheckRunStatus.ChangedFiltered, watches[0].LatestRunStatus);
        Assert.Equal(2.5, watches[0].LatestPixelDiffPercent);
        Assert.Equal("Noise only", watches[0].LatestAiSummary);

        var changedRunId = Guid.NewGuid();
        WatchUpdatesClient.Apply(watches, new CheckCompletedEvent(
            id, changedRunId, CheckRunStatus.Changed, 8.75, "/api/artifacts/b.png", "/api/artifacts/e.png", "Price rose", true, 350, BaseTime.AddMinutes(3)));

        Assert.Equal(changedRunId, watches[0].BaselineRunId);
        Assert.Equal(CheckRunStatus.Changed, watches[0].LatestRunStatus);
    }

    [Fact]
    public void ApplyCheckFailed_HandlesNormalFailureAndAutoPause()
    {
        var id = Guid.NewGuid();
        var watches = new List<WatchSummaryDto> { CreateSummary(id) with { IsRunning = true } };

        WatchUpdatesClient.Apply(watches, new CheckFailedEvent(
            id, Guid.NewGuid(), "Navigation failed", 3, AutoPaused: false, 500, BaseTime.AddMinutes(1)));

        Assert.False(watches[0].IsRunning);
        Assert.True(watches[0].Enabled);
        Assert.False(watches[0].IsAutoPaused);
        Assert.Equal(3, watches[0].ConsecutiveFailures);
        Assert.Equal("Navigation failed", watches[0].LatestErrorMessage);

        WatchUpdatesClient.Apply(watches, new CheckFailedEvent(
            id, null, "Still failing", 10, AutoPaused: true, 400, BaseTime.AddMinutes(2)));

        Assert.False(watches[0].Enabled);
        Assert.True(watches[0].IsAutoPaused);
        Assert.Equal(10, watches[0].ConsecutiveFailures);
        Assert.Equal("Still failing", watches[0].LatestErrorMessage);
    }

    [Fact]
    public void ApplyWatchUpdated_InsertsUpdatesAndDeletes()
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var watches = new List<WatchSummaryDto> { CreateSummary(firstId, "First") };

        WatchUpdatesClient.Apply(watches, new WatchUpdatedEvent(
            secondId, "created", CreateSummary(secondId, "Second"), BaseTime));
        Assert.Equal([secondId, firstId], watches.Select(w => w.Id).ToArray());

        WatchUpdatesClient.Apply(watches, new WatchUpdatedEvent(
            firstId, "updated", CreateSummary(firstId, "First Renamed"), BaseTime));
        Assert.Equal("First Renamed", watches[1].Name);

        WatchUpdatesClient.Apply(watches, new WatchUpdatedEvent(
            secondId, "deleted", null, BaseTime));
        Assert.Single(watches);
        Assert.Equal(firstId, watches[0].Id);
    }

    // verifies WatchHistory live run prepending, deduplication, and baseline progression
    [Fact]
    public void ApplyDetailCheckEvents_PrependsDeduplicatesAndUpdatesWatch()
    {
        var watchId = Guid.NewGuid();
        var otherWatchId = Guid.NewGuid();
        var initialBaseline = Guid.NewGuid();
        var watch = CreateDetail(watchId, baselineRunId: initialBaseline, baselineSnapshotUrl: "/api/artifacts/base.png");
        var runs = new List<CheckRunSummaryDto>();

        watch = WatchUpdatesClient.Apply(watch, new CheckStartedEvent(otherWatchId, "Other", BaseTime));
        Assert.False(watch.IsRunning);

        watch = WatchUpdatesClient.Apply(watch, new CheckStartedEvent(watchId, "Pricing", BaseTime));
        Assert.True(watch.IsRunning);

        var unchangedId = Guid.NewGuid();
        watch = WatchUpdatesClient.Apply(watch, runs, new CheckCompletedEvent(
            watchId, unchangedId, CheckRunStatus.Unchanged, 0.02, null, null, null, null, 250, BaseTime.AddMinutes(1)));

        Assert.False(watch.IsRunning);
        Assert.Equal(initialBaseline, watch.BaselineRunId);
        Assert.Equal("/api/artifacts/base.png", watch.BaselineSnapshotUrl);
        Assert.Single(runs);
        Assert.Equal(unchangedId, runs[0].Id);

        var changedId = Guid.NewGuid();
        watch = WatchUpdatesClient.Apply(watch, runs, new CheckCompletedEvent(
            watchId, changedId, CheckRunStatus.Changed, 3.4, "/api/artifacts/new.png", "/api/artifacts/diff.png", "Price updated", true, 410, BaseTime.AddMinutes(2)));

        Assert.Equal(changedId, watch.BaselineRunId);
        Assert.Equal("/api/artifacts/new.png", watch.BaselineSnapshotUrl);
        Assert.Equal([changedId, unchangedId], runs.Select(r => r.Id).ToArray());

        // duplicate event for the same run id updates in place instead of duplicating
        watch = WatchUpdatesClient.Apply(watch, runs, new CheckCompletedEvent(
            watchId, changedId, CheckRunStatus.Changed, 3.4, "/api/artifacts/new.png", "/api/artifacts/diff.png", "Updated summary", true, 410, BaseTime.AddMinutes(2)));

        Assert.Equal(2, runs.Count);
        Assert.Equal("Updated summary", runs[0].AiSummary);

        var failedId = Guid.NewGuid();
        watch = WatchUpdatesClient.Apply(watch, runs, new CheckFailedEvent(
            watchId, failedId, "Timeout", 10, AutoPaused: true, 45000, BaseTime.AddMinutes(3)));

        Assert.False(watch.Enabled);
        Assert.True(watch.IsAutoPaused);
        Assert.Equal(10, watch.ConsecutiveFailures);
        Assert.Equal(failedId, runs[0].Id);
        Assert.Equal(CheckRunStatus.Failed, runs[0].Status);
        Assert.Equal("Timeout", runs[0].ErrorMessage);
    }

    [Fact]
    public void ApplyDetailWatchUpdated_MergesSummaryFieldsAndClearsResetBaseline()
    {
        var watchId = Guid.NewGuid();
        var watch = CreateDetail(watchId, baselineRunId: Guid.NewGuid(), baselineSnapshotUrl: "/api/artifacts/base.png");
        var updatedSummary = CreateSummary(watchId, "Pricing Renamed", baselineRunId: null) with
        {
            Enabled = false,
            IntervalMinutes = 15,
            NextRunAt = BaseTime.AddMinutes(15)
        };

        watch = WatchUpdatesClient.Apply(watch, new WatchUpdatedEvent(watchId, "baseline_reset", updatedSummary, BaseTime.AddMinutes(1)));

        Assert.Equal("Pricing Renamed", watch.Name);
        Assert.False(watch.Enabled);
        Assert.Equal(15, watch.IntervalMinutes);
        Assert.Null(watch.BaselineRunId);
        Assert.Null(watch.BaselineSnapshotUrl);
    }

    private static WatchDetailDto CreateDetail(Guid id, Guid? baselineRunId = null, string? baselineSnapshotUrl = null) =>
        new(
            Id: id,
            Name: "Pricing",
            Url: "https://example.com",
            SelectorMode: SelectorMode.Box,
            CropX: 0,
            CropY: 0,
            CropW: 400,
            CropH: 300,
            CssSelector: null,
            SettleDelayMs: 1500,
            PixelThresholdPercent: 0.1,
            Enabled: true,
            IntervalMinutes: 5,
            NextRunAt: BaseTime.AddMinutes(5),
            ManualTriggerRequestedAt: null,
            IsRunning: false,
            ConsecutiveFailures: 0,
            IsAutoPaused: false,
            BaselineRunId: baselineRunId,
            BaselineSnapshotUrl: baselineSnapshotUrl,
            AiPrompt: null,
            RecipientEmailOverride: null,
            CreatedAt: BaseTime,
            UpdatedAt: BaseTime);
}
