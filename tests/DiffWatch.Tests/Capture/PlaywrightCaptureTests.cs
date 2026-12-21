using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Configuration;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace DiffWatch.Tests.Capture;

[CollectionDefinition(Name)]
public sealed class PlaywrightCaptureCollection : ICollectionFixture<PlaywrightCaptureFixture>
{
    public const string Name = "PlaywrightCapture";
}

// hosts an in-process Kestrel mock HTML server and shared capture service for capture tests
public sealed class PlaywrightCaptureFixture : IAsyncLifetime
{
    private WebApplication? _app;

    public string BaseUrl { get; private set; } = string.Empty;
    public PlaywrightBrowserManager BrowserManager { get; private set; } = null!;
    public PlaywrightPageCaptureService CaptureService { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        _app = builder.Build();
        MapMockEndpoints(_app);
        await _app.StartAsync();

        var addresses = _app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses;
        BaseUrl = addresses.First().TrimEnd('/');

        BrowserManager = new PlaywrightBrowserManager(
            new ChromiumBrowserFactory(),
            Options.Create(new RuntimeOptions { MaxConcurrentChecks = 2, CheckTimeoutSeconds = 30 }),
            NullLogger<PlaywrightBrowserManager>.Instance);

        CaptureService = new PlaywrightPageCaptureService(
            BrowserManager,
            NullLogger<PlaywrightPageCaptureService>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        if (BrowserManager is not null)
        {
            await BrowserManager.DisposeAsync();
        }

        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    // registers deterministic offline mock pages (main and tall)
    private static void MapMockEndpoints(WebApplication app)
    {
        const string TinyPngDataUri =
            "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a8b8AAAAASUVORK5CYII=";

        app.MapGet("/", () => Results.Content($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <title>DiffWatch Mock Fixture</title>
              <style>
                * { box-sizing: border-box; }
                html, body { margin: 0; padding: 0; width: 1280px; font-family: sans-serif; background: #fff; color: #111; }
                #target-box { position: absolute; left: 40px; top: 60px; width: 420px; height: 320px; padding: 12px; background: #eef2ff; border: 2px solid #4338ca; }
                #outside-box { position: absolute; left: 600px; top: 60px; width: 300px; height: 160px; padding: 12px; background: #fef2f2; }
                #selector-card { position: absolute; left: 40px; top: 420px; width: 320px; height: 180px; padding: 12px; background: #ecfdf5; border: 1px solid #047857; }
              </style>
            </head>
            <body>
              <section id="target-box">
                <h1>Widget Pro</h1>
                <p>Price:   $49.99</p>
                <a href="/pricing?plan=pro">Buy Now</a>
                <img src="{{TinyPngDataUri}}" alt="Hero Badge" width="24" height="24" />
                <div>
                  <input type="text" value="alice@example.com" />
                  <input type="checkbox" checked />
                  <input type="password" value="top-secret-password" />
                </div>
                <div style="display:none">Hidden Display None</div>
              </section>

              <section id="outside-box">
                <h2>Outside Region Text</h2>
                <a href="/outside">Outside Link</a>
              </section>

              <article id="selector-card" class="multi-item">
                <h2>Selector Target</h2>
                <p>Status: Active</p>
                <a href="/status/details">View Status</a>
                <img src="{{TinyPngDataUri}}" alt="Status Icon" width="16" height="16" />
                <input type="text" value="healthy" />
                <div style="display:none">Hidden Card Secret</div>
              </article>

              <div class="multi-item" style="position:absolute;left:420px;top:420px;width:100px;height:40px;">
                Second Match
              </div>

              <div id="hidden-el" style="display:none">Never Visible</div>
            </body>
            </html>
            """, "text/html"));

        app.MapGet("/tall", () => Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <style>
                html, body { margin: 0; padding: 0; width: 1280px; }
                .sticky-header { position: fixed; top: 0; left: 0; width: 1280px; height: 48px; background: #0f172a; color: #fff; }
                .canvas { position: relative; width: 1280px; height: 8000px; background: linear-gradient(#f8fafc, #cbd5e1); }
                #below-fold { position: absolute; left: 100px; top: 2000px; width: 300px; height: 200px; background: #fde68a; padding: 16px; }
              </style>
            </head>
            <body>
              <header class="sticky-header">Sticky Header Banner</header>
              <div class="canvas">
                <div style="padding:16px;">Top Banner</div>
                <div id="below-fold">
                  <p>Below Fold Marker</p>
                  <a href="/deep-link">Deep Link</a>
                </div>
              </div>
            </body>
            </html>
            """, "text/html"));
    }
}

[Collection(PlaywrightCaptureCollection.Name)]
public sealed class PlaywrightBrowserManagerTests(PlaywrightCaptureFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // verifies check 1 cookies/localStorage never leak into check 2 and closed contexts reject new pages
    [Fact]
    public async Task ExecuteInContextAsync_IsolatesAndDisposesEphemeralContexts()
    {
        IBrowserContext? firstContext = null;

        await fixture.BrowserManager.ExecuteInContextAsync(async (context, _) =>
        {
            firstContext = context;
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl);
            await page.EvaluateAsync("""
                () => {
                    document.cookie = 'session=check-1; path=/';
                    localStorage.setItem('diffwatch_test', 'leaked');
                }
                """);
            return true;
        }, cancellationToken: Ct);

        Assert.NotNull(firstContext);
        await Assert.ThrowsAnyAsync<Exception>(() => firstContext!.NewPageAsync());

        var (cookie, storageValue) = await fixture.BrowserManager.ExecuteInContextAsync(async (context, _) =>
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl);
            var c = await page.EvaluateAsync<string>("() => document.cookie");
            var s = await page.EvaluateAsync<string?>("() => localStorage.getItem('diffwatch_test')");
            return (c, s);
        }, cancellationToken: Ct);

        Assert.Equal(string.Empty, cookie);
        Assert.Null(storageValue);
    }

