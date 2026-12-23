using DiffWatch.Client.Services;

namespace DiffWatch.Tests.Client;

public sealed class CropCoordinateMathTests
{
    // narrow laptop viewport (640px wide) scales 2x back to 1280px natural coordinates
    [Fact]
    public void NormalizeRenderedRect_NarrowLaptop_ScalesToNatural1280()
    {
        var box = CropCoordinateMath.NormalizeRenderedRect(
            startX: 50,
            startY: 100,
            endX: 250,
            endY: 220,
            renderedWidth: 640,
            renderedHeight: 360,
            naturalWidth: 1280,
            naturalHeight: 720);

        Assert.Equal(new CropBox(100, 200, 400, 240), box);
    }

    // wide desktop viewport renders 1:1 and non-integer widths avoid rounding overshoot
    [Fact]
    public void NormalizeRenderedRect_WideAndFractionalScales_StaysWithinBounds()
    {
        var oneToOne = CropCoordinateMath.NormalizeRenderedRect(
            startX: 12,
            startY: 24,
            endX: 1280,
            endY: 720,
            renderedWidth: 1280,
            renderedHeight: 720,
            naturalWidth: 1280,
            naturalHeight: 720);

        Assert.Equal(new CropBox(12, 24, 1268, 696), oneToOne);

        var fractional = CropCoordinateMath.NormalizeRenderedRect(
            startX: 0,
            startY: 0,
            endX: 913,
            endY: 513.5625,
            renderedWidth: 913,
            renderedHeight: 513.5625,
            naturalWidth: 1280,
            naturalHeight: 720);

        Assert.InRange(fractional.X, 0, 1279);
        Assert.InRange(fractional.Y, 0, 719);
        Assert.True(fractional.Width >= 1 && fractional.X + fractional.Width <= 1280);
        Assert.True(fractional.Height >= 1 && fractional.Y + fractional.Height <= 720);
        Assert.Equal(new CropBox(0, 0, 1280, 720), fractional);
    }

    [Fact]
    public void NormalizeRenderedRect_ReverseDragAndOutOfBounds_ClampsCleanly()
    {
        var box = CropCoordinateMath.NormalizeRenderedRect(
            startX: 700,
            startY: 400,
            endX: -20,
            endY: 180,
            renderedWidth: 640,
            renderedHeight: 360,
            naturalWidth: 1280,
            naturalHeight: 720);

        Assert.Equal(new CropBox(0, 360, 1280, 360), box);
    }

    // scrolled tall page preserves vertical natural coordinate mapping
    [Fact]
    public void NormalizeRenderedRect_TallPreview_MapsVerticalCoordinates()
    {
        var box = CropCoordinateMath.NormalizeRenderedRect(
            startX: 80,
            startY: 1200,
            endX: 400,
            endY: 1350,
            renderedWidth: 640,
            renderedHeight: 2000,
            naturalWidth: 1280,
            naturalHeight: 4000);

        Assert.Equal(new CropBox(160, 2400, 640, 300), box);
    }

    [Fact]
    public void ClampNaturalBox_ClampsOriginAndExtentToImageBounds()
    {
        var clamped = CropCoordinateMath.ClampNaturalBox(-5, 715, 2000, 50, 1280, 720);
        Assert.Equal(new CropBox(0, 715, 1280, 5), clamped);

        var pastRightEdge = CropCoordinateMath.ClampNaturalBox(1280, 800, 0, -10, 1280, 720);
        Assert.Equal(new CropBox(1279, 719, 1, 1), pastRightEdge);
    }

    [Fact]
    public void ToPercentRect_ComputesViewportIndependentPercentages()
    {
        var pct = CropCoordinateMath.ToPercentRect(new CropBox(320, 180, 640, 360), 1280, 720);

        Assert.Equal(25, pct.LeftPercent, precision: 4);
        Assert.Equal(25, pct.TopPercent, precision: 4);
        Assert.Equal(50, pct.WidthPercent, precision: 4);
        Assert.Equal(50, pct.HeightPercent, precision: 4);
    }
}
