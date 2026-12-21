namespace DiffWatch.Shared.DTOs;

public sealed record CreatePreviewRequest
{
    public string Url { get; init; } = string.Empty;
    public int SettleDelayMs { get; init; } = 1500;
}

public sealed record PreviewResponse(
    string ImageUrl,
    int ViewportWidth,
    int CapturedHeight,
    int FullPageHeight);

public sealed record TestSelectorRequest
{
    public string Url { get; init; } = string.Empty;
    public string CssSelector { get; init; } = string.Empty;
    public int SettleDelayMs { get; init; } = 1500;
}

public sealed record TestSelectorResponse(
    string ImageUrl,
    int MatchCount,
    string ExtractedText,
    int ImageWidth,
    int ImageHeight);