    // runs 4 parallel checks on a 2-slot manager and checks peak concurrency never exceeds 2
    [Fact]
    public async Task ExecuteInContextAsync_EnforcesMaxConcurrentChecksGate()
    {
        await using var manager = new PlaywrightBrowserManager(
            new ChromiumBrowserFactory(),
            Options.Create(new RuntimeOptions { MaxConcurrentChecks = 2, CheckTimeoutSeconds = 30 }),
            NullLogger<PlaywrightBrowserManager>.Instance);

        var active = 0;
        var maxObserved = 0;

        var tasks = Enumerable.Range(0, 4).Select(_ =>
            manager.ExecuteInContextAsync(async (context, ct) =>
            {
                var current = Interlocked.Increment(ref active);
                int observed;
                while (current > (observed = Volatile.Read(ref maxObserved)))
                {
                    Interlocked.CompareExchange(ref maxObserved, current, observed);
                }

                try
                {
                    var page = await context.NewPageAsync();
                    await page.SetContentAsync("<p>concurrency check</p>");
                    await Task.Delay(250, ct);
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }, cancellationToken: Ct));

        var results = await Task.WhenAll(tasks);

        Assert.All(results, Assert.True);
        Assert.Equal(2, maxObserved);
        Assert.Equal(0, active);
    }

    // closes Chromium between checks to verify the manager relaunches it automatically
    [Fact]
    public async Task ExecuteInContextAsync_RecoversWhenChromiumDisconnects()
    {
        var factory = new TrackingBrowserFactory(new ChromiumBrowserFactory());
        await using var manager = new PlaywrightBrowserManager(
            factory,
            Options.Create(new RuntimeOptions { MaxConcurrentChecks = 2, CheckTimeoutSeconds = 30 }),
            NullLogger<PlaywrightBrowserManager>.Instance);

        var firstTitle = await manager.ExecuteInContextAsync(async (context, _) =>
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl);
            return await page.TitleAsync();
        }, cancellationToken: Ct);

        Assert.Equal("DiffWatch Mock Fixture", firstTitle);
        Assert.Equal(1, factory.LaunchCount);

        await factory.LastBrowser!.CloseAsync();
        Assert.False(factory.LastBrowser.IsConnected);

        var recoveredTitle = await manager.ExecuteInContextAsync(async (context, _) =>
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl);
            return await page.TitleAsync();
        }, cancellationToken: Ct);

        Assert.Equal("DiffWatch Mock Fixture", recoveredTitle);
        Assert.Equal(2, factory.LaunchCount);
        Assert.True(factory.LastBrowser.IsConnected);
    }

    // wraps the real factory to count Chromium launches and expose IBrowser for crash tests
    private sealed class TrackingBrowserFactory(IPlaywrightBrowserFactory inner) : IPlaywrightBrowserFactory
    {
        private int _launchCount;
        public int LaunchCount => Volatile.Read(ref _launchCount);
        public IBrowser? LastBrowser { get; private set; }

        public async Task<PlaywrightBrowserHandle> LaunchAsync(CancellationToken cancellationToken = default)
        {
            var handle = await inner.LaunchAsync(cancellationToken);
            Interlocked.Increment(ref _launchCount);
            LastBrowser = handle.Browser;
            return handle;
        }
    }
}

