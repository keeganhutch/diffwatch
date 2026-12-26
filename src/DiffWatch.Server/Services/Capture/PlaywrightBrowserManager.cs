using DiffWatch.Server.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace DiffWatch.Server.Services.Capture;

// bundles IPlaywright and IBrowser so both get cleaned up together on crash or shutdown
public sealed record PlaywrightBrowserHandle(IPlaywright Playwright, IBrowser Browser) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        try { await Browser.DisposeAsync(); } catch { /* crashed or already disposed */ }
        try { Playwright.Dispose(); } catch { /* best-effort cleanup */ }
    }
}

// seam for launching headless Chromium (lets tests count relaunches and simulate crashes)
public interface IPlaywrightBrowserFactory
{
    Task<PlaywrightBrowserHandle> LaunchAsync(CancellationToken cancellationToken = default);
}

public sealed class ChromiumBrowserFactory : IPlaywrightBrowserFactory
{
    private static readonly string[] LaunchArgs =
    [
        "--disable-dev-shm-usage",
        "--no-sandbox",
        "--disable-gpu"
    ];

    public async Task<PlaywrightBrowserHandle> LaunchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var playwright = await Playwright.CreateAsync();
        try
        {
            var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Args = LaunchArgs
            });

            return new PlaywrightBrowserHandle(playwright, browser);
        }
        catch
        {
            playwright.Dispose();
            throw;
        }
    }
}

// manages a singleton crash-recovering Chromium instance with ephemeral per-check contexts
public interface IBrowserSessionManager : IAsyncDisposable
{
    Task<T> ExecuteInContextAsync<T>(
        Func<IBrowserContext, CancellationToken, Task<T>> operation,
        BrowserNewContextOptions? contextOptions = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}

public sealed class PlaywrightBrowserManager : IBrowserSessionManager
{
    private readonly IPlaywrightBrowserFactory _browserFactory;
    private readonly ILogger<PlaywrightBrowserManager> _logger;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly SemaphoreSlim _browserLock = new(1, 1);

    // kept alive for the singleton's lifetime so linked tokens never hit ObjectDisposedException
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly int _defaultTimeoutSeconds;

    private PlaywrightBrowserHandle? _currentHandle;
    private bool _disposed;

    public PlaywrightBrowserManager(
        IPlaywrightBrowserFactory browserFactory,
        IOptions<RuntimeOptions> runtimeOptions,
        ILogger<PlaywrightBrowserManager> logger)
    {
        ArgumentNullException.ThrowIfNull(browserFactory);
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(logger);

        var options = runtimeOptions.Value;
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrentChecks, 1, nameof(options.MaxConcurrentChecks));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CheckTimeoutSeconds, 1, nameof(options.CheckTimeoutSeconds));

