using System.Buffers.Binary;
using System.Reflection;
using DiffWatch.Server.Capture;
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

    // starts local Kestrel on an ephemeral port and wires a shared browser + capture service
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
            Options.Create(new RuntimeOptions
            {
                MaxConcurrentChecks = 2,
                CheckTimeoutSeconds = 30
            }),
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

    // registers deterministic offline mock pages (main, tall, streaming, short, stalled-font, hang)
    private static void MapMockEndpoints(WebApplication app)
    {
        // 1x1 transparent PNG data URI for deterministic img alt rendering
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
                html, body {
                  margin: 0;
                  padding: 0;
                  width: 1280px;
                  font-family: sans-serif;
                  background: #ffffff;
                  color: #111111;
                }
                @keyframes pulse {
                  0% { transform: translateX(0px); background: #2563eb; }
                  100% { transform: translateX(40px); background: #dc2626; }
                }
                #target-box {
                  position: absolute;
                  left: 40px;
                  top: 60px;
                  width: 420px;
                  height: 320px;
                  padding: 12px;
                  background: #eef2ff;
                  border: 2px solid #4338ca;
                }
                #outside-box {
                  position: absolute;
                  left: 600px;
                  top: 60px;
                  width: 300px;
                  height: 160px;
                  padding: 12px;
                  background: #fef2f2;
                }
                #selector-card {
                  position: absolute;
                  left: 40px;
                  top: 420px;
                  width: 320px;
                  height: 180px;
                  padding: 12px;
                  background: #ecfdf5;
                  border: 1px solid #047857;
                }
                .animated-chip {
                  display: inline-block;
                  width: 60px;
                  height: 16px;
                  animation: pulse 0.2s infinite alternate;
                }
              </style>
            </head>
            <body>
              <section id="target-box">
                <h1>Widget Pro</h1>
                <p>Price:   $49.99</p>
                <a href="/pricing?plan=pro">Buy Now</a>
                <a href="javascript:void(0)">Ignore JS Link</a>
                <img src="{{TinyPngDataUri}}" alt="Hero Badge" width="24" height="24" />
                <div>
                  <input type="text" value="alice@example.com" />
                  <input type="checkbox" checked />
                  <input type="radio" />
                  <input type="password" value="top-secret-password" />
                  <input type="hidden" value="hidden-form-token" />
                </div>
                <textarea>Custom   notes here</textarea>
                <select>
                  <option value="free">Free Tier</option>
                  <option value="pro" selected>Pro Tier</option>
                </select>
                <button aria-label="Refresh status" style="width:24px;height:24px;"></button>
                <button aria-label="Redundant label">Submit</button>
                <span class="animated-chip"></span>

                <div style="display:none">Hidden Display None</div>
                <div style="visibility:hidden">Hidden Visibility<span style="visibility:visible">Nested Visible Child</span></div>
                <div style="opacity:0">Hidden Opacity</div>
                <div aria-hidden="true">Hidden Aria</div>
                <svg width="140" height="24" xmlns="http://www.w3.org/2000/svg">
                  <defs><text>SVG Defs Secret</text></defs>
                  <symbol><text>SVG Symbol Secret</text></symbol>
                  <desc>SVG Desc Secret</desc>
                  <metadata>SVG Meta Secret</metadata>
                  <title>SVG Title Secret</title>
                  <style>.svg-only { fill: red; }</style>
                  <text x="0" y="16">Visible SVG Text</text>
                </svg>
                <script>window.__secret = "Script Secret";</script>
                <style>.unused::after { content: "Style Secret"; }</style>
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
                #below-fold {
                  position: absolute;
                  left: 100px;
                  top: 2000px;
                  width: 300px;
                  height: 200px;
                  background: #fde68a;
                  padding: 16px;
                }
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

        app.MapGet("/streaming", () => Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8" /></head>
            <body>
              <div id="stream-card" style="box-sizing:border-box;width:240px;height:80px;padding:8px;background:#dbeafe;">
                Live Stream Ready
              </div>
              <script>
                fetch('/stream-forever').catch(() => {});
              </script>
            </body>
            </html>
            """, "text/html"));

        app.MapGet("/stream-forever", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync("data: open\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Client disconnected as expected.
            }
        });

        app.MapGet("/short", () => Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8" /></head>
            <body style="margin:0;padding:0;width:1280px;height:300px;background:#f1f5f9;">
              <div style="position:absolute;left:20px;top:520px;width:200px;height:40px;">Bottom Anchor</div>
            </body>
            </html>
            """, "text/html"));

        app.MapGet("/stalled-font", () => Results.Content("""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8" /></head>
            <body>
              <div id="font-box" style="box-sizing:border-box;width:260px;height:80px;padding:8px;background:#fef3c7;">
                Stalled Font Fallback Ready
              </div>
              <script>
                window.addEventListener('load', () => {
                  const style = document.createElement('style');
                  style.textContent = "@font-face { font-family: 'StalledFont'; src: url('/hang-font') format('woff2'); } #font-box { font-family: 'StalledFont', sans-serif; }";
                  document.head.appendChild(style);
                });
              </script>
            </body>
            </html>
            """, "text/html"));

        app.MapGet("/hang-font", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "font/woff2";
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Aborted after fonts.ready fallback timeout.
            }
        });

        app.MapGet("/hang", async (HttpContext ctx) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Aborted by per-check timeout.
            }
        });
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

    // hangs on /hang with a 700ms timeout on a 1-slot manager, then confirms the next check still runs
    [Fact]
    public async Task ExecuteInContextAsync_StrictTimeoutAbortsHungPageWithoutLeakingSlot()
    {
        await using var manager = new PlaywrightBrowserManager(
            new ChromiumBrowserFactory(),
            Options.Create(new RuntimeOptions { MaxConcurrentChecks = 1, CheckTimeoutSeconds = 30 }),
            NullLogger<PlaywrightBrowserManager>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.ExecuteInContextAsync(async (context, _) =>
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync($"{fixture.BaseUrl}/hang");
                return true;
            }, timeout: TimeSpan.FromMilliseconds(700), cancellationToken: Ct));

        // Slot must be released immediately so the next check on this 1-slot manager succeeds.
        var recovered = await manager.ExecuteInContextAsync(async (context, _) =>
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl);
            return await page.TitleAsync();
        }, timeout: TimeSpan.FromSeconds(15), cancellationToken: Ct);

        Assert.Equal("DiffWatch Mock Fixture", recovered);
    }

    // closes Chromium mid-run and fires 4 parallel checks to verify only 1 relaunch happens
    [Fact]
    public async Task ExecuteInContextAsync_RecoversAutomaticallyWhenChromiumDisconnectsAndDeduplicatesConcurrentRelaunches()
    {
        var factory = new TrackingBrowserFactory(new ChromiumBrowserFactory());
        await using var manager = new PlaywrightBrowserManager(
            factory,
            Options.Create(new RuntimeOptions { MaxConcurrentChecks = 4, CheckTimeoutSeconds = 30 }),
            NullLogger<PlaywrightBrowserManager>.Instance);

        var initialTitle = await manager.ExecuteInContextAsync(async (context, _) =>
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl);
            return await page.TitleAsync();
        }, cancellationToken: Ct);

        Assert.Equal("DiffWatch Mock Fixture", initialTitle);
        Assert.Equal(1, factory.LaunchCount);

        // Simulate an unexpected Chromium crash/disconnect.
        var firstBrowser = factory.LastBrowser!;
        await firstBrowser.CloseAsync();
        Assert.False(firstBrowser.IsConnected);

        // Fire 4 concurrent checks against the dead browser; SemaphoreSlim(1, 1) must relaunch Chromium only once.
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            manager.ExecuteInContextAsync(async (context, _) =>
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync(fixture.BaseUrl);
                return await page.TitleAsync();
            }, cancellationToken: Ct)));

        Assert.All(results, title => Assert.Equal("DiffWatch Mock Fixture", title));
        Assert.Equal(2, factory.LaunchCount);
        Assert.True(factory.LastBrowser!.IsConnected);
    }

    // simulates Chromium crashing inside NewContextAsync before a page is created
    [Fact]
    public async Task ExecuteInContextAsync_MidHandoffNewContextFailure_RecreatesBrowserAndRetriesOnce()
    {
        var factory = new FailFirstNewContextBrowserFactory(new ChromiumBrowserFactory());
        await using var manager = new PlaywrightBrowserManager(
            factory,
            Options.Create(new RuntimeOptions { MaxConcurrentChecks = 2, CheckTimeoutSeconds = 30 }),
            NullLogger<PlaywrightBrowserManager>.Instance);

        var title = await manager.ExecuteInContextAsync(async (context, _) =>
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl);
            return await page.TitleAsync();
        }, cancellationToken: Ct);

        Assert.Equal("DiffWatch Mock Fixture", title);
        Assert.Equal(2, factory.LaunchCount);
    }

    [Fact]
    public async Task ExecuteInContextAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        var manager = new PlaywrightBrowserManager(
            new ChromiumBrowserFactory(),
            Options.Create(new RuntimeOptions()),
            NullLogger<PlaywrightBrowserManager>.Instance);

        await manager.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            manager.ExecuteInContextAsync((_, _) => Task.FromResult(true), cancellationToken: Ct));
    }

    // ensures shutdown cancels both an active hung check and a caller waiting on the concurrency gate
    [Fact]
    public async Task DisposeAsync_WhileCheckInFlightAndAnotherQueued_AbortsBothCleanly()
    {
        var manager = new PlaywrightBrowserManager(
            new ChromiumBrowserFactory(),
            Options.Create(new RuntimeOptions { MaxConcurrentChecks = 1, CheckTimeoutSeconds = 30 }),
            NullLogger<PlaywrightBrowserManager>.Instance);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inFlight = manager.ExecuteInContextAsync(async (context, _) =>
        {
            var page = await context.NewPageAsync();
            entered.SetResult();
            await page.GotoAsync($"{fixture.BaseUrl}/hang");
            return true;
        }, cancellationToken: Ct);

        await entered.Task;

        var queued = manager.ExecuteInContextAsync((_, _) => Task.FromResult(true), cancellationToken: Ct);
        await Task.Delay(50, Ct);

        await manager.DisposeAsync();

        var inFlightEx = await Assert.ThrowsAnyAsync<Exception>(() => inFlight);
        var queuedEx = await Assert.ThrowsAnyAsync<Exception>(() => queued);

        Assert.True(
            inFlightEx is OperationCanceledException or ObjectDisposedException,
            $"Expected cancellation/disposal on in-flight check, got {inFlightEx.GetType().Name}");
        Assert.True(
            queuedEx is OperationCanceledException or ObjectDisposedException,
            $"Expected cancellation/disposal on queued check, got {queuedEx.GetType().Name}");
    }

    // wraps the real factory to count Chromium launches and expose the live IBrowser for crash tests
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

    // injects one PlaywrightException on the first NewContextAsync call without a mocking library
    private sealed class FailFirstNewContextBrowserFactory(IPlaywrightBrowserFactory inner) : IPlaywrightBrowserFactory
    {
        private int _launchCount;
        public int LaunchCount => Volatile.Read(ref _launchCount);

        public async Task<PlaywrightBrowserHandle> LaunchAsync(CancellationToken cancellationToken = default)
        {
            var handle = await inner.LaunchAsync(cancellationToken);
            var count = Interlocked.Increment(ref _launchCount);
            if (count == 1)
            {
                var proxy = FailOnceNewContextBrowserProxy.Wrap(handle.Browser);
                return new PlaywrightBrowserHandle(handle.Playwright, proxy);
            }

            return handle;
        }
    }

    private class FailOnceNewContextBrowserProxy : DispatchProxy
    {
        private IBrowser _inner = null!;
        private int _failedOnce;

        public static IBrowser Wrap(IBrowser inner)
        {
            var proxy = Create<IBrowser, FailOnceNewContextBrowserProxy>();
            ((FailOnceNewContextBrowserProxy)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IBrowser.NewContextAsync)
                && Interlocked.Exchange(ref _failedOnce, 1) == 0)
            {
                return Task.FromException<IBrowserContext>(
                    new PlaywrightException("Simulated mid-handoff Chromium crash."));
            }

            return targetMethod!.Invoke(_inner, args);
        }
    }
}

