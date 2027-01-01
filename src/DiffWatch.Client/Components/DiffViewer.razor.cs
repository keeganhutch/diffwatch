using System.Globalization;
using DiffWatch.Client.Services;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DiffWatch.Client.Components;

public partial class DiffViewer : ComponentBase, IAsyncDisposable
{
    private enum DiffMode
    {
        Overlay,
        SideBySide,
        Curtain,
        Text
    }

    private readonly record struct ImageDimensions(int Width, int Height);

    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public CheckRunDetailDto? Run { get; set; }
    [Parameter] public double PixelThresholdPercent { get; set; }
    [Parameter] public bool IsActiveBaseline { get; set; }
    [Parameter] public bool IsWatchRunning { get; set; }
    [Parameter] public bool IsLoading { get; set; }
    [Parameter] public string? ErrorMessage { get; set; }
    [Parameter] public string EditUrl { get; set; } = string.Empty;
    [Parameter] public EventCallback OnCheckNow { get; set; }
    [Parameter] public EventCallback OnRetry { get; set; }

    private ElementReference _overlayImgRef;
    private ElementReference _beforeImgRef;
    private ElementReference _afterImgRef;
    private ElementReference _curtainStageRef;
    private ElementReference _curtainReadoutRef;

    private IJSObjectReference? _jsModule;
    private IJSObjectReference? _curtainHandle;

    private Guid? _lastRunId;
    private Guid? _attachedCurtainRunId;
    private bool _showBaselineText;
    private bool _showRawText;
    private DiffMode _diffMode = DiffMode.Overlay;
    private List<TextDiffLineDto> _textDiffLines = [];
    private int _addedLineCount;
    private int _deletedLineCount;
    private ImageDimensions? _overlayDims;
    private ImageDimensions? _beforeDims;
    private ImageDimensions? _afterDims;
    private bool _disposed;

    protected override async Task OnParametersSetAsync()
    {
        var currentRunId = Run?.Id;
        if (currentRunId == _lastRunId)
        {
            return;
        }

        _lastRunId = currentRunId;
        _showBaselineText = false;
        _showRawText = false;
        _overlayDims = null;
        _beforeDims = null;
        _afterDims = null;
        _textDiffLines = RunFormatting.ParseTextDiff(Run?.TextDiffJson);
        (_addedLineCount, _deletedLineCount) = RunFormatting.CountTextDiffChanges(_textDiffLines);

        if (Run is not null && IsDiffRun(Run) && !HasVisualArtifacts(Run))
        {
            _diffMode = DiffMode.Text;
        }

        await DisposeCurtainHandleAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (ShouldAttachCurtain(Run?.Id))
        {
            var runId = Run!.Id;
            if (_attachedCurtainRunId != runId)
            {
                await AttachCurtainAsync(runId);
            }
        }
        else if (_curtainHandle is not null || _attachedCurtainRunId.HasValue)
        {
            await DisposeCurtainHandleAsync();
        }
    }

    private bool ShouldAttachCurtain(Guid? expectedRunId) =>
        !_disposed
        && !IsLoading
        && string.IsNullOrWhiteSpace(ErrorMessage)
        && Run is not null
        && Run.Id == expectedRunId
        && IsDiffRun(Run)
        && _diffMode == DiffMode.Curtain
        && HasComparisonPair(Run);

    private async Task HandleOverlayImageLoadedAsync()
    {
        var runId = Run?.Id;
        var dims = await MeasureImageAsync(_overlayImgRef);
        if (dims.HasValue && runId == Run?.Id)
        {
            _overlayDims = dims;
        }
    }

    private async Task HandleBeforeImageLoadedAsync()
    {
        var runId = Run?.Id;
        var dims = await MeasureImageAsync(_beforeImgRef);
        if (dims.HasValue && runId == Run?.Id)
        {
            _beforeDims = dims;
        }
    }

    private async Task HandleAfterImageLoadedAsync()
    {
        var runId = Run?.Id;
        var dims = await MeasureImageAsync(_afterImgRef);
        if (dims.HasValue && runId == Run?.Id)
        {
            _afterDims = dims;
        }
    }

    private async Task<ImageDimensions?> MeasureImageAsync(ElementReference imgRef)
    {
        if (_disposed)
        {
            return null;
        }

        try
        {
            var module = await EnsureJsModuleAsync();
            var result = await module.InvokeAsync<ImageDimensions>("getImageDimensions", imgRef);
            if (result.Width > 0 && result.Height > 0)
            {
                return result;
            }
        }
        catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException or JSException)
        {
            // ignore interop teardown while switching runs or navigating away
        }

