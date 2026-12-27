using System.Text.Json;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace DiffWatch.Tests.Diff;

public sealed class DiffEngineTests
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly StubPixelDiffService _pixelDiff = new();
    private readonly DiffPlexDomDiffService _domDiff = new();
    private readonly DualDiffEngine _dualEngine;

    public DiffEngineTests()
    {
        _dualEngine = new DualDiffEngine(_pixelDiff, _domDiff);
    }

    [Fact]
    public void DomDiff_WhitespaceAndLineEndingDifferences_NormalizeToNoChange()
    {
        const string baseline = "  Price:   $19.99 \r\n\r\n  In\tStock  \n";
        const string current = "Price: $19.99\nIn Stock";

        var result = _domDiff.Compare(baseline, current);

        Assert.False(result.HasChanges);
        Assert.Null(result.DiffJson);
        Assert.Null(result.SummaryExcerpt);
    }

    // checks JSON round-trip, line/word diff pieces on modified lines, and summary excerpt formatting
    [Fact]
    public void DomDiff_AddedRemovedAndModifiedLines_ProducesStructuredJsonAndExcerpt()
    {
        const string baseline = "Header\nPrice: $19.99\nOld footer";
        const string current = "Header\nPrice: $24.99\nNew line";

        var result = _domDiff.Compare(baseline, current);

        Assert.True(result.HasChanges);
        Assert.NotNull(result.DiffJson);
        Assert.NotNull(result.SummaryExcerpt);
        Assert.Contains("- Price: $19.99", result.SummaryExcerpt);
        Assert.Contains("+ Price: $24.99", result.SummaryExcerpt);

        var lines = JsonSerializer.Deserialize<List<TextDiffLineDto>>(result.DiffJson, CamelCaseJson);
        Assert.NotNull(lines);
        Assert.Contains(lines, line => line.Type == "unchanged" && line.Text == "Header");
        Assert.Contains(lines, line => line.Type == "deleted" && line.Words != null && line.Words.Count > 0);
        Assert.Contains(lines, line => line.Type == "inserted" && line.Words != null && line.Words.Count > 0);
    }

    // verifies DualDiffEngine triggers on DOM changes while StubPixelDiffService stays a no-op
    [Fact]
    public void DualEngine_Evaluate_DetectsDomChangeAndStaysUnchangedWhenTextMatches()
    {
        byte[] dummyPng = [1, 2, 3];

        var domChanged = _dualEngine.Evaluate(new DualDiffRequest(dummyPng, dummyPng, "Price $10", "Price $12", PixelThresholdPercent: 0.5));
        Assert.True(domChanged.IsChanged);
        Assert.False(domChanged.PixelTriggered);
        Assert.True(domChanged.TextTriggered);

        var unchanged = _dualEngine.Evaluate(new DualDiffRequest(dummyPng, dummyPng, "Same", "Same", PixelThresholdPercent: 0.5));
        Assert.False(unchanged.IsChanged);
        Assert.False(unchanged.PixelTriggered);
        Assert.False(unchanged.TextTriggered);
    }

    [Fact]
    public void DualEngine_ResolveRunOutcome_CoversAllBaselineStateMachineOutcomes()
    {
        var baseline = _dualEngine.ResolveRunOutcome(isInitialBaseline: true, isChanged: false);
        Assert.Equal(CheckRunStatus.Baseline, baseline.Status);
        Assert.True(baseline.ShouldAdvanceBaseline);
        Assert.True(baseline.ShouldKeepSnapshot);
        Assert.False(baseline.ShouldEnqueueAlert);

        var unchanged = _dualEngine.ResolveRunOutcome(isInitialBaseline: false, isChanged: false);
        Assert.Equal(CheckRunStatus.Unchanged, unchanged.Status);
        Assert.False(unchanged.ShouldAdvanceBaseline);
        Assert.False(unchanged.ShouldKeepSnapshot);
        Assert.False(unchanged.ShouldEnqueueAlert);

        var changed = _dualEngine.ResolveRunOutcome(isInitialBaseline: false, isChanged: true, aiShouldAlert: true);
        Assert.Equal(CheckRunStatus.Changed, changed.Status);
        Assert.True(changed.ShouldAdvanceBaseline);
        Assert.True(changed.ShouldKeepSnapshot);
        Assert.True(changed.ShouldEnqueueAlert);

        var filtered = _dualEngine.ResolveRunOutcome(isInitialBaseline: false, isChanged: true, aiShouldAlert: false);
        Assert.Equal(CheckRunStatus.ChangedFiltered, filtered.Status);
        Assert.True(filtered.ShouldAdvanceBaseline);
        Assert.True(filtered.ShouldKeepSnapshot);
        Assert.False(filtered.ShouldEnqueueAlert);
    }

    [Fact]
    public void AddDiffWatchDiff_RegistersAllDiffServices()
    {
        var services = new ServiceCollection();
        services.AddDiffWatchDiff();
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IPixelDiffService>());
        Assert.NotNull(provider.GetRequiredService<IDomDiffService>());
        Assert.NotNull(provider.GetRequiredService<IDualDiffEngine>());
    }
}