[Collection(PlaywrightCaptureCollection.Name)]
public sealed class PageCaptureServiceTests(PlaywrightCaptureFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // checks clipped PNG size, visible text/attrs, hidden/SVG/password exclusions, and repeat determinism
    [Fact]
    public async Task CaptureAsync_BoundingBoxMode_ClipsPngAndExtractsDeterministicDomTextAndAttributes()
    {
        var request = new CaptureRequest(
            Url: fixture.BaseUrl,
            SelectorMode: SelectorMode.Box,
            Crop: new CaptureBoundingBox(X: 40, Y: 60, Width: 420, Height: 320),
            SettleDelayMs: 50);

        var result = await fixture.CaptureService.CaptureAsync(request, Ct);

        Assert.NotEmpty(result.ScreenshotPng);
        Assert.Equal(420, result.ImageWidth);
        Assert.Equal(320, result.ImageHeight);
        Assert.Equal((420, 320), PngHeaderReader.ReadDimensions(result.ScreenshotPng));
        Assert.True(result.DurationMs >= 0);

        // Visible text + key attributes inside the bounding box
        Assert.Contains("Widget Pro", result.ExtractedText);
        Assert.Contains("Price: $49.99", result.ExtractedText);
        Assert.Contains("Buy Now", result.ExtractedText);
        Assert.Contains("[link: /pricing?plan=pro]", result.ExtractedText);
        Assert.Contains("[img: Hero Badge]", result.ExtractedText);
        Assert.Contains("[input(text): alice@example.com]", result.ExtractedText);
        Assert.Contains("[input(checkbox): checked]", result.ExtractedText);
        Assert.Contains("[input(radio): unchecked]", result.ExtractedText);
        Assert.Contains("[input(textarea): Custom notes here]", result.ExtractedText);
        Assert.Contains("[input(select): Pro Tier]", result.ExtractedText);
        Assert.Contains("[label: Refresh status]", result.ExtractedText);
        Assert.Contains("Submit", result.ExtractedText);
        Assert.Contains("Nested Visible Child", result.ExtractedText);
        Assert.Contains("Visible SVG Text", result.ExtractedText);

        // Exclusions: password/hidden inputs, redundant aria-label, javascript: links, hidden nodes, SVG metadata, outside-box nodes
        Assert.DoesNotContain("top-secret-password", result.ExtractedText);
        Assert.DoesNotContain("hidden-form-token", result.ExtractedText);
        Assert.DoesNotContain("[label: Redundant label]", result.ExtractedText);
        Assert.DoesNotContain("javascript:", result.ExtractedText);
        Assert.DoesNotContain("Hidden Display None", result.ExtractedText);
        Assert.DoesNotContain("Hidden Visibility", result.ExtractedText);
        Assert.DoesNotContain("Hidden Opacity", result.ExtractedText);
        Assert.DoesNotContain("Hidden Aria", result.ExtractedText);
        Assert.DoesNotContain("SVG Defs Secret", result.ExtractedText);
        Assert.DoesNotContain("SVG Symbol Secret", result.ExtractedText);
        Assert.DoesNotContain("SVG Desc Secret", result.ExtractedText);
        Assert.DoesNotContain("SVG Meta Secret", result.ExtractedText);
        Assert.DoesNotContain("SVG Title Secret", result.ExtractedText);
        Assert.DoesNotContain(".svg-only", result.ExtractedText);
        Assert.DoesNotContain("Script Secret", result.ExtractedText);
        Assert.DoesNotContain("Style Secret", result.ExtractedText);
        Assert.DoesNotContain("Free Tier", result.ExtractedText);
        Assert.DoesNotContain("Outside Region Text", result.ExtractedText);
        Assert.DoesNotContain("/outside", result.ExtractedText);

        // Determinism: repeating the exact capture yields identical extracted text
        var second = await fixture.CaptureService.CaptureAsync(request, Ct);
        Assert.Equal(result.ExtractedText, second.ExtractedText);
    }

    [Fact]
    public async Task CaptureAsync_CssSelectorMode_CapturesScopedElementPngAndDom()
    {
        var request = new CaptureRequest(
            Url: fixture.BaseUrl,
            SelectorMode: SelectorMode.Css,
            CssSelector: "#selector-card",
            SettleDelayMs: 50);

        var result = await fixture.CaptureService.CaptureAsync(request, Ct);

        Assert.Equal(320, result.ImageWidth);
        Assert.Equal(180, result.ImageHeight);
        Assert.Equal((320, 180), PngHeaderReader.ReadDimensions(result.ScreenshotPng));

        Assert.Contains("Selector Target", result.ExtractedText);
        Assert.Contains("Status: Active", result.ExtractedText);
        Assert.Contains("View Status", result.ExtractedText);
        Assert.Contains("[link: /status/details]", result.ExtractedText);
        Assert.Contains("[img: Status Icon]", result.ExtractedText);
        Assert.Contains("[input(text): healthy]", result.ExtractedText);

        Assert.DoesNotContain("Hidden Card Secret", result.ExtractedText);
        Assert.DoesNotContain("Widget Pro", result.ExtractedText);
        Assert.DoesNotContain("Outside Region Text", result.ExtractedText);
    }

    // checks multi-match counting on .multi-item and ensures missing or display:none selectors throw
    [Fact]
    public async Task TestSelectorAsync_ReturnsMatchCountAndThrowsForMissingOrHiddenSelector()
    {
        var multi = await fixture.CaptureService.TestSelectorAsync(
            fixture.BaseUrl,
            ".multi-item",
            settleDelayMs: 0,
            cancellationToken: Ct);

        Assert.Equal(2, multi.MatchCount);
        Assert.Equal(320, multi.ImageWidth);
        Assert.Equal(180, multi.ImageHeight);
        Assert.Contains("Selector Target", multi.ExtractedText);

        await Assert.ThrowsAsync<CaptureElementNotFoundException>(() =>
            fixture.CaptureService.TestSelectorAsync(
                fixture.BaseUrl,
                "#does-not-exist",
                settleDelayMs: 0,
                cancellationToken: Ct));

        await Assert.ThrowsAsync<CaptureElementNotFoundException>(() =>
            fixture.CaptureService.TestSelectorAsync(
                fixture.BaseUrl,
                "#hidden-el",
                settleDelayMs: 0,
                cancellationToken: Ct));
    }

    // checks 8000px cap at 6000px, below-the-fold crop at y=2000 (excluding fixed header), and short-page height
    [Fact]
    public async Task CapturePreviewAsync_Locks1280WidthAndCapsTallPageAt6000Height()
    {
        var preview = await fixture.CaptureService.CapturePreviewAsync(
            $"{fixture.BaseUrl}/tall",
            settleDelayMs: 0,
            cancellationToken: Ct);

        Assert.Equal(PlaywrightPageCaptureService.ViewportWidth, preview.ViewportWidth);
        Assert.Equal(PlaywrightPageCaptureService.MaxFullPageHeight, preview.CapturedHeight);
        Assert.True(preview.FullPageHeight >= 8000, $"Expected FullPageHeight >= 8000, got {preview.FullPageHeight}");
        Assert.Equal((1280, 6000), PngHeaderReader.ReadDimensions(preview.ScreenshotPng));

        // Also verify bounding-box capture works below the initial 720px viewport fold.
        var belowFold = await fixture.CaptureService.CaptureAsync(
            new CaptureRequest(
                Url: $"{fixture.BaseUrl}/tall",
                SelectorMode: SelectorMode.Box,
                Crop: new CaptureBoundingBox(X: 100, Y: 2000, Width: 300, Height: 200),
                SettleDelayMs: 0),
            Ct);

        Assert.Equal((300, 200), (belowFold.ImageWidth, belowFold.ImageHeight));
        Assert.Contains("Below Fold Marker", belowFold.ExtractedText);
        Assert.Contains("[link: /deep-link]", belowFold.ExtractedText);
        Assert.DoesNotContain("Top Banner", belowFold.ExtractedText);
        Assert.DoesNotContain("Sticky Header Banner", belowFold.ExtractedText);

        // Short page preview should match its natural height (< 6000px) rather than stretching to the cap.
        var shortPreview = await fixture.CaptureService.CapturePreviewAsync(
            fixture.BaseUrl,
            settleDelayMs: 0,
            cancellationToken: Ct);

        Assert.Equal(PlaywrightPageCaptureService.ViewportWidth, shortPreview.ViewportWidth);
        Assert.Equal(shortPreview.FullPageHeight, shortPreview.CapturedHeight);
        Assert.True(shortPreview.CapturedHeight < PlaywrightPageCaptureService.MaxFullPageHeight);
        Assert.Equal((1280, shortPreview.CapturedHeight), PngHeaderReader.ReadDimensions(shortPreview.ScreenshotPng));
    }

    // keeps an SSE stream open forever so capture must fall back after the 5s NetworkIdle timeout
    [Fact]
    public async Task CaptureAsync_StreamingPage_FallsBackPastNetworkIdleAndSucceeds()
    {
        var result = await fixture.CaptureService.CaptureAsync(
            new CaptureRequest(
                Url: $"{fixture.BaseUrl}/streaming",
                SelectorMode: SelectorMode.Css,
                CssSelector: "#stream-card",
                SettleDelayMs: 0),
            Ct);

        Assert.Equal(240, result.ImageWidth);
        Assert.Equal(80, result.ImageHeight);
        Assert.Contains("Live Stream Ready", result.ExtractedText);
    }

    // injects a hanging @font-face after load so capture must abort stalled fonts after 5s instead of hanging
    [Fact]
    public async Task CaptureAsync_StalledWebFont_FallsBackPastFontsReadyAndCapturesScreenshot()
    {
        var result = await fixture.CaptureService.CaptureAsync(
            new CaptureRequest(
                Url: $"{fixture.BaseUrl}/stalled-font",
                SelectorMode: SelectorMode.Css,
                CssSelector: "#font-box",
                SettleDelayMs: 0,
                Timeout: TimeSpan.FromSeconds(20)),
            Ct);

        Assert.Equal(260, result.ImageWidth);
        Assert.Equal(80, result.ImageHeight);
        Assert.Contains("Stalled Font Fallback Ready", result.ExtractedText);
    }

    // checks crops overhanging a 720px page clamp height to 220px while Y >= page height throws
    [Fact]
    public async Task CaptureAsync_ShortPageBoundingBox_ClampsPartialOverhangAndRejectsOutOfBoundsY()
    {
        var clamped = await fixture.CaptureService.CaptureAsync(
            new CaptureRequest(
                Url: $"{fixture.BaseUrl}/short",
                SelectorMode: SelectorMode.Box,
                Crop: new CaptureBoundingBox(X: 0, Y: 500, Width: 300, Height: 500),
                SettleDelayMs: 0),
            Ct);

        Assert.Equal((300, 220), (clamped.ImageWidth, clamped.ImageHeight));
        Assert.Equal((300, 220), PngHeaderReader.ReadDimensions(clamped.ScreenshotPng));
        Assert.Contains("Bottom Anchor", clamped.ExtractedText);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest(
                    Url: $"{fixture.BaseUrl}/short",
                    SelectorMode: SelectorMode.Box,
                    Crop: new CaptureBoundingBox(X: 0, Y: 900, Width: 300, Height: 200),
                    SettleDelayMs: 0),
                Ct));
    }

    [Fact]
    public async Task CaptureAsync_ValidatesArgumentsAndRejectsInvalidInputs()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest("ftp://example.com", SelectorMode.Box, new CaptureBoundingBox(0, 0, 100, 100)),
                Ct));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest(fixture.BaseUrl, SelectorMode.Box, Crop: null),
                Ct));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest(fixture.BaseUrl, SelectorMode.Box, new CaptureBoundingBox(1280, 0, 100, 100)),
                Ct));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.CaptureService.CaptureAsync(
                new CaptureRequest(fixture.BaseUrl, SelectorMode.Css, CssSelector: "   "),
                Ct));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            fixture.CaptureService.CapturePreviewAsync(fixture.BaseUrl, settleDelayMs: -1, cancellationToken: Ct));

        foreach (var badSelector in new[] { "div[[[", ":not(", "[data-x=", "123bad" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                fixture.CaptureService.TestSelectorAsync(fixture.BaseUrl, badSelector, settleDelayMs: 0, cancellationToken: Ct));
        }
    }

    // builds a minimal 24-byte PNG IHDR buffer to test dimension parsing without ImageSharp
    [Fact]
    public void PngHeaderReader_ReadsValidHeaderAndRejectsCorruptBuffers()
    {
        var buffer = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(buffer, 0);
        "IHDR"u8.CopyTo(buffer.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(16, 4), 1280);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(20, 4), 720);

        Assert.Equal((1280, 720), PngHeaderReader.ReadDimensions(buffer));
        Assert.Throws<InvalidDataException>(() => PngHeaderReader.ReadDimensions(buffer.AsSpan(0, 10)));

        buffer[0] = 0x00;
        Assert.Throws<InvalidDataException>(() => PngHeaderReader.ReadDimensions(buffer));
    }

    [Fact]
    public async Task AddDiffWatchCapture_RegistersExpectedSingletonServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<RuntimeOptions>(_ => { });
        services.AddDiffWatchCapture();

        await using var provider = services.BuildServiceProvider();

        Assert.IsType<ChromiumBrowserFactory>(provider.GetRequiredService<IPlaywrightBrowserFactory>());
        Assert.IsType<PlaywrightBrowserManager>(provider.GetRequiredService<IBrowserSessionManager>());
        Assert.IsType<PlaywrightPageCaptureService>(provider.GetRequiredService<IPageCaptureService>());
    }
}