        _browserFactory = browserFactory;
        _logger = logger;
        _concurrencyGate = new SemaphoreSlim(options.MaxConcurrentChecks, options.MaxConcurrentChecks);
        _defaultTimeoutSeconds = options.CheckTimeoutSeconds;
    }

    public async Task<T> ExecuteInContextAsync<T>(
        Func<IBrowserContext, CancellationToken, Task<T>> operation,
        BrowserNewContextOptions? contextOptions = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(operation);

        if (timeout.HasValue && timeout.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be greater than zero.");
        }

        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(_defaultTimeoutSeconds);
        await WaitForSlotAsync(cancellationToken);

        try
        {
            return await RunInContextWithTimeoutAsync(operation, contextOptions, effectiveTimeout, cancellationToken);
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    // waits for a free browser slot, aborting if the caller cancels or the manager is disposed
    private async Task WaitForSlotAsync(CancellationToken cancellationToken)
    {
        using var gateWaitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        await _concurrencyGate.WaitAsync(gateWaitCts.Token);
    }

    // opens a fresh context with a linked timeout token that force-closes the context if canceled
    private async Task<T> RunInContextWithTimeoutAsync<T>(
        Func<IBrowserContext, CancellationToken, Task<T>> operation,
        BrowserNewContextOptions? contextOptions,
        TimeSpan effectiveTimeout,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token,
            _disposeCts.Token);
        var checkToken = checkCts.Token;

        var context = await CreateContextWithRecoveryAsync(contextOptions, checkToken);

        // pad Playwright's own timeout by 1s so timeoutCts fires first with a clean OperationCanceledException
        var playwrightTimeoutMs = (float)Math.Clamp(effectiveTimeout.TotalMilliseconds + 1000d, 1, int.MaxValue);
        context.SetDefaultTimeout(playwrightTimeoutMs);
        context.SetDefaultNavigationTimeout(playwrightTimeoutMs);

        // Playwright doesn't take CancellationTokens on most calls, so close the context to abort stuck work
        await using var cancelAbort = checkToken.Register(() => _ = CloseContextSafelyAsync(context));

        try
        {
            return await operation(context, checkToken);
        }
        catch (Exception ex) when (checkToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw CreateCancellationException(ex, effectiveTimeout, timeoutCts.IsCancellationRequested, cancellationToken, checkToken);
        }
        finally
        {
            await CloseContextSafelyAsync(context);
        }
    }

    private OperationCanceledException CreateCancellationException(
        Exception innerException,
        TimeSpan effectiveTimeout,
        bool timedOut,
        CancellationToken callerToken,
        CancellationToken checkToken)
    {
        var message = timedOut && !callerToken.IsCancellationRequested && !_disposed
            ? $"Playwright browser check timed out after {effectiveTimeout.TotalSeconds:0.##}s."
            : "Playwright browser check was cancelled.";

        return new OperationCanceledException(message, innerException, checkToken);
    }

    // creates a fresh ephemeral context, recreating Chromium once if the browser died mid-handoff
    private async Task<IBrowserContext> CreateContextWithRecoveryAsync(
        BrowserNewContextOptions? contextOptions,
        CancellationToken cancellationToken)
    {
        var handle = await EnsureConnectedBrowserAsync(staleHandle: null, cancellationToken);

        try
        {
            return await handle.Browser.NewContextAsync(contextOptions).WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                   && (ex is PlaywrightException || !handle.Browser.IsConnected))
        {
            _logger.LogWarning(
                ex,
                "Playwright NewContextAsync failed (IsConnected={IsConnected}); recreating Chromium and retrying once.",
                handle.Browser.IsConnected);

            var recoveredHandle = await EnsureConnectedBrowserAsync(staleHandle: handle, cancellationToken);
            return await recoveredHandle.Browser.NewContextAsync(contextOptions).WaitAsync(cancellationToken);
        }
    }

    // ensures one healthy shared Chromium exists; concurrent callers wait behind _browserLock so it relaunches once
    private async Task<PlaywrightBrowserHandle> EnsureConnectedBrowserAsync(
        PlaywrightBrowserHandle? staleHandle,
        CancellationToken cancellationToken)
    {
        await _browserLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_currentHandle is not null
                && !ReferenceEquals(_currentHandle, staleHandle)
                && _currentHandle.Browser.IsConnected)
            {
                return _currentHandle;
            }

            if (_currentHandle is not null)
            {
                _logger.LogWarning(
                    "Chromium browser instance is disconnected or unhealthy (IsConnected={IsConnected}); recreating.",
                    _currentHandle.Browser.IsConnected);

                var deadHandle = _currentHandle;
                _currentHandle = null;
                await deadHandle.DisposeAsync();
            }

            var launched = await _browserFactory.LaunchAsync(_disposeCts.Token);
            if (_disposed)
            {
                await launched.DisposeAsync();
                throw new ObjectDisposedException(nameof(PlaywrightBrowserManager));
            }

            _currentHandle = launched;
            cancellationToken.ThrowIfCancellationRequested();
            return launched;
        }
        finally
        {
            _browserLock.Release();
        }
    }

    private static async Task CloseContextSafelyAsync(IBrowserContext context)
    {
        try { await context.DisposeAsync(); } catch { /* already closed or crashed */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _disposeCts.CancelAsync();

        await _browserLock.WaitAsync();
        try
        {
            var handle = _currentHandle;
            _currentHandle = null;
            if (handle is not null)
            {
                await handle.DisposeAsync();
            }
        }
        finally
        {
            _browserLock.Release();
        }
    }
}
