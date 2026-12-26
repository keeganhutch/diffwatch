using System.Globalization;
using DiffWatch.Client.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DiffWatch.Client.Components;

public partial class BoundingBoxCropper : ComponentBase, IAsyncDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter, EditorRequired] public string ImageUrl { get; set; } = string.Empty;
    [Parameter] public int NaturalWidth { get; set; } = 1280;
    [Parameter] public int NaturalHeight { get; set; } = 720;
    [Parameter] public int FullPageHeight { get; set; }

    [Parameter] public int? CropX { get; set; }
    [Parameter] public EventCallback<int?> CropXChanged { get; set; }
    [Parameter] public int? CropY { get; set; }
    [Parameter] public EventCallback<int?> CropYChanged { get; set; }
    [Parameter] public int? CropW { get; set; }
    [Parameter] public EventCallback<int?> CropWChanged { get; set; }
    [Parameter] public int? CropH { get; set; }
    [Parameter] public EventCallback<int?> CropHChanged { get; set; }
    [Parameter] public EventCallback<CropBox?> OnSelectionChanged { get; set; }

    private ElementReference _containerRef;
    private ElementReference _imgRef;
    private ElementReference _draftRef;

    private IJSObjectReference? _jsModule;
    private IJSObjectReference? _cropperHandle;
    private DotNetObjectReference<BoundingBoxCropper>? _dotNetRef;

    private string? _lastImageUrl;
    private string? _attachedImageUrl;
    private bool _imageLoaded;
    private bool _disposed;

    protected override async Task OnParametersSetAsync()
    {
        if (!string.Equals(_lastImageUrl, ImageUrl, StringComparison.Ordinal))
        {
            _lastImageUrl = ImageUrl;
            _imageLoaded = false;
            await DisposeCropperHandleAsync();
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_imageLoaded
            && !string.IsNullOrWhiteSpace(ImageUrl)
            && !string.Equals(_attachedImageUrl, ImageUrl, StringComparison.Ordinal))
        {
            await AttachCropperAsync();
        }
    }

    private async Task HandleImageLoadedAsync()
    {
        if (_disposed)
        {
            return;
        }

        _imageLoaded = true;
        await AttachCropperAsync();
    }

    private async Task AttachCropperAsync()
    {
        if (_disposed || string.IsNullOrWhiteSpace(ImageUrl))
        {
            return;
        }

        await DisposeCropperHandleAsync();

        try
        {
            _jsModule ??= await JS.InvokeAsync<IJSObjectReference>("import", "/js/cropper.js");
            _dotNetRef ??= DotNetObjectReference.Create(this);
            _cropperHandle = await _jsModule.InvokeAsync<IJSObjectReference>(
                "attachCropper",
                _containerRef,
                _imgRef,
                _draftRef,
                _dotNetRef);
            _attachedImageUrl = ImageUrl;
        }
        catch (Exception ex) when (ex is JSDisconnectedException or ObjectDisposedException or JSException)
        {
            // ignore interop teardown while navigating away
        }
    }

    [JSInvokable]
    public async Task OnCropDragEnd(
        double startX,
        double startY,
        double endX,
        double endY,
        double renderedWidth,
        double renderedHeight,
        int naturalWidth,
        int naturalHeight)
    {
        if (renderedWidth <= 0 || renderedHeight <= 0 || naturalWidth <= 0 || naturalHeight <= 0)
        {
            return;
        }

        var box = CropCoordinateMath.NormalizeRenderedRect(
            startX, startY, endX, endY, renderedWidth, renderedHeight, naturalWidth, naturalHeight);

        CropX = box.X;
        CropY = box.Y;
        CropW = box.Width;
        CropH = box.Height;

        await CropXChanged.InvokeAsync(box.X);
        await CropYChanged.InvokeAsync(box.Y);
        await CropWChanged.InvokeAsync(box.Width);
        await CropHChanged.InvokeAsync(box.Height);
        await OnSelectionChanged.InvokeAsync(box);
    }

    private bool TryGetCommittedBox(out CropBox box)
    {
        if (NaturalWidth > 0 && NaturalHeight > 0
            && CropX.HasValue && CropY.HasValue && CropW is > 0 && CropH is > 0)
        {
            box = CropCoordinateMath.ClampNaturalBox(
                CropX.Value, CropY.Value, CropW.Value, CropH.Value, NaturalWidth, NaturalHeight);
            return true;
        }

        box = default;
        return false;
    }

    private static string BuildOverlayStyle(CropPercentRect pct) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"left:{pct.LeftPercent:0.####}%;top:{pct.TopPercent:0.####}%;width:{pct.WidthPercent:0.####}%;height:{pct.HeightPercent:0.####}%;");

    private async Task DisposeCropperHandleAsync()
    {
        _attachedImageUrl = null;
        if (_cropperHandle is null)
        {
            return;
        }

        var handle = _cropperHandle;
        _cropperHandle = null;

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
        await DisposeCropperHandleAsync();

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

        _dotNetRef?.Dispose();
        _dotNetRef = null;
    }
}
