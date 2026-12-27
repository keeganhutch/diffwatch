using System.Text.Json;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace DiffWatch.Tests.Diff;

public sealed class DiffEngineTests
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SkiaPixelDiffService _pixelDiff = new();
    private readonly DiffPlexDomDiffService _domDiff = new();
    private readonly DualDiffEngine _dualEngine;

    public DiffEngineTests()
    {
        _dualEngine = new DualDiffEngine(_pixelDiff, _domDiff);
    }

    [Fact]
    public void PixelDiff_IdenticalImages_ReturnsZeroDiffAndSameSizeOverlay()
    {
        var png = CreateSolidPng(10, 8, SKColors.White);

        var result = _pixelDiff.Compare(png, png);

        Assert.Equal(0, result.ChangedPixels);
        Assert.Equal(80, result.TotalPixels);
        Assert.Equal(0.0, result.DiffPercent);
        Assert.False(result.DimensionsChanged);

        using var overlay = DecodeRgba(result.DiffOverlayPng);
        Assert.Equal(10, overlay.Width);
        Assert.Equal(8, overlay.Height);
    }

    // checks exact diff percentage and confirms overlay highlights changed pixels while keeping unchanged ones
    [Fact]
    public void PixelDiff_SolidBlockChange_ReportsExactCountAndHighlightsOverlay()
    {
        var baseline = CreateSolidPng(10, 10, SKColors.White);
        var current = CreatePngWithRect(10, 10, SKColors.White, new SKRectI(2, 2, 4, 4), SKColors.Black);

        var result = _pixelDiff.Compare(baseline, current);

        Assert.Equal(4, result.ChangedPixels);
        Assert.Equal(100, result.TotalPixels);
        Assert.Equal(4.0, result.DiffPercent, precision: 6);
        Assert.False(result.DimensionsChanged);

        using var overlay = DecodeRgba(result.DiffOverlayPng);
        var unchangedPixel = overlay.GetPixel(0, 0);
        Assert.Equal(255, unchangedPixel.Red);
        Assert.Equal(255, unchangedPixel.Green);
        Assert.Equal(255, unchangedPixel.Blue);

        var changedPixel = overlay.GetPixel(2, 2);
        Assert.True(changedPixel.Red > changedPixel.Green);
        Assert.True(changedPixel.Red > 100);
    }

    // checks perceptual YIQ threshold suppresses imperceptible shade drift while flagging real color changes
    [Fact]
    public void PixelDiff_ColorThreshold_IgnoresSubtleDriftAndDetectsNoticeableChange()
    {
        var baseline = CreateSolidPng(8, 8, new SKColor(200, 200, 200));
        var subtle = CreateSolidPng(8, 8, new SKColor(202, 202, 202));
        var noticeable = CreateSolidPng(8, 8, new SKColor(120, 120, 120));

        var subtleResult = _pixelDiff.Compare(baseline, subtle, new PixelDiffOptions(ColorThreshold: 0.1));
        var noticeableResult = _pixelDiff.Compare(baseline, noticeable, new PixelDiffOptions(ColorThreshold: 0.1));

        Assert.Equal(0, subtleResult.ChangedPixels);
        Assert.Equal(64, noticeableResult.ChangedPixels);
    }

    // places a single mid-gray pixel on a black/white boundary to exercise the 3x3 AA detector
    [Fact]
    public void PixelDiff_AntiAliasingDetection_IgnoresSingleEdgePixelOnlyWhenEnabled()
    {
        var baseline = CreateSplitVerticalPng(10, 10, splitX: 5, SKColors.Black, SKColors.White);
        var current = CreateSplitVerticalWithSinglePixelPng(10, 10, splitX: 5, SKColors.Black, SKColors.White, 5, 5, new SKColor(128, 128, 128));

        var withAa = _pixelDiff.Compare(baseline, current, new PixelDiffOptions(DetectAntiAliasing: true));
        var withoutAa = _pixelDiff.Compare(baseline, current, new PixelDiffOptions(DetectAntiAliasing: false));

        Assert.Equal(0, withAa.ChangedPixels);
        Assert.Equal(1, withoutAa.ChangedPixels);

        // solid 3x3 color block should still be counted even with AA detection enabled
        var solidBlock = CreatePngWithRect(10, 10, SKColors.Black, new SKRectI(1, 1, 4, 4), SKColors.Red);
        var solidBaseline = CreateSolidPng(10, 10, SKColors.Black);
        var solidResult = _pixelDiff.Compare(solidBaseline, solidBlock, new PixelDiffOptions(DetectAntiAliasing: true));

        Assert.Equal(9, solidResult.ChangedPixels);
    }

    // checks top-left padding when current image grows taller or shrinks in both dimensions
    [Fact]
    public void PixelDiff_DimensionMismatch_PadsToMaxBoundsAndCountsAddedOrRemovedArea()
    {
        var small = CreateSolidPng(10, 5, SKColors.White);
        var tall = CreateSolidPng(10, 8, SKColors.White);
        var widerAndShorter = CreateSolidPng(12, 4, SKColors.White);

        var grew = _pixelDiff.Compare(small, tall);
        Assert.True(grew.DimensionsChanged);
        Assert.Equal(80, grew.TotalPixels);
        Assert.Equal(30, grew.ChangedPixels);
        Assert.Equal(37.5, grew.DiffPercent, precision: 6);
        using (var grewOverlay = DecodeRgba(grew.DiffOverlayPng))
        {
            Assert.Equal(10, grewOverlay.Width);
            Assert.Equal(8, grewOverlay.Height);
        }

        // padded 12x5 canvas minus shared 10x4 region leaves 20 changed pixels (8 added + 10 removed + 2 padded corner)
        var mixed = _pixelDiff.Compare(small, widerAndShorter);
        Assert.True(mixed.DimensionsChanged);
        Assert.Equal(60, mixed.TotalPixels);
        Assert.Equal(20, mixed.ChangedPixels);
        using var mixedOverlay = DecodeRgba(mixed.DiffOverlayPng);
        Assert.Equal(12, mixedOverlay.Width);
        Assert.Equal(5, mixedOverlay.Height);
    }

    [Fact]
    public void PixelDiff_CorruptPngBytes_ThrowsInvalidDataException()
    {
        var valid = CreateSolidPng(4, 4, SKColors.White);
        byte[] garbage = [1, 2, 3, 4, 5, 6];

        Assert.Throws<InvalidDataException>(() => _pixelDiff.Compare(garbage, valid));
        Assert.Throws<InvalidDataException>(() => _pixelDiff.Compare(valid, garbage));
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

    // checks OR trigger across pixel-only, DOM-only, unchanged, and 0.0% threshold edge cases
    [Fact]
    public void DualEngine_Evaluate_UsesOrTriggerAndHandlesZeroThresholdSafely()
    {
        var basePng = CreateSolidPng(10, 10, SKColors.White);
        var changedPng = CreatePngWithRect(10, 10, SKColors.White, new SKRectI(0, 0, 1, 1), SKColors.Black);

        var pixelOnly = _dualEngine.Evaluate(new DualDiffRequest(basePng, changedPng, "Same", "Same", PixelThresholdPercent: 0.5));
        Assert.True(pixelOnly.IsChanged);
        Assert.True(pixelOnly.PixelTriggered);
        Assert.False(pixelOnly.TextTriggered);

        var domOnly = _dualEngine.Evaluate(new DualDiffRequest(basePng, basePng, "Price $10", "Price $12", PixelThresholdPercent: 0.5));
        Assert.True(domOnly.IsChanged);
        Assert.False(domOnly.PixelTriggered);
        Assert.True(domOnly.TextTriggered);

        var belowThreshold = _dualEngine.Evaluate(new DualDiffRequest(basePng, changedPng, "Same", "Same", PixelThresholdPercent: 5.0));
        Assert.False(belowThreshold.IsChanged);
        Assert.False(belowThreshold.PixelTriggered);
        Assert.False(belowThreshold.TextTriggered);

        var zeroIdentical = _dualEngine.Evaluate(new DualDiffRequest(basePng, basePng, "Same", "Same", PixelThresholdPercent: 0.0));
        Assert.False(zeroIdentical.IsChanged);
        Assert.False(zeroIdentical.PixelTriggered);

        var zeroOnePixel = _dualEngine.Evaluate(new DualDiffRequest(basePng, changedPng, "Same", "Same", PixelThresholdPercent: 0.0));
        Assert.True(zeroOnePixel.IsChanged);
        Assert.True(zeroOnePixel.PixelTriggered);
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

    private static SKBitmap DecodeRgba(byte[] pngBytes)
    {
        var decoded = SKBitmap.Decode(pngBytes);
        Assert.NotNull(decoded);
        return decoded;
    }

    private static byte[] CreateSolidPng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(color);
        return EncodePng(bitmap);
    }

    private static byte[] CreatePngWithRect(int width, int height, SKColor background, SKRectI rect, SKColor fill)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(background);
        for (var y = rect.Top; y < rect.Bottom; y++)
        {
            for (var x = rect.Left; x < rect.Right; x++)
            {
                bitmap.SetPixel(x, y, fill);
            }
        }
        return EncodePng(bitmap);
    }

    private static byte[] CreateSplitVerticalPng(int width, int height, int splitX, SKColor left, SKColor right)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                bitmap.SetPixel(x, y, x < splitX ? left : right);
            }
        }
        return EncodePng(bitmap);
    }

    private static byte[] CreateSplitVerticalWithSinglePixelPng(
        int width, int height, int splitX, SKColor left, SKColor right, int px, int py, SKColor pixelColor)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                bitmap.SetPixel(x, y, x < splitX ? left : right);
            }
        }
        bitmap.SetPixel(px, py, pixelColor);
        return EncodePng(bitmap);
    }

    private static byte[] EncodePng(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
