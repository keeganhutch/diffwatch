using SkiaSharp;

namespace DiffWatch.Server.Services.Diff;

// compares two PNGs using SkiaSharp for decoding, alpha flattening, padding, and overlay compositing.
// SkiaSharp is a 2D drawing library with no built-in perceptual diff, so only the YIQ distance
// formula and 3x3 anti-aliasing check live here in C# (using similar algorithms to pixelmatch)
public sealed class SkiaPixelDiffService : IPixelDiffService
{
    // standard pixelmatch scaling constant for squared YIQ color distance
    private const double MaxYiqDeltaScale = 35215.0;

    // translucent #FF2D55 highlight drawn over changed pixels (~55% opacity)
    private static readonly SKColor HighlightColor = new(255, 45, 85, 140);

    // dark slate background (#1A1D24) shown under highlight where current image is smaller than baseline
    private static readonly SKColor RemovedAreaBase = new(26, 29, 36);

    public PixelDiffResult Compare(
        byte[] baselinePng,
        byte[] currentPng,
        PixelDiffOptions? options = null)
    {
        if (baselinePng is null || baselinePng.Length == 0)
        {
            throw new ArgumentException("Baseline PNG bytes must not be empty.", nameof(baselinePng));
        }

        if (currentPng is null || currentPng.Length == 0)
        {
            throw new ArgumentException("Current PNG bytes must not be empty.", nameof(currentPng));
        }

        var effectiveOptions = options ?? new PixelDiffOptions();
        if (double.IsNaN(effectiveOptions.ColorThreshold)
            || double.IsInfinity(effectiveOptions.ColorThreshold)
            || effectiveOptions.ColorThreshold < 0.0
            || effectiveOptions.ColorThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ColorThreshold must be finite and between 0 and 1.");
        }

        using var baseline = DecodeOpaqueBitmap(baselinePng, "baseline");
        using var current = DecodeOpaqueBitmap(currentPng, "current");

        var maxWidth = Math.Max(baseline.Width, current.Width);
        var maxHeight = Math.Max(baseline.Height, current.Height);
        var dimensionsChanged = baseline.Width != current.Width || baseline.Height != current.Height;
        var totalPixels = maxWidth * maxHeight;
        var maxDelta = MaxYiqDeltaScale * effectiveOptions.ColorThreshold * effectiveOptions.ColorThreshold;

        var baselineGrid = new PixelGrid(baseline.Pixels, baseline.Width, baseline.Height);
        var currentGrid = new PixelGrid(current.Pixels, current.Width, current.Height);
        var highlightMask = new SKColor[totalPixels];
        var changedPixels = 0;

        for (var y = 0; y < maxHeight; y++)
        {
            for (var x = 0; x < maxWidth; x++)
            {
                if (!baselineGrid.Contains(x, y) || !currentGrid.Contains(x, y))
                {
                    changedPixels++;
                    highlightMask[(y * maxWidth) + x] = HighlightColor;
                    continue;
                }

                var delta = YiqDelta(baselineGrid.At(x, y), currentGrid.At(x, y));
                if (delta <= maxDelta)
                {
                    continue;
                }

                var isAntiAliased = effectiveOptions.DetectAntiAliasing
                    && (IsAntialiased(baselineGrid, x, y, currentGrid)
                        || IsAntialiased(currentGrid, x, y, baselineGrid));

                if (!isAntiAliased)
                {
                    changedPixels++;
                    highlightMask[(y * maxWidth) + x] = HighlightColor;
                }
            }
        }

        var diffPercent = totalPixels == 0 ? 0.0 : (double)changedPixels / totalPixels * 100.0;
        var overlayPng = BuildOverlayPng(current, highlightMask, maxWidth, maxHeight);

        return new PixelDiffResult(
            DiffPercent: diffPercent,
            ChangedPixels: changedPixels,
            TotalPixels: totalPixels,
            DiffOverlayPng: overlayPng,
            DimensionsChanged: dimensionsChanged);
    }

    // lets SkiaSharp decode and flatten transparency onto white so hidden RGB bytes under alpha=0 compare equal
    private static SKBitmap DecodeOpaqueBitmap(byte[] pngBytes, string label)
    {
        using var data = SKData.CreateCopy(pngBytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
        {
            throw new InvalidDataException($"Could not decode {label} PNG bytes.");
        }

        using var decoded = SKBitmap.Decode(codec);
        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            throw new InvalidDataException($"Could not decode {label} PNG bytes.");
        }

        var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var opaque = new SKBitmap(info);
        using var canvas = new SKCanvas(opaque);
        using var sourceImage = SKImage.FromBitmap(decoded);
        canvas.Clear(SKColors.White);
        canvas.DrawImage(sourceImage, 0, 0, SKSamplingOptions.Default);
        canvas.Flush();
        return opaque;
    }

