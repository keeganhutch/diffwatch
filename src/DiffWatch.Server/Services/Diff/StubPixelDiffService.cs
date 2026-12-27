namespace DiffWatch.Server.Services.Diff;

// temporary stub until SkiaPixelDiffService is added in the pixel diff commit
public sealed class StubPixelDiffService : IPixelDiffService
{
    public PixelDiffResult Compare(
        byte[] baselinePng,
        byte[] currentPng,
        PixelDiffOptions? options = null) =>
        new(
            DiffPercent: 0.0,
            ChangedPixels: 0,
            TotalPixels: 0,
            DiffOverlayPng: [],
            DimensionsChanged: false);
}
