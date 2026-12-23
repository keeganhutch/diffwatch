namespace DiffWatch.Client.Services;

public readonly record struct CropBox(int X, int Y, int Width, int Height);

public readonly record struct CropPercentRect(
    double LeftPercent,
    double TopPercent,
    double WidthPercent,
    double HeightPercent);

public static class CropCoordinateMath
{
    // maps rendered drag endpoints to natural pixel coordinates without exceeding image bounds
    public static CropBox NormalizeRenderedRect(
        double startX,
        double startY,
        double endX,
        double endY,
        double renderedWidth,
        double renderedHeight,
        int naturalWidth,
        int naturalHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(renderedWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(renderedHeight, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(naturalWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(naturalHeight, 0);

        startX = Math.Clamp(startX, 0, renderedWidth);
        endX = Math.Clamp(endX, 0, renderedWidth);
        startY = Math.Clamp(startY, 0, renderedHeight);
        endY = Math.Clamp(endY, 0, renderedHeight);

        var minX = Math.Min(startX, endX);
        var maxX = Math.Max(startX, endX);
        var minY = Math.Min(startY, endY);
        var maxY = Math.Max(startY, endY);

        var scaleX = naturalWidth / renderedWidth;
        var scaleY = naturalHeight / renderedHeight;

        var x1 = (int)Math.Round(minX * scaleX);
        var x2 = (int)Math.Round(maxX * scaleX);
        var y1 = (int)Math.Round(minY * scaleY);
        var y2 = (int)Math.Round(maxY * scaleY);

        var x = Math.Clamp(x1, 0, naturalWidth - 1);
        var w = Math.Clamp(x2 - x, 1, naturalWidth - x);
        var y = Math.Clamp(y1, 0, naturalHeight - 1);
        var h = Math.Clamp(y2 - y, 1, naturalHeight - y);

        return new CropBox(x, y, w, h);
    }

    public static CropBox ClampNaturalBox(
        int x,
        int y,
        int width,
        int height,
        int naturalWidth,
        int naturalHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(naturalWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(naturalHeight, 0);

        var clampedX = Math.Clamp(x, 0, naturalWidth - 1);
        var clampedY = Math.Clamp(y, 0, naturalHeight - 1);
        var clampedW = Math.Clamp(width, 1, naturalWidth - clampedX);
        var clampedH = Math.Clamp(height, 1, naturalHeight - clampedY);

        return new CropBox(clampedX, clampedY, clampedW, clampedH);
    }

    public static CropPercentRect ToPercentRect(CropBox box, int naturalWidth, int naturalHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(naturalWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(naturalHeight, 0);

        var left = Math.Clamp(box.X * 100.0 / naturalWidth, 0, 100);
        var top = Math.Clamp(box.Y * 100.0 / naturalHeight, 0, 100);
        var width = Math.Clamp(box.Width * 100.0 / naturalWidth, 0, 100 - left);
        var height = Math.Clamp(box.Height * 100.0 / naturalHeight, 0, 100 - top);

        return new CropPercentRect(left, top, width, height);
    }
}
