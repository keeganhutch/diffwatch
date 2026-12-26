using DiffWatch.Client.Services;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Components;

namespace DiffWatch.Client.Pages;

public partial class WatchEditor : ComponentBase
{
    [Inject] private DiffWatchApiClient ApiClient { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    [Parameter] public Guid? Id { get; set; }

    private bool IsEditMode => Id.HasValue;

    private string _name = string.Empty;
    private string _url = string.Empty;
    private SelectorMode _selectorMode = SelectorMode.Box;
    private int? _cropX;
    private int? _cropY;
    private int? _cropW;
    private int? _cropH;
    private string? _cssSelector;
    private int _settleDelayMs = 1500;
    private double _pixelThresholdPercent = 0.1;
    private int _intervalMinutes = 5;
    private bool _enabled = true;
    private string? _aiPrompt;
    private string? _recipientEmailOverride;
    private string? _baselineSnapshotUrl;

    // tracks original target values in edit mode so we can warn before baseline reset
    private string _origUrl = string.Empty;
    private SelectorMode _origSelectorMode;
    private int? _origCropX;
    private int? _origCropY;
    private int? _origCropW;
    private int? _origCropH;
    private string? _origCssSelector;

    private PreviewResponse? _preview;
    private TestSelectorResponse? _selectorResult;

    private bool _loading;
    private bool _loadFailed;
    private bool _saving;
    private bool _capturingPreview;
    private bool _testingSelector;

    private string? _errorMessage;
    private string? _previewError;
    private string? _selectorError;
    private Dictionary<string, string[]> _fieldErrors = new(StringComparer.OrdinalIgnoreCase);

    private bool WillResetBaseline
    {
        get
        {
            if (!IsEditMode || _loading || _loadFailed)
            {
                return false;
            }

            var currentUrl = _url.Trim();
            var currentCss = _selectorMode == SelectorMode.Css ? (_cssSelector ?? string.Empty).Trim() : null;

            return !string.Equals(_origUrl, currentUrl, StringComparison.Ordinal)
                   || _origSelectorMode != _selectorMode
                   || (_selectorMode == SelectorMode.Box
                       && (_origCropX != _cropX
                           || _origCropY != _cropY
                           || _origCropW != _cropW
                           || _origCropH != _cropH))
                   || (_selectorMode == SelectorMode.Css
                       && !string.Equals(_origCssSelector, currentCss, StringComparison.Ordinal));
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        ResetMessages();
        _preview = null;
        _selectorResult = null;
        _loadFailed = false;

        if (!Id.HasValue)
        {
            _loading = false;
            return;
        }

        _loading = true;
        try
        {
            var watch = await ApiClient.GetWatchAsync(Id.Value);
            _name = watch.Name;
            _url = watch.Url;
            _selectorMode = watch.SelectorMode;
            _cropX = watch.CropX;
            _cropY = watch.CropY;
            _cropW = watch.CropW;
            _cropH = watch.CropH;
            _cssSelector = watch.CssSelector;
            _settleDelayMs = watch.SettleDelayMs;
            _pixelThresholdPercent = watch.PixelThresholdPercent;
            _intervalMinutes = watch.IntervalMinutes;
            _enabled = watch.Enabled;
            _aiPrompt = watch.AiPrompt;
            _recipientEmailOverride = watch.RecipientEmailOverride;
            _baselineSnapshotUrl = watch.BaselineSnapshotUrl;

            _origUrl = watch.Url;
            _origSelectorMode = watch.SelectorMode;
            _origCropX = watch.CropX;
            _origCropY = watch.CropY;
            _origCropW = watch.CropW;
            _origCropH = watch.CropH;
            _origCssSelector = watch.CssSelector;
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            _errorMessage = $"Failed to load watch: {ex.Message}";
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task CapturePreviewAsync()
    {
        _previewError = null;
        _capturingPreview = true;

        try
        {
            _preview = await ApiClient.CapturePreviewAsync(new CreatePreviewRequest
            {
                Url = _url,
                SettleDelayMs = _settleDelayMs
            });
        }
        catch (ApiException ex)
        {
            _previewError = FormatApiError(ex);
        }
        catch (Exception ex)
        {
            _previewError = ex.Message;
        }
        finally
        {
            _capturingPreview = false;
        }
    }

    private async Task TestSelectorAsync()
    {
        _selectorError = null;
        _testingSelector = true;

        try
        {
            _selectorResult = await ApiClient.TestSelectorAsync(new TestSelectorRequest
            {
                Url = _url,
                CssSelector = _cssSelector ?? string.Empty,
                SettleDelayMs = _settleDelayMs
            });
        }
        catch (ApiException ex)
        {
            _selectorError = FormatApiError(ex);
        }
        catch (Exception ex)
        {
            _selectorError = ex.Message;
        }
        finally
        {
            _testingSelector = false;
        }
    }

    private void SelectFullViewport()
    {
        _cropX = 0;
        _cropY = 0;
        _cropW = _preview?.ViewportWidth ?? 1280;
        _cropH = _preview is not null ? Math.Min(_preview.CapturedHeight, 720) : 720;
    }

    private void ClearCrop()
    {
        _cropX = null;
        _cropY = null;
        _cropW = null;
        _cropH = null;
    }

    private async Task SaveWatchAsync()
    {
        ResetMessages();
        _saving = true;

        try
        {
            if (IsEditMode)
            {
                var request = new UpdateWatchRequest
                {
                    Name = _name,
                    Url = _url,
                    SelectorMode = _selectorMode,
                    CropX = _selectorMode == SelectorMode.Box ? _cropX : null,
                    CropY = _selectorMode == SelectorMode.Box ? _cropY : null,
                    CropW = _selectorMode == SelectorMode.Box ? _cropW : null,
                    CropH = _selectorMode == SelectorMode.Box ? _cropH : null,
                    CssSelector = _selectorMode == SelectorMode.Css ? _cssSelector : null,
                    SettleDelayMs = _settleDelayMs,
                    PixelThresholdPercent = _pixelThresholdPercent,
                    IntervalMinutes = _intervalMinutes,
                    Enabled = _enabled,
                    AiPrompt = _aiPrompt,
                    RecipientEmailOverride = _recipientEmailOverride
                };

                await ApiClient.UpdateWatchAsync(Id!.Value, request);
            }
            else
            {
                var request = new CreateWatchRequest
                {
                    Name = _name,
                    Url = _url,
                    SelectorMode = _selectorMode,
                    CropX = _selectorMode == SelectorMode.Box ? _cropX : null,
                    CropY = _selectorMode == SelectorMode.Box ? _cropY : null,
                    CropW = _selectorMode == SelectorMode.Box ? _cropW : null,
                    CropH = _selectorMode == SelectorMode.Box ? _cropH : null,
                    CssSelector = _selectorMode == SelectorMode.Css ? _cssSelector : null,
                    SettleDelayMs = _settleDelayMs,
                    PixelThresholdPercent = _pixelThresholdPercent,
                    IntervalMinutes = _intervalMinutes,
                    Enabled = _enabled,
                    AiPrompt = _aiPrompt,
                    RecipientEmailOverride = _recipientEmailOverride
                };

                await ApiClient.CreateWatchAsync(request);
            }

            Navigation.NavigateTo("/");
        }
        catch (ApiException ex)
        {
            _errorMessage = ex.Message;
            _fieldErrors = new Dictionary<string, string[]>(ex.FieldErrors, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _saving = false;
        }
    }

    private void ResetMessages()
    {
        _errorMessage = null;
        _previewError = null;
        _selectorError = null;
        _fieldErrors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
    }

    private string? GetError(string fieldName) =>
        _fieldErrors.TryGetValue(fieldName, out var errors) && errors.Length > 0
            ? string.Join(" ", errors)
            : null;

    private string InputClass(string fieldName, bool mono = false)
    {
        var invalid = GetError(fieldName) is not null ? " is-invalid" : string.Empty;
        var font = mono ? " mono" : string.Empty;
        return $"field-input{font}{invalid}";
    }

    private string TextareaClass(string fieldName) =>
        GetError(fieldName) is not null ? "field-textarea is-invalid" : "field-textarea";

    private static string FormatApiError(ApiException ex)
    {
        if (ex.FieldErrors.Count == 0)
        {
            return ex.Message;
        }

        var details = ex.FieldErrors
            .SelectMany(kvp => kvp.Value)
            .Distinct()
            .ToArray();

        return details.Length > 0 ? string.Join(" ", details) : ex.Message;
    }
}
