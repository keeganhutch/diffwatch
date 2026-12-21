using System.Buffers.Binary;
using DiffWatch.Shared.Enums;

namespace DiffWatch.Server.Services.Capture;

// capture request/response models and contracts for dual Image + DOM capture

public sealed record CaptureBoundingBox(int X, int Y, int Width, int Height);

public sealed record CaptureRequest(
    string Url,
    SelectorMode SelectorMode,
    CaptureBoundingBox? Crop = null,
    string? CssSelector = null,
    int SettleDelayMs = 1500,
    TimeSpan? Timeout = null);

public sealed record CaptureResult(
    byte[] ScreenshotPng,
    string ExtractedText,
    int ImageWidth,
    int ImageHeight,
    int DurationMs);

public sealed record PreviewCaptureResult(
    byte[] ScreenshotPng,
    int ViewportWidth,
    int CapturedHeight,
    int FullPageHeight,
    int DurationMs);

public sealed record SelectorTestResult(
    byte[] ScreenshotPng,
    string ExtractedText,
    int MatchCount,
    int ImageWidth,
    int ImageHeight,
    int DurationMs);

public sealed class CaptureElementNotFoundException(
    string cssSelector,
    string? message = null,
    Exception? innerException = null)
    : Exception(message ?? $"No visible element matched CSS selector '{cssSelector}'.", innerException)
{
    public string CssSelector { get; } = cssSelector;
}

// reads width and height directly from the PNG IHDR chunk without decoding pixels
public static class PngHeaderReader
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> IhdrChunkType => "IHDR"u8;

    public static (int Width, int Height) ReadDimensions(ReadOnlySpan<byte> pngBytes)
    {
        if (pngBytes.Length < 24
            || !pngBytes[..8].SequenceEqual(PngSignature)
            || !pngBytes.Slice(12, 4).SequenceEqual(IhdrChunkType))
        {
            throw new InvalidDataException("Buffer does not contain a valid PNG IHDR header.");
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(pngBytes.Slice(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(pngBytes.Slice(20, 4));
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"PNG IHDR reported non-positive dimensions ({width}x{height}).");
        }

        return (width, height);
    }
}

public interface IPageCaptureService
{
    Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken = default);

    Task<PreviewCaptureResult> CapturePreviewAsync(
        string url,
        int settleDelayMs = 1500,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    Task<SelectorTestResult> TestSelectorAsync(
        string url,
        string cssSelector,
        int settleDelayMs = 1500,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}