        return null;
    }

    private async Task AttachCurtainAsync(Guid runId)
    {
        if (_disposed)
        {
            return;
        }

        await DisposeCurtainHandleAsync();
        // mark before awaiting so concurrent image-load re-renders cannot attach a duplicate slider
        _attachedCurtainRunId = runId;

        try
        {
            var module = await EnsureJsModuleAsync();
            var handle = await module.InvokeAsync<IJSObjectReference>(
                "attachCurtainSlider",
                _curtainStageRef,
                _curtainReadoutRef,
                50);

            if (!ShouldAttachCurtain(runId))
            {
                await DisposeJsHandleAsync(handle);
                if (_attachedCurtainRunId == runId)
                {
                    _attachedCurtainRunId = null;
                }

                return;
            }

            _curtainHandle = handle;
        }
        catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException or JSException)
        {
            if (_attachedCurtainRunId == runId)
            {
                _attachedCurtainRunId = null;
            }
        }
    }

    private async Task<IJSObjectReference> EnsureJsModuleAsync()
    {
        _jsModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "/js/curtainSlider.js");
        return _jsModule;
    }

    private string? FormatOverlayDimensions()
    {
        if (_afterDims.HasValue)
        {
            var baseText = FormatDimensions(_afterDims.Value);
            if (_beforeDims.HasValue && _beforeDims.Value.Height != _afterDims.Value.Height)
            {
                var deltaH = _afterDims.Value.Height - _beforeDims.Value.Height;
                return $"{baseText} ({FormatSignedPx(deltaH)} height)";
            }

            return baseText;
        }

        return _overlayDims.HasValue ? FormatDimensions(_overlayDims.Value) : null;
    }

    private string? FormatDimensionComparison()
    {
        if (!_beforeDims.HasValue || !_afterDims.HasValue)
        {
            return null;
        }

        var deltaW = _afterDims.Value.Width - _beforeDims.Value.Width;
        var deltaH = _afterDims.Value.Height - _beforeDims.Value.Height;

        if (deltaW == 0 && deltaH == 0)
        {
            return "Identical dimensions";
        }

        if (deltaW == 0)
        {
            return $"Height changed by {FormatSignedPx(deltaH)}";
        }

        if (deltaH == 0)
        {
            return $"Width changed by {FormatSignedPx(deltaW)}";
        }

        return $"Size changed by {FormatSignedPx(deltaW)} × {FormatSignedPx(deltaH)}";
    }

    private string? GetComparisonFrameStyle()
    {
        if (!_beforeDims.HasValue || !_afterDims.HasValue)
        {
            return null;
        }

        var maxW = Math.Max(_beforeDims.Value.Width, _afterDims.Value.Width);
        var maxH = Math.Max(_beforeDims.Value.Height, _afterDims.Value.Height);
        return string.Create(CultureInfo.InvariantCulture, $"aspect-ratio: {maxW} / {maxH};");
    }

    // scales narrower images down to the shared max width so before and after align 1:1 from top-left
    private string? GetScaledImageStyle(ImageDimensions? dims)
    {
        if (!dims.HasValue || !_beforeDims.HasValue || !_afterDims.HasValue)
        {
            return null;
        }

        var maxW = Math.Max(_beforeDims.Value.Width, _afterDims.Value.Width);
        if (maxW <= 0 || dims.Value.Width == maxW)
        {
            return null;
        }

        var widthPercent = (double)dims.Value.Width / maxW * 100.0;
        return string.Create(CultureInfo.InvariantCulture, $"width: {widthPercent:0.####}%;");
    }

    private static string FormatDimensions(ImageDimensions dims) => $"{dims.Width} × {dims.Height} px";

    private static string FormatSignedPx(int delta) => delta > 0 ? $"+{delta} px" : $"{delta} px";

    private static bool IsDiffRun(CheckRunDetailDto run) =>
        run.Status == CheckRunStatus.Changed || run.Status == CheckRunStatus.ChangedFiltered;

    private static bool HasVisualArtifacts(CheckRunDetailDto run) =>
        !string.IsNullOrWhiteSpace(run.DiffImageUrl) || !string.IsNullOrWhiteSpace(run.SnapshotUrl);

    private static bool HasComparisonPair(CheckRunDetailDto run) =>
        !string.IsNullOrWhiteSpace(run.PreviousSnapshotUrl) && !string.IsNullOrWhiteSpace(run.SnapshotUrl);

    private static string FormatExtractedText(string? extractedText) =>
        string.IsNullOrWhiteSpace(extractedText) ? "(no visible text extracted)" : extractedText;

    private static (string CssClass, string Gutter) GetDiffLineStyle(string? type) =>
        type?.ToLowerInvariant() switch
        {
            "inserted" => ("inserted", "+"),
            "deleted" => ("deleted", "-"),
            _ => ("unchanged", " ")
        };

    private static string? GetWordHighlightClass(string? type) =>
        type?.ToLowerInvariant() switch
        {
            "inserted" => "word-add",
            "deleted" => "word-del",
            _ => null
        };

    private static (string Label, string ModifierClass) GetAiVerdict(CheckRunDetailDto run)
    {
        if (!string.IsNullOrWhiteSpace(run.AiSummary)
            && run.AiSummary.Contains("fail-open", StringComparison.OrdinalIgnoreCase))
        {
            return ("AI fallback", string.Empty);
        }

        if (run.Status == CheckRunStatus.ChangedFiltered || run.AiShouldAlert == false)
        {
            return ("Filtered by AI", "is-filtered");
        }

        if (run.AiShouldAlert == true)
        {
            return ("AI alert", "is-alert");
        }

        return ("AI evaluation", string.Empty);
    }

    private async Task DisposeCurtainHandleAsync()
    {
        _attachedCurtainRunId = null;
        if (_curtainHandle is null)
        {
            return;
        }

        var handle = _curtainHandle;
        _curtainHandle = null;
        await DisposeJsHandleAsync(handle);
    }

    private static async Task DisposeJsHandleAsync(IJSObjectReference handle)
    {
        try
        {
            await handle.InvokeVoidAsync("dispose");
        }
        catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException or JSException)
        {
        }

        try
        {
            await handle.DisposeAsync();
        }
        catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisposeCurtainHandleAsync();

        if (_jsModule is not null)
        {
            try
            {
                await _jsModule.DisposeAsync();
            }
            catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException)
            {
            }

            _jsModule = null;
        }
    }
}
