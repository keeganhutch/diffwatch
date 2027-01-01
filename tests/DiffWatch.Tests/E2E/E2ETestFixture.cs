using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DiffWatch.Server.Api;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Services.Ai;
using DiffWatch.Server.Services.Alerting;
using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Server.Services.Workers;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using MimeKit;
using Testcontainers.PostgreSql;

namespace DiffWatch.Tests.E2E;

[CollectionDefinition(Name)]
public sealed class E2ETestCollection : ICollectionFixture<E2ETestFixture>
{
    public const string Name = "E2E";
}

// boots Postgres, a mutable mock target site, the full DiffWatch server (with Blazor WASM + workers), and a UI browser
public sealed class E2ETestFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly string _tempStorageRoot = Path.Combine(Path.GetTempPath(), $"diffwatch-e2e-{Guid.NewGuid():N}");
    private WebApplication? _mockTargetApp;
    private WebApplication? _serverApp;
    private IPlaywright? _uiPlaywright;
    private IBrowser? _uiBrowser;
    private string _mockTargetBaseUrl = string.Empty;

    public string PricingUrl => $"{_mockTargetBaseUrl}/pricing";
    public string ServerBaseUrl { get; private set; } = string.Empty;
    public HttpClient ApiClient { get; private set; } = null!;
    public IDbContextFactory<DiffWatchDbContext> DbContextFactory { get; private set; } = null!;
    public MockTargetState MockTarget { get; } = new();
    public FakeGeminiContentClient GeminiClient { get; } = new();
    public RecordingEmailSender EmailSender { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_tempStorageRoot);
        await _postgres.StartAsync();

        var dbOptions = new DbContextOptionsBuilder<DiffWatchDbContext>()
            .UseNpgsql(_postgres.GetConnectionString())
            .Options;
        DbContextFactory = new SimpleDbContextFactory(dbOptions);

        await using (var db = DbContextFactory.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await StartMockTargetServerAsync();
        await StartDiffWatchServerAsync();

        ApiClient = new HttpClient { BaseAddress = new Uri(ServerBaseUrl) };
        _uiPlaywright = await Playwright.CreateAsync();
        _uiBrowser = await _uiPlaywright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
            Args = ["--no-sandbox", "--disable-dev-shm-usage"]
        });
    }

    public async ValueTask DisposeAsync()
    {
        ApiClient?.Dispose();
        if (_uiBrowser is not null) await _uiBrowser.DisposeAsync();
        _uiPlaywright?.Dispose();

        if (_serverApp is not null)
        {
            await _serverApp.StopAsync();
            await _serverApp.DisposeAsync();
        }

        if (_mockTargetApp is not null)
        {
            await _mockTargetApp.StopAsync();
            await _mockTargetApp.DisposeAsync();
        }

        await _postgres.DisposeAsync();
        if (Directory.Exists(_tempStorageRoot)) Directory.Delete(_tempStorageRoot, recursive: true);
    }

    // resets Postgres tables, temp snapshot files, mock target state, scripted AI output, and recorded emails
    public async Task ResetStateAsync(CancellationToken ct)
    {
        await using var db = DbContextFactory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE alert_deliveries, check_runs, watches RESTART IDENTITY CASCADE;",
            ct);

        foreach (var entry in Directory.GetFileSystemEntries(_tempStorageRoot))
        {
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }

        MockTarget.Reset();
        GeminiClient.Reset();
        EmailSender.Clear();
    }

    // creates a bounding-box watch targeting #pricing-box on the mock page
    public Task<WatchDetailDto> CreateBoxWatchAsync(
        string name,
        CancellationToken ct,
        string? recipientEmailOverride = null) =>
        PostWatchAsync(new WatchWriteRequest
        {
            Name = name,
            Url = PricingUrl,
            SelectorMode = SelectorMode.Box,
            CropX = 40,
            CropY = 60,
            CropW = 420,
            CropH = 320,
            SettleDelayMs = 0,
            PixelThresholdPercent = 0.1,
            IntervalMinutes = 5,
            Enabled = true,
            RecipientEmailOverride = recipientEmailOverride
        }, ct);

    // creates a CSS-selector watch targeting the mock page
    public Task<WatchDetailDto> CreateCssWatchAsync(string name, string cssSelector, CancellationToken ct) =>
        PostWatchAsync(new WatchWriteRequest
        {
            Name = name,
            Url = PricingUrl,
            SelectorMode = SelectorMode.Css,
            CssSelector = cssSelector,
            SettleDelayMs = 0,
            PixelThresholdPercent = 0.1,
            IntervalMinutes = 5,
            Enabled = true
        }, ct);

    private async Task<WatchDetailDto> PostWatchAsync(WatchWriteRequest request, CancellationToken ct)
    {
        var resp = await ApiClient.PostAsJsonAsync("/api/watches", request, ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<WatchDetailDto>(ct))!;
    }

    // opens an isolated Chromium context and page for Blazor UI tests, tracking uncaught page errors
    public async Task<UiPageSession> OpenUiPageAsync()
    {
        var context = await _uiBrowser!.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 960 }
        });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        return new UiPageSession(context, page);
    }

    public async Task<SignalREventRecorder> ConnectSignalRAsync(CancellationToken ct)
    {
        var recorder = new SignalREventRecorder($"{ServerBaseUrl}{WatchUpdateEventNames.HubPath}");
        await recorder.StartAsync(ct);
        return recorder;
    }

    private async Task StartMockTargetServerAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        _mockTargetApp = builder.Build();
        _mockTargetApp.MapGet("/pricing", () => MockTarget.BuildPricingResponse());
        await _mockTargetApp.StartAsync();

        _mockTargetBaseUrl = GetListeningAddress(_mockTargetApp);
    }

    private async Task StartDiffWatchServerAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(WatchEndpoints).Assembly.GetName().Name!,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var smtpOptions = Options.Create(new SmtpOptions { Host = "smtp.e2e.local", Port = 587, AlertEmail = "alerts@example.com" });
        var runtimeOptions = Options.Create(new RuntimeOptions { SnapshotStoragePath = _tempStorageRoot, MaxConcurrentChecks = 2, MinIntervalMinutes = 5 });
        var geminiOptions = Options.Create(new GeminiOptions { ApiKey = "e2e-test-key", Model = GeminiOptions.DefaultModel });

        builder.Services.AddProblemDetails();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(runtimeOptions);
        builder.Services.AddSingleton(smtpOptions);
        builder.Services.AddSingleton(geminiOptions);
        builder.Services.AddSingleton(DbContextFactory);
        builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<DiffWatchDbContext>>().CreateDbContext());
        builder.Services.AddSingleton<IWorkerLeaseStore, WorkerLeaseStore>();

        builder.Services.AddDiffWatchCapture();
        builder.Services.AddDiffWatchStorage();
        builder.Services.AddDiffWatchDiff();

        // swap only the external Gemini transport so real GeminiDiffEvaluator runs end-to-end
        builder.Services.AddSingleton<IGeminiContentClient>(GeminiClient);
        builder.Services.AddDiffWatchAi();

        // keep real AlertEmailComposer and record composed MimeMessages in memory instead of opening SMTP sockets
        EmailSender = new RecordingEmailSender(new AlertEmailComposer(), smtpOptions, TimeProvider.System);
        builder.Services.AddSingleton<IEmailSender>(EmailSender);
        builder.Services.AddDiffWatchAlerting();

        // shorten retry delay so failure-retry E2E tests don't sleep 6 seconds between attempts
        builder.Services.AddSingleton<ICheckExecutionService>(sp =>
            ActivatorUtilities.CreateInstance<CheckExecutionService>(sp, TimeSpan.FromMilliseconds(50)));
        builder.Services.AddDiffWatchWorkers();

        _serverApp = builder.Build();
        _serverApp.MapStaticAssets();
        _serverApp.MapGet("/api/health", async (DiffWatchDbContext db, CancellationToken ct) =>
            await db.Database.CanConnectAsync(ct)
                ? Results.Ok(new { status = "ok", database = "connected", utc = DateTime.UtcNow })
                : Results.Json(new { status = "unhealthy", database = "disconnected", utc = DateTime.UtcNow }, statusCode: StatusCodes.Status503ServiceUnavailable));
        _serverApp.MapPreviewEndpoints();
        _serverApp.MapWatchEndpoints();
        _serverApp.MapRunEndpoints();
        _serverApp.MapArtifactEndpoints();
        _serverApp.MapSettingsEndpoints();
        _serverApp.MapHub<WatchUpdatesHub>(WatchUpdateEventNames.HubPath);
        _serverApp.MapFallbackToFile("index.html");

        await _serverApp.StartAsync();
        ServerBaseUrl = GetListeningAddress(_serverApp);
    }

    private static string GetListeningAddress(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');

    private sealed class SimpleDbContextFactory(DbContextOptions<DiffWatchDbContext> options) : IDbContextFactory<DiffWatchDbContext>
    {
        public DiffWatchDbContext CreateDbContext() => new(options);
    }
}

