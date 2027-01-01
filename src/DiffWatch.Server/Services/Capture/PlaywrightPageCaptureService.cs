using System.Diagnostics;
using DiffWatch.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;

namespace DiffWatch.Server.Services.Capture;

// page readiness pipeline + dual-mode (Visual Bounding Box & CSS Selector) Image + DOM capture
public sealed class PlaywrightPageCaptureService(
    IBrowserSessionManager browserSessionManager,
    ILogger<PlaywrightPageCaptureService> logger) : IPageCaptureService
{
    public const int ViewportWidth = 1280;
    public const int ViewportHeight = 720;
    public const int MaxFullPageHeight = 12000;

    private const float NetworkIdleFallbackTimeoutMs = 5000f;
    private const int FontsReadyTimeoutMs = 5000;
    private const float SelectorVisibleTimeoutMs = 5000f;

    private const string DomExtractionResourceName = "DiffWatch.Server.Services.Capture.dom-extraction.js";
    private static readonly string DomExtractionScript = LoadEmbeddedScript(DomExtractionResourceName);

    private const string MeasureFullPageHeightScript = """
        () => Math.max(
            document.body ? document.body.scrollHeight : 0,
            document.documentElement ? document.documentElement.scrollHeight : 0,
            document.documentElement ? document.documentElement.clientHeight : 0,
            1
        )
        """;

    // races document.fonts.ready against a timeout and aborts stalled fonts so ScreenshotAsync won't hang
    private const string WaitForFontsScript = """
        async (timeoutMs) => {
            if (!document.fonts || !document.fonts.ready) {
                return false;
            }
            const timedOut = await Promise.race([
                document.fonts.ready.then(() => false).catch(() => false),
                new Promise(resolve => setTimeout(() => resolve(true), timeoutMs))
            ]);
            if (timedOut) {
                try { window.stop(); } catch {}
                try {
                    for (const font of Array.from(document.fonts)) {
                        if (font.status === 'loading') {
                            document.fonts.delete(font);
                        }
                    }
                } catch {}
            }
            return timedOut;
        }
        """;

    public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.SelectorMode switch
        {
            SelectorMode.Box => CaptureBoundingBoxAsync(request, cancellationToken),
            SelectorMode.Css => CaptureCssSelectorAsync(request, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(request), $"Unsupported selector mode '{request.SelectorMode}'.")
        };
    }

    public async Task<PreviewCaptureResult> CapturePreviewAsync(
        string url,
        int settleDelayMs = 1500,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ValidateCommonInputs(url, nameof(url), settleDelayMs, timeout);
        var stopwatch = Stopwatch.StartNew();

        return await browserSessionManager.ExecuteInContextAsync(
            async (context, ct) =>
            {
                var page = await OpenReadyPageAsync(context, url, settleDelayMs, ct);
                var fullPageHeight = await MeasurePageHeightAsync(page);
                var capturedHeight = Math.Min(fullPageHeight, MaxFullPageHeight);
                var pngBytes = await ScreenshotClipAsync(page, 0, 0, ViewportWidth, capturedHeight);
                var (width, height) = PngHeaderReader.ReadDimensions(pngBytes);

                return new PreviewCaptureResult(pngBytes, width, height, fullPageHeight, (int)stopwatch.ElapsedMilliseconds);
            },
            CreateCaptureContextOptions(),
            timeout,
            cancellationToken);
    }

    public async Task<SelectorTestResult> TestSelectorAsync(
        string url,
        string cssSelector,
        int settleDelayMs = 1500,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cssSelector);
        ValidateCommonInputs(url, nameof(url), settleDelayMs, timeout);
        var stopwatch = Stopwatch.StartNew();

        return await browserSessionManager.ExecuteInContextAsync(
            async (context, ct) =>
            {
                var page = await OpenReadyPageAsync(context, url, settleDelayMs, ct);
                var (pngBytes, text, matchCount) = await CaptureLocatorAsync(page, cssSelector, ct);
                var (width, height) = PngHeaderReader.ReadDimensions(pngBytes);

                return new SelectorTestResult(pngBytes, text, matchCount, width, height, (int)stopwatch.ElapsedMilliseconds);
            },
            CreateCaptureContextOptions(),
            timeout,
            cancellationToken);
    }

    private async Task<CaptureResult> CaptureBoundingBoxAsync(CaptureRequest request, CancellationToken cancellationToken)
    {
        if (request.Crop is null)
        {
            throw new ArgumentException("Bounding box crop is required when SelectorMode is Box.", nameof(request));
        }

        var crop = NormalizeBoundingBox(request.Crop);
        ValidateCommonInputs(request.Url, nameof(request), request.SettleDelayMs, request.Timeout);
        var stopwatch = Stopwatch.StartNew();

        return await browserSessionManager.ExecuteInContextAsync(
            async (context, ct) =>
            {
                var page = await OpenReadyPageAsync(context, request.Url, request.SettleDelayMs, ct);

                // clamp height to the rendered page so screenshot clipping and DOM extraction use the same box
                var effectivePageHeight = Math.Min(await MeasurePageHeightAsync(page), MaxFullPageHeight);
                if (crop.Y >= effectivePageHeight)
                {
                    throw new InvalidOperationException(
                        $"Bounding box starting at Y={crop.Y} lies outside the captured page height ({effectivePageHeight}px).");
                }

                var heightToCapture = Math.Min(crop.Height, effectivePageHeight - crop.Y);
                var pngBytes = await ScreenshotClipAsync(page, crop.X, crop.Y, crop.Width, heightToCapture);
                var box = new { x = crop.X, y = crop.Y, width = crop.Width, height = heightToCapture };
                var extractedText = await page.EvaluateAsync<string>(DomExtractionScript, box) ?? string.Empty;
                var (width, height) = PngHeaderReader.ReadDimensions(pngBytes);

                return new CaptureResult(pngBytes, extractedText, width, height, (int)stopwatch.ElapsedMilliseconds);
            },
            CreateCaptureContextOptions(),
            request.Timeout,
            cancellationToken);
    }

    private async Task<CaptureResult> CaptureCssSelectorAsync(CaptureRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CssSelector))
        {
            throw new ArgumentException("CSS selector is required when SelectorMode is Css.", nameof(request));
        }

        var selector = request.CssSelector.Trim();
        ValidateCommonInputs(request.Url, nameof(request), request.SettleDelayMs, request.Timeout);
        var stopwatch = Stopwatch.StartNew();

        return await browserSessionManager.ExecuteInContextAsync(
            async (context, ct) =>
            {
                var page = await OpenReadyPageAsync(context, request.Url, request.SettleDelayMs, ct);
                var (pngBytes, extractedText, _) = await CaptureLocatorAsync(page, selector, ct);
                var (width, height) = PngHeaderReader.ReadDimensions(pngBytes);

                return new CaptureResult(pngBytes, extractedText, width, height, (int)stopwatch.ElapsedMilliseconds);
            },
            CreateCaptureContextOptions(),
            request.Timeout,
            cancellationToken);
    }

    // opens a page and waits for load, best-effort network idle, fonts, and the settle delay
    private async Task<IPage> OpenReadyPageAsync(
        IBrowserContext context,
        string url,
        int settleDelayMs,
        CancellationToken ct)
    {
        var page = await context.NewPageAsync();
        await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.Load });

        try
        {
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions
            {
                Timeout = NetworkIdleFallbackTimeoutMs
            });
        }
        catch (TimeoutException) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug("NetworkIdle wait timed out after {TimeoutMs}ms for {Url}; continuing.", NetworkIdleFallbackTimeoutMs, url);
        }

        try
        {
            var fontsTimedOut = await page.EvaluateAsync<bool>(WaitForFontsScript, FontsReadyTimeoutMs);
            if (fontsTimedOut)
            {
                logger.LogDebug("document.fonts.ready timed out after {TimeoutMs}ms for {Url}; continuing.", FontsReadyTimeoutMs, url);
            }
        }
        catch (PlaywrightException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "document.fonts.ready check failed for {Url}; continuing.", url);
        }

        if (settleDelayMs > 0)
        {
            await Task.Delay(settleDelayMs, ct);
        }

        return page;
    }

    private static async Task<int> MeasurePageHeightAsync(IPage page)
    {
        var measuredHeight = await page.EvaluateAsync<double>(MeasureFullPageHeightScript);
        return Math.Max(1, (int)Math.Ceiling(measuredHeight));
    }

    private static Task<byte[]> ScreenshotClipAsync(IPage page, int x, int y, int width, int height) =>
        page.ScreenshotAsync(new PageScreenshotOptions
        {
            Type = ScreenshotType.Png,
            FullPage = true,
            Animations = ScreenshotAnimations.Disabled,
            Clip = new Clip { X = x, Y = y, Width = width, Height = height }
        });

    private static async Task<(byte[] PngBytes, string ExtractedText, int MatchCount)> CaptureLocatorAsync(
        IPage page,
        string cssSelector,
        CancellationToken ct)
    {
        var locator = page.Locator(cssSelector);
        var first = locator.First;

        try
        {
            await first.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = SelectorVisibleTimeoutMs
            });
        }
        catch (TimeoutException ex) when (!ct.IsCancellationRequested)
        {
            throw new CaptureElementNotFoundException(cssSelector, innerException: ex);
        }
        catch (PlaywrightException ex) when (!ct.IsCancellationRequested && IsInvalidSelectorError(ex))
        {
            throw new ArgumentException($"Invalid CSS selector '{cssSelector}': {ex.Message}", nameof(cssSelector), ex);
        }

        var matchCount = await locator.CountAsync();
        var pngBytes = await first.ScreenshotAsync(new LocatorScreenshotOptions
        {
            Type = ScreenshotType.Png,
            Animations = ScreenshotAnimations.Disabled
        });
        var extractedText = await first.EvaluateAsync<string>(DomExtractionScript) ?? string.Empty;

        return (pngBytes, extractedText, matchCount);
    }

    private static BrowserNewContextOptions CreateCaptureContextOptions() => new()
    {
        ViewportSize = new ViewportSize { Width = ViewportWidth, Height = ViewportHeight },
        DeviceScaleFactor = 1,
        ReducedMotion = ReducedMotion.Reduce
    };

    private static CaptureBoundingBox NormalizeBoundingBox(CaptureBoundingBox crop)
    {
        if (crop.X < 0 || crop.X >= ViewportWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(crop), $"Crop X ({crop.X}) must be in [0, {ViewportWidth - 1}].");
        }

        if (crop.Y < 0 || crop.Y >= MaxFullPageHeight)
        {
            throw new ArgumentOutOfRangeException(nameof(crop), $"Crop Y ({crop.Y}) must be in [0, {MaxFullPageHeight - 1}].");
        }

        if (crop.Width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(crop), "Crop Width must be positive.");
        }

        if (crop.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(crop), "Crop Height must be positive.");
        }

        return new CaptureBoundingBox(
            crop.X,
            crop.Y,
            Math.Min(crop.Width, ViewportWidth - crop.X),
            Math.Min(crop.Height, MaxFullPageHeight - crop.Y));
    }

    private static void ValidateCommonInputs(string url, string urlParamName, int settleDelayMs, TimeSpan? timeout)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Target URL must be a valid absolute http or https URL.", urlParamName);
        }

        ArgumentOutOfRangeException.ThrowIfNegative(settleDelayMs, nameof(settleDelayMs));

        if (timeout.HasValue && timeout.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be greater than zero.");
        }
    }

    private static bool IsInvalidSelectorError(PlaywrightException ex) =>
        ex.Message.Contains("SyntaxError", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("not a valid selector", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Unexpected token", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Unknown engine", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Failed to parse selector", StringComparison.OrdinalIgnoreCase);

    private static string LoadEmbeddedScript(string resourceName)
    {
        using var stream = typeof(PlaywrightPageCaptureService).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded script resource '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

public static class CaptureServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchCapture(this IServiceCollection services)
    {
        services.AddSingleton<IPlaywrightBrowserFactory, ChromiumBrowserFactory>();
        services.AddSingleton<IBrowserSessionManager, PlaywrightBrowserManager>();
        services.AddSingleton<IPageCaptureService, PlaywrightPageCaptureService>();
        return services;
    }
}