[Collection(PlaywrightCaptureCollection.Name)]
public sealed class PageCaptureServiceTests(PlaywrightCaptureFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // checks clipped PNG size, visible text/attrs, hidden/password/outside exclusions, and repeat determinism
    [Fact]
    public async Task CaptureAsync_BoundingBoxMode_ClipsPngAndExtractsDomTextAndAttributes()
    {
        var request = new CaptureRequest(
            Url: fixture.BaseUrl,
            SelectorMode: SelectorMode.Box,
            Crop: new CaptureBoundingBox(X: 40, Y: 60, Width: 420, Height: 320),
            SettleDelayMs: 50);

        var result = await fixture.CaptureService.CaptureAsync(request, Ct);

        Assert.NotEmpty(result.ScreenshotPng);
        Assert.Equal((420, 320), (result.ImageWidth, result.ImageHeight));
        Assert.Equal((420, 320), PngHeaderReader.ReadDimensions(result.ScreenshotPng));

        Assert.Contains("Widget Pro", result.ExtractedText);
        Assert.Contains("Price: $49.99", result.ExtractedText);
        Assert.Contains("[link: /pricing?plan=pro]", result.ExtractedText);
        Assert.Contains("[img: Hero Badge]", result.ExtractedText);
        Assert.Contains("[input(text): alice@example.com]", result.ExtractedText);
        Assert.Contains("[input(checkbox): checked]", result.ExtractedText);

        Assert.DoesNotContain("top-secret-password", result.ExtractedText);
        Assert.DoesNotContain("Hidden Display None", result.ExtractedText);
        Assert.DoesNotContain("Outside Region Text", result.ExtractedText);

        var second = await fixture.CaptureService.CaptureAsync(request, Ct);
        Assert.Equal(result.ExtractedText, second.ExtractedText);
    }

    [Fact]
    public async Task CaptureAsync_CssSelectorMode_CapturesScopedElementPngAndDom()
    {
        var result = await fixture.CaptureService.CaptureAsync(
            new CaptureRequest(
                Url: fixture.BaseUrl,
                SelectorMode: SelectorMode.Css,
                CssSelector: "#selector-card",
                SettleDelayMs: 50),
            Ct);

        Assert.Equal((320, 180), (result.ImageWidth, result.ImageHeight));
        Assert.Contains("Selector Target", result.ExtractedText);
        Assert.Contains("Status: Active", result.ExtractedText);
        Assert.Contains("[link: /status/details]", result.ExtractedText);
        Assert.Contains("[img: Status Icon]", result.ExtractedText);
        Assert.Contains("[input(text): healthy]", result.ExtractedText);
        Assert.DoesNotContain("Hidden Card Secret", result.ExtractedText);
        Assert.DoesNotContain("Widget Pro", result.ExtractedText);
    }

    // checks multi-match counting on .multi-item and ensures missing or hidden selectors throw
    [Fact]
    public async Task TestSelectorAsync_ReturnsMatchCountAndThrowsForMissingOrHiddenSelector()
    {
        var multi = await fixture.CaptureService.TestSelectorAsync(
            fixture.BaseUrl, ".multi-item", settleDelayMs: 0, cancellationToken: Ct);

        Assert.Equal(2, multi.MatchCount);
        Assert.Equal((320, 180), (multi.ImageWidth, multi.ImageHeight));
        Assert.Contains("Selector Target", multi.ExtractedText);

        await Assert.ThrowsAsync<CaptureElementNotFoundException>(() =>
            fixture.CaptureService.TestSelectorAsync(fixture.BaseUrl, "#does-not-exist", settleDelayMs: 0, cancellationToken: Ct));
        await Assert.ThrowsAsync<CaptureElementNotFoundException>(() =>
            fixture.CaptureService.TestSelectorAsync(fixture.BaseUrl, "#hidden-el", settleDelayMs: 0, cancellationToken: Ct));
    }

    // checks 8000px cap at 6000px, below-the-fold crop at y=2000, and short-page height
    [Fact]
    public async Task CapturePreviewAsync_Locks1280WidthAndCapsTallPageAt6000Height()
    {
        var preview = await fixture.CaptureService.CapturePreviewAsync(
            $"{fixture.BaseUrl}/tall", settleDelayMs: 0, cancellationToken: Ct);

        Assert.Equal(PlaywrightPageCaptureService.ViewportWidth, preview.ViewportWidth);
        Assert.Equal(PlaywrightPageCaptureService.MaxFullPageHeight, preview.CapturedHeight);
        Assert.True(preview.FullPageHeight >= 8000, $"Expected FullPageHeight >= 8000, got {preview.FullPageHeight}");
        Assert.Equal((1280, 6000), PngHeaderReader.ReadDimensions(preview.ScreenshotPng));

        var belowFold = await fixture.CaptureService.CaptureAsync(
            new CaptureRequest(
                Url: $"{fixture.BaseUrl}/tall",
                SelectorMode: SelectorMode.Box,
                Crop: new CaptureBoundingBox(X: 100, Y: 2000, Width: 300, Height: 200),
                SettleDelayMs: 0),
            Ct);

        Assert.Equal((300, 200), (belowFold.ImageWidth, belowFold.ImageHeight));
        Assert.Contains("Below Fold Marker", belowFold.ExtractedText);
        Assert.DoesNotContain("Sticky Header Banner", belowFold.ExtractedText);

        var shortPreview = await fixture.CaptureService.CapturePreviewAsync(
            fixture.BaseUrl, settleDelayMs: 0, cancellationToken: Ct);

        Assert.Equal(shortPreview.FullPageHeight, shortPreview.CapturedHeight);
        Assert.True(shortPreview.CapturedHeight < PlaywrightPageCaptureService.MaxFullPageHeight);
    }

    [Fact]
    public async Task CaptureAsync_RejectsInvalidInputs()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest("ftp://example.com", SelectorMode.Box, new CaptureBoundingBox(0, 0, 100, 100)), Ct));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest(fixture.BaseUrl, SelectorMode.Box, Crop: null), Ct));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest(fixture.BaseUrl, SelectorMode.Css, CssSelector: "   "), Ct));
    }
}