public enum MockPageVariant
{
    Baseline,
    MeaningfulChange,
    CosmeticChange,
    MissingSelector
}

// serves deterministic HTML variants for /pricing so E2E tests can mutate target pages between checks
public sealed class MockTargetState
{
    private volatile MockPageVariant _variant = MockPageVariant.Baseline;

    public void SetVariant(MockPageVariant variant) => _variant = variant;
    public void Reset() => _variant = MockPageVariant.Baseline;

    public IResult BuildPricingResponse()
    {
        var variant = _variant;
        var (price, boxBg, footer, statusTitle, statusBg) = variant switch
        {
            MockPageVariant.MeaningfulChange => ("$69.99", "#fee2e2", "Updated daily · v1.0.0", "Status: Degraded", "#fef2f2"),
            MockPageVariant.CosmeticChange => ("$49.99", "#e0e7ff", "Updated just now · v1.0.1", "Status: Operational (cached)", "#d1fae5"),
            _ => ("$49.99", "#eef2ff", "Updated daily · v1.0.0", "Status: Operational", "#ecfdf5")
        };

        var statusCardHtml = variant == MockPageVariant.MissingSelector
            ? string.Empty
            : $$"""
              <article id="status-card" style="position:absolute;left:40px;top:420px;width:360px;height:180px;padding:16px;background:{{statusBg}};border:2px solid #047857;">
                <h2>Service Health</h2>
                <p>{{statusTitle}}</p>
                <a href="/status">View incidents</a>
              </article>
              """;

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <title>DiffWatch E2E Target</title>
              <style>
                * { box-sizing: border-box; }
                html, body { margin: 0; padding: 0; width: 1280px; height: 760px; font-family: sans-serif; background: #fff; color: #111827; }
                #pricing-box { position: absolute; left: 40px; top: 60px; width: 420px; height: 320px; padding: 20px; background: {{boxBg}}; border: 2px solid #4338ca; }
              </style>
            </head>
            <body>
              <section id="pricing-box">
                <h1>Widget Pro</h1>
                <p>Price: {{price}}</p>
                <p>{{footer}}</p>
                <a href="/buy?plan=pro">Buy Now</a>
              </section>
              {{statusCardHtml}}
              <article id="alt-card" style="position:absolute;left:460px;top:420px;width:300px;height:180px;padding:16px;background:#fefce8;border:2px solid #ca8a04;">
                <h2>Release Notes</h2>
                <p>Version 2.4 live</p>
              </article>
            </body>
            </html>
            """;

        return Results.Content(html, "text/html");
    }
}

public sealed record RecordedGeminiCall(string Prompt, byte[]? DiffOverlayPng);

// deterministic stub for IGeminiContentClient so real GeminiDiffEvaluator runs prompt building, parsing, and fail-open logic
public sealed class FakeGeminiContentClient : IGeminiContentClient
{
    private const string DefaultResponse = """{"shouldAlert":true,"summary":"Meaningful change detected."}""";
    private readonly object _gate = new();
    private readonly List<RecordedGeminiCall> _calls = [];
    private string _nextResponseJson = DefaultResponse;
    private Exception? _exceptionToThrow;

    public IReadOnlyList<RecordedGeminiCall> Calls
    {
        get { lock (_gate) return _calls.ToList(); }
    }

    public void SetNextEvaluation(bool shouldAlert, string summary)
    {
        lock (_gate)
        {
            _exceptionToThrow = null;
            _nextResponseJson = JsonSerializer.Serialize(new { shouldAlert, summary });
        }
    }

    public void SetNextFailure(Exception exception)
    {
        lock (_gate) _exceptionToThrow = exception;
    }

    public void Reset()
    {
        lock (_gate)
        {
            _calls.Clear();
            _exceptionToThrow = null;
            _nextResponseJson = DefaultResponse;
        }
    }

    public Task<string?> GenerateEvaluationJsonAsync(
        string prompt,
        byte[]? diffOverlayPng,
        CancellationToken cancellationToken = default)
    {
        Exception? error;
        string response;
        lock (_gate)
        {
            _calls.Add(new RecordedGeminiCall(prompt, diffOverlayPng?.ToArray()));
            error = _exceptionToThrow;
            response = _nextResponseJson;
        }

        return error is not null ? Task.FromException<string?>(error) : Task.FromResult<string?>(response);
    }
}

// composes real MimeMessages via AlertEmailComposer and records them in memory without opening an SMTP connection
public sealed class RecordingEmailSender(
    AlertEmailComposer composer,
    IOptions<SmtpOptions> smtpOptions,
    TimeProvider timeProvider) : IEmailSender
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    private readonly WaitableLog<MimeMessage> _log = new();

    public IReadOnlyList<MimeMessage> Messages => _log.Snapshot();
    public void Clear() => _log.Clear();

    public Task SendTestEmailAsync(CancellationToken cancellationToken = default)
    {
        _log.Add(composer.ComposeTestEmail(smtpOptions.Value, timeProvider.GetUtcNow()));
        return Task.CompletedTask;
    }

    public Task SendDiffAlertAsync(DiffAlertEmailRequest request, CancellationToken cancellationToken = default)
    {
        _log.Add(composer.ComposeDiffAlertEmail(smtpOptions.Value, request));
        return Task.CompletedTask;
    }

    public Task SendAutoPausedAlertAsync(AutoPausedAlertEmailRequest request, CancellationToken cancellationToken = default)
    {
        _log.Add(composer.ComposeAutoPausedAlertEmail(smtpOptions.Value, request));
        return Task.CompletedTask;
    }

    public Task<MimeMessage> WaitForSubjectAsync(string subjectFragment, CancellationToken ct, TimeSpan? timeout = null) =>
        _log.WaitForAsync(
            m => m.Subject is not null && m.Subject.Contains(subjectFragment, StringComparison.Ordinal),
            $"alert email containing '{subjectFragment}'",
            timeout ?? DefaultTimeout,
            ct);
}

// connects a real SignalR client and lets E2E tests await specific hub broadcasts deterministically
public sealed class SignalREventRecorder : IAsyncDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    private readonly HubConnection _connection;
    private readonly WaitableLog<object> _log = new();

    public SignalREventRecorder(string hubUrl)
    {
        _connection = new HubConnectionBuilder().WithUrl(hubUrl).Build();
        _connection.On<CheckStartedEvent>(WatchUpdateEventNames.CheckStarted, _log.Add);
        _connection.On<CheckCompletedEvent>(WatchUpdateEventNames.CheckCompleted, _log.Add);
        _connection.On<CheckFailedEvent>(WatchUpdateEventNames.CheckFailed, _log.Add);
        _connection.On<WatchUpdatedEvent>(WatchUpdateEventNames.WatchUpdated, _log.Add);
    }

    public Task StartAsync(CancellationToken ct) => _connection.StartAsync(ct);

    public Task<CheckCompletedEvent> WaitForCompletedAsync(
        Guid watchId,
        CheckRunStatus status,
        CancellationToken ct,
        Guid? excludingRunId = null) =>
        WaitForAsync<CheckCompletedEvent>(
            e => e.WatchId == watchId && e.Status == status && e.CheckRunId != excludingRunId,
            ct);

    public async Task<TEvent> WaitForAsync<TEvent>(
        Func<TEvent, bool> predicate,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var match = await _log.WaitForAsync(
            item => item is TEvent typed && predicate(typed),
            $"SignalR event {typeof(TEvent).Name}",
            timeout ?? DefaultTimeout,
            ct);
        return (TEvent)match;
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

// thread-safe append-only log using a rotating TaskCompletionSource signal so tests wait without polling sleeps
internal sealed class WaitableLog<T>
{
    private readonly object _gate = new();
    private readonly List<T> _items = [];
    private TaskCompletionSource _signal = NewSignal();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<T> Snapshot()
    {
        lock (_gate) return _items.ToList();
    }

    public void Clear()
    {
        lock (_gate) _items.Clear();
    }

    public void Add(T item)
    {
        TaskCompletionSource previous;
        lock (_gate)
        {
            _items.Add(item);
            previous = _signal;
            _signal = NewSignal();
        }

        previous.TrySetResult();
    }

    public async Task<T> WaitForAsync(Func<T, bool> predicate, string description, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (true)
        {
            Task nextSignal;
            lock (_gate)
            {
                var found = _items.FirstOrDefault(predicate);
                if (found is not null) return found;
                nextSignal = _signal.Task;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException($"Timed out waiting for {description}.");
            await nextSignal.WaitAsync(remaining, ct);
        }
    }
}

// wraps an isolated Playwright browser context + page and fails fast if Blazor/JS throws an uncaught error
public sealed class UiPageSession : IAsyncDisposable
{
    private readonly IBrowserContext _context;
    private readonly List<string> _pageErrors = [];

    public IPage Page { get; }

    public UiPageSession(IBrowserContext context, IPage page)
    {
        _context = context;
        Page = page;
        Page.PageError += (_, error) => _pageErrors.Add(error);
    }

    public void AssertNoPageErrors() => Assert.Empty(_pageErrors);

    public async ValueTask DisposeAsync()
    {
        await _context.CloseAsync();
        await _context.DisposeAsync();
    }
}