    // lets SkiaSharp handle top-left padding, dark base for removed pixels, and translucent highlight blending
    private static byte[] BuildOverlayPng(SKBitmap current, SKColor[] highlightMask, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var overlay = new SKBitmap(info);
        using var canvas = new SKCanvas(overlay);
        using var currentImage = SKImage.FromBitmap(current);
        using var maskBitmap = new SKBitmap(info) { Pixels = highlightMask };
        using var maskImage = SKImage.FromBitmap(maskBitmap);

        canvas.Clear(RemovedAreaBase);
        canvas.DrawImage(currentImage, 0, 0, SKSamplingOptions.Default);
        canvas.DrawImage(maskImage, 0, 0, SKSamplingOptions.Default);
        canvas.Flush();

        using var overlayImage = SKImage.FromBitmap(overlay);
        using var data = overlayImage.Encode(SKEncodedImageFormat.Png, 100);
        if (data is null)
        {
            throw new InvalidOperationException("Failed to encode diff overlay bitmap as PNG.");
        }

        return data.ToArray();
    }

    // perceptual color distance in YIQ space (matches pixelmatch so human-visible changes weigh more than subtle tint shifts)
    private static double YiqDelta(SKColor a, SKColor b)
    {
        if (a == b)
        {
            return 0;
        }

        double dr = a.Red - b.Red;
        double dg = a.Green - b.Green;
        double db = a.Blue - b.Blue;

        var y = (dr * 0.29889531) + (dg * 0.58662247) + (db * 0.11448223);
        var i = (dr * 0.59597799) - (dg * 0.27417610) - (db * 0.32180189);
        var q = (dr * 0.21147017) - (dg * 0.52261711) + (db * 0.31114694);

        return (0.5053 * y * y) + (0.299 * i * i) + (0.1957 * q * q);
    }

    // signed brightness difference so the 3x3 anti-aliasing check can tell darker neighbors from brighter ones
    private static double BrightnessDelta(SKColor a, SKColor b)
    {
        double dr = a.Red - b.Red;
        double dg = a.Green - b.Green;
        double db = a.Blue - b.Blue;
        return (dr * 0.29889531) + (dg * 0.58662247) + (db * 0.11448223);
    }

    // pixelmatch's 3x3 Vysniauskas heuristic: ignores 1px font/border smoothing pixels between two flat regions
    private static bool IsAntialiased(PixelGrid image, int x, int y, PixelGrid otherImage)
    {
        var x0 = Math.Max(x - 1, 0);
        var y0 = Math.Max(y - 1, 0);
        var x2 = Math.Min(x + 1, image.Width - 1);
        var y2 = Math.Min(y + 1, image.Height - 1);

        var zeroes = (x == x0 || x == x2 || y == y0 || y == y2) ? 1 : 0;
        var min = 0.0;
        var max = 0.0;
        var minX = 0;
        var minY = 0;
        var maxX = 0;
        var maxY = 0;
        var center = image.At(x, y);

        for (var ny = y0; ny <= y2; ny++)
        {
            for (var nx = x0; nx <= x2; nx++)
            {
                if (nx == x && ny == y)
                {
                    continue;
                }

                var delta = BrightnessDelta(center, image.At(nx, ny));
                if (delta == 0)
                {
                    zeroes++;
                    if (zeroes > 2)
                    {
                        return false;
                    }
                }
                else if (delta < min)
                {
                    min = delta;
                    minX = nx;
                    minY = ny;
                }
                else if (delta > max)
                {
                    max = delta;
                    maxX = nx;
                    maxY = ny;
                }
            }
        }

        if (min == 0 || max == 0)
        {
            return false;
        }

        return (HasManySiblings(image, minX, minY) && HasManySiblings(otherImage, minX, minY))
            || (HasManySiblings(image, maxX, maxY) && HasManySiblings(otherImage, maxX, maxY));
    }

    private static bool HasManySiblings(PixelGrid image, int x, int y)
    {
        if (!image.Contains(x, y))
        {
            return false;
        }

        var x0 = Math.Max(x - 1, 0);
        var y0 = Math.Max(y - 1, 0);
        var x2 = Math.Min(x + 1, image.Width - 1);
        var y2 = Math.Min(y + 1, image.Height - 1);

        var zeroes = (x == x0 || x == x2 || y == y0 || y == y2) ? 1 : 0;
        var center = image.At(x, y);

        for (var ny = y0; ny <= y2; ny++)
        {
            for (var nx = x0; nx <= x2; nx++)
            {
                if (nx == x && ny == y)
                {
                    continue;
                }

                if (image.At(nx, ny) == center)
                {
                    zeroes++;
                    if (zeroes >= 3)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private readonly record struct PixelGrid(SKColor[] Pixels, int Width, int Height)
    {
        public bool Contains(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;
        public SKColor At(int x, int y) => Pixels[(y * Width) + x];
    }
}
