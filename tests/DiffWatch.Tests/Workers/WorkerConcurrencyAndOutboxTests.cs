using System.Collections.Concurrent;
using DiffWatch.Server.Api;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Server.Services.Ai;
using DiffWatch.Server.Services.Capture;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Server.Services.Workers;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using DiffWatch.Tests.Data;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DiffWatch.Tests.Workers;

[Collection(PostgresDatabaseCollection.Name)]
public sealed class WorkerConcurrencyAndOutboxTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly PostgresDatabaseFixture _fixture;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"diffwatch-workers-{Guid.NewGuid():N}");
    private readonly LocalFileSnapshotStore _snapshotStore;
    private readonly DualDiffEngine _dualDiffEngine = new(new SkiaPixelDiffService(), new DiffPlexDomDiffService());
    private readonly IOptions<SmtpOptions> _smtpOptions = Options.Create(new SmtpOptions { Host = "smtp.example.com", AlertEmail = "alerts@example.com" });

    public WorkerConcurrencyAndOutboxTests(PostgresDatabaseFixture fixture)
    {
        _fixture = fixture;
        Directory.CreateDirectory(_tempRoot);
        _snapshotStore = new LocalFileSnapshotStore(
            Options.Create(new RuntimeOptions { SnapshotStoragePath = _tempRoot }),
            NullLogger<LocalFileSnapshotStore>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private async Task ResetTablesAsync()
    {
        await using var db = _fixture.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE alert_deliveries, check_runs, watches RESTART IDENTITY CASCADE;", Ct);
    }

    private CheckExecutionService CreateExecutionService(
        IPageCaptureService captureService,
        IDiffEvaluator diffEvaluator,
        FakeHubContext hubContext,
        IDbContextFactory<DiffWatchDbContext>? dbFactory = null) =>
        new(
            dbFactory ?? _fixture.DbContextFactory, captureService, _dualDiffEngine, diffEvaluator,
            _snapshotStore, hubContext, _smtpOptions, TimeProvider.System,
            NullLogger<CheckExecutionService>.Instance, captureRetryDelay: TimeSpan.Zero);

    private async Task<Watch> SeedWatchAsync(
        DateTimeOffset now,
        int consecutiveFailures = 0,
        bool enabled = true,
        DateTimeOffset? nextRunAt = null,
        DateTimeOffset? leaseExpiresAt = null,
        string? lockedBy = null,
        DateTimeOffset? manualTriggerRequestedAt = null)
    {
        var watch = new Watch
        {
            Id = Guid.NewGuid(),
            Name = "Pricing Watch",
            Url = "https://example.com/pricing",
            SelectorMode = SelectorMode.Box,
            CropX = 0, CropY = 0, CropW = 4, CropH = 4,
            SettleDelayMs = 0,
            PixelThresholdPercent = 0.1,
            Enabled = enabled,
            IntervalMinutes = 5,
            NextRunAt = nextRunAt ?? now.AddMinutes(-1),
            ManualTriggerRequestedAt = manualTriggerRequestedAt,
            LeaseExpiresAt = leaseExpiresAt,
            LockedBy = lockedBy,
            ConsecutiveFailures = consecutiveFailures,
            CreatedAt = now,
            UpdatedAt = now
        };

        await using var db = _fixture.CreateDbContext();
        db.Watches.Add(watch);
        await db.SaveChangesAsync(Ct);
        return watch;
    }

    private async Task<(Watch Watch, CheckRun LatestRun, List<AlertDelivery> Alerts)> LoadStateAsync(Guid watchId)
    {
        await using var db = _fixture.CreateDbContext();
        var watch = await db.Watches.SingleAsync(w => w.Id == watchId, Ct);
        var latestRun = await db.CheckRuns.Where(r => r.WatchId == watchId).OrderByDescending(r => r.CreatedAt).FirstAsync(Ct);
        var alerts = await db.AlertDeliveries.Where(a => a.WatchId == watchId).ToListAsync(Ct);
        return (watch, latestRun, alerts);
    }

    private static byte[] CreateSolidPng(SKColor color)
    {
        using var bitmap = new SKBitmap(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    // walks one watch through Baseline -> Unchanged -> Changed -> ChangedFiltered and checks outbox + SignalR state
    [Fact]
    public async Task ExecuteCheck_BaselineUnchangedChangedAndFiltered_FollowsLifecycleAndBroadcastsPostCommit()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var watch = await SeedWatchAsync(now, manualTriggerRequestedAt: now.AddSeconds(-5));
        var bluePng = CreateSolidPng(SKColors.Blue);
        var capture = new FakePageCaptureService();
        var evaluator = new FakeDiffEvaluator();
        var hub = new FakeHubContext();
        var service = CreateExecutionService(capture, evaluator, hub);

        // 1. initial baseline
        capture.EnqueueResult(new CaptureResult(bluePng, "Price: $10", 4, 4, 25));
        await service.ExecuteCheckAsync(watch.Id, Ct);
        var (w1, r1, a1) = await LoadStateAsync(watch.Id);
        Assert.Equal(CheckRunStatus.Baseline, r1.Status);
        Assert.True(_snapshotStore.Exists(r1.SnapshotPath!));
        Assert.Null(r1.DiffImagePath);
        Assert.Equal(r1.Id, w1.BaselineRunId);
        Assert.Equal("Price: $10", w1.BaselineText);
        Assert.Null(w1.ManualTriggerRequestedAt);
        Assert.Empty(a1);

        // 2. unchanged run discards PNG and keeps baseline pinned
        capture.EnqueueResult(new CaptureResult(bluePng, "Price:   $10", 4, 4, 20));
        await service.ExecuteCheckAsync(watch.Id, Ct);
        var (w2, r2, a2) = await LoadStateAsync(watch.Id);
        Assert.Equal(CheckRunStatus.Unchanged, r2.Status);
        Assert.Null(r2.SnapshotPath);
        Assert.Null(r2.DiffImagePath);
        Assert.Equal(r1.Id, w2.BaselineRunId);
        Assert.Empty(a2);

        // 3. changed run advances baseline, saves overlay, and enqueues AlertType.Change
        capture.EnqueueResult(new CaptureResult(CreateSolidPng(SKColors.Red), "Price: $15", 4, 4, 30));
        evaluator.NextResult = new DiffEvalResult(ShouldAlert: true, Summary: "Price jumped to $15.");
        await service.ExecuteCheckAsync(watch.Id, Ct);
        var (w3, r3, a3) = await LoadStateAsync(watch.Id);
        Assert.Equal(CheckRunStatus.Changed, r3.Status);
        Assert.True(_snapshotStore.Exists(r3.SnapshotPath!));
        Assert.True(_snapshotStore.Exists(r3.DiffImagePath!));
        Assert.Equal("Price jumped to $15.", r3.AiSummary);
        Assert.True(r3.AiShouldAlert);
        Assert.Equal(r3.Id, w3.BaselineRunId);
        Assert.Equal("Price: $15", w3.BaselineText);
        var alert = Assert.Single(a3);
        Assert.Equal(AlertType.Change, alert.AlertType);
        Assert.Equal(AlertDeliveryStatus.Pending, alert.Status);
        Assert.Equal(r3.Id, alert.CheckRunId);
        Assert.Equal("alerts@example.com", alert.RecipientEmail);

        // 4. AI-filtered change still advances baseline without enqueuing a second alert
        capture.EnqueueResult(new CaptureResult(CreateSolidPng(SKColors.Green), "Price: $15!", 4, 4, 30));
        evaluator.NextResult = new DiffEvalResult(ShouldAlert: false, Summary: "Cosmetic punctuation tweak.");
        await service.ExecuteCheckAsync(watch.Id, Ct);
        var (w4, r4, a4) = await LoadStateAsync(watch.Id);
        Assert.Equal(CheckRunStatus.ChangedFiltered, r4.Status);
        Assert.False(r4.AiShouldAlert);
        Assert.Equal(r4.Id, w4.BaselineRunId);
        Assert.NotEqual(r3.Id, w4.BaselineRunId);
        Assert.Single(a4);

        Assert.Equal(4, hub.StartedEvents.Count);
        Assert.Equal(4, hub.CompletedEvents.Count);
        Assert.Empty(hub.FailedEvents);
        Assert.Equal(4, hub.UpdatedEvents.Count);
    }

    // confirms Playwright capture completes before the AI evaluator is invoked so browser slots aren't held during LLM calls
    [Fact]
    public async Task ExecuteCheck_CaptureCompletesBeforeDiffEvaluatorStarts()
    {
        await ResetTablesAsync();
        var watch = await SeedWatchAsync(DateTimeOffset.UtcNow);
        var events = new List<string>();
        var capture = new FakePageCaptureService { OnCaptureFinished = () => events.Add("capture_finished") };
        var evaluator = new FakeDiffEvaluator { OnEvaluateStarted = () => events.Add("ai_started") };
        var service = CreateExecutionService(capture, evaluator, new FakeHubContext());

        capture.EnqueueResult(new CaptureResult(CreateSolidPng(SKColors.Blue), "Hello", 4, 4, 10));
        await service.ExecuteCheckAsync(watch.Id, Ct);
        capture.EnqueueResult(new CaptureResult(CreateSolidPng(SKColors.Red), "World", 4, 4, 10));
        await service.ExecuteCheckAsync(watch.Id, Ct);

        Assert.Equal(["capture_finished", "capture_finished", "ai_started"], events);
    }

    // injects a DB failure when inserting AlertDelivery and verifies staged PNGs roll back cleanly
    [Fact]
    public async Task ExecuteCheck_DbCommitFailure_RollsBackStagedPngsAndPreservesExistingBaseline()
    {
        await ResetTablesAsync();
        var watch = await SeedWatchAsync(DateTimeOffset.UtcNow);
        var capture = new FakePageCaptureService();
        var evaluator = new FakeDiffEvaluator();
        var hub = new FakeHubContext();

        capture.EnqueueResult(new CaptureResult(CreateSolidPng(SKColors.Blue), "Old", 4, 4, 10));
        await CreateExecutionService(capture, evaluator, hub).ExecuteCheckAsync(watch.Id, Ct);
        var (seeded, _, _) = await LoadStateAsync(watch.Id);

        var failingService = CreateExecutionService(capture, evaluator, hub, new FailingAlertSaveDbContextFactory(_fixture.ConnectionString));
        capture.EnqueueResult(new CaptureResult(CreateSolidPng(SKColors.Red), "New", 4, 4, 10));
        await Assert.ThrowsAsync<DbUpdateException>(() => failingService.ExecuteCheckAsync(watch.Id, Ct));

        Assert.Single(Directory.GetFiles(Path.Combine(_tempRoot, watch.Id.ToString("D"))));
        Assert.True(_snapshotStore.Exists(seeded.BaselineSnapshotPath!));

        var (after, _, alerts) = await LoadStateAsync(watch.Id);
        Assert.Equal(seeded.BaselineRunId, after.BaselineRunId);
        Assert.Empty(alerts);
        Assert.Single(hub.CompletedEvents);
    }

    // verifies capture retries twice on transient failures and records a failure once retries are exhausted
    [Fact]
    public async Task ExecuteCheck_CaptureRetriesTwice_SucceedsOnThirdAttemptAndFailsAfterExhaustion()
    {
        await ResetTablesAsync();
        var watch = await SeedWatchAsync(DateTimeOffset.UtcNow);
        var capture = new FakePageCaptureService();
        var hub = new FakeHubContext();
        var service = CreateExecutionService(capture, new FakeDiffEvaluator(), hub);

        capture.EnqueueFailure(new TimeoutException("blip 1"));
        capture.EnqueueFailure(new TimeoutException("blip 2"));
        capture.EnqueueResult(new CaptureResult(CreateSolidPng(SKColors.Blue), "Recovered", 4, 4, 15));
        await service.ExecuteCheckAsync(watch.Id, Ct);

        Assert.Equal(3, capture.CallCount);
        var (w1, r1, _) = await LoadStateAsync(watch.Id);
        Assert.Equal(CheckRunStatus.Baseline, r1.Status);
        Assert.Equal(0, w1.ConsecutiveFailures);

        capture.EnqueueFailure(new InvalidOperationException("down 1"));
        capture.EnqueueFailure(new InvalidOperationException("down 2"));
        capture.EnqueueFailure(new InvalidOperationException("down 3"));
        await service.ExecuteCheckAsync(watch.Id, Ct);

        Assert.Equal(6, capture.CallCount);
        var (w2, r2, _) = await LoadStateAsync(watch.Id);
        Assert.Equal(CheckRunStatus.Failed, r2.Status);
        Assert.Equal("down 3", r2.ErrorMessage);
        Assert.Equal(1, w2.ConsecutiveFailures);

        var failedEvent = Assert.Single(hub.FailedEvents);
        Assert.False(failedEvent.AutoPaused);
        Assert.Equal(1, failedEvent.ConsecutiveFailures);
    }

    // verifies auto-pause triggers at 10 consecutive failures and does not queue duplicate alerts while paused
    [Fact]
    public async Task ExecuteCheck_TenConsecutiveFailures_AutoPausesWatchAndEnqueuesSingleAutoPausedAlert()
    {
        await ResetTablesAsync();
        var watch = await SeedWatchAsync(DateTimeOffset.UtcNow, consecutiveFailures: 9, enabled: true);
        var capture = new FakePageCaptureService();
        var hub = new FakeHubContext();
        var service = CreateExecutionService(capture, new FakeDiffEvaluator(), hub);

        for (var i = 0; i < 6; i++)
        {
            capture.EnqueueFailure(new InvalidOperationException("unreachable"));
        }

        await service.ExecuteCheckAsync(watch.Id, Ct);
        var (w1, _, a1) = await LoadStateAsync(watch.Id);
        Assert.False(w1.Enabled);
        Assert.Equal(10, w1.ConsecutiveFailures);
        Assert.Equal(AlertType.AutoPaused, Assert.Single(a1).AlertType);
        Assert.True(hub.FailedEvents[0].AutoPaused);

        // a subsequent failure while already paused should not enqueue another AutoPaused alert
        await service.ExecuteCheckAsync(watch.Id, Ct);
        var (w2, _, a2) = await LoadStateAsync(watch.Id);
        Assert.Equal(11, w2.ConsecutiveFailures);
        Assert.Single(a2);
        Assert.False(hub.FailedEvents[1].AutoPaused);
    }

    // verifies MaxConcurrentChecks cap, concurrent SKIP LOCKED uniqueness, and expired lease recovery
    [Fact]
    public async Task CheckSchedulerWorker_CapsConcurrency_PreventsDoubleClaimsAndRecoversExpiredLeases()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var leaseStore = new WorkerLeaseStore(_fixture.DbContextFactory);
        for (var i = 0; i < 4; i++)
        {
            await SeedWatchAsync(now, nextRunAt: now.AddMinutes(-5 + i));
        }

        // 1. concurrency cap = 2 with 4 due watches
        var blocking = new FakeCheckExecutionService(waitForTwo: true);
        using var cappedWorker = CreateScheduler(leaseStore, blocking, maxConcurrent: 2, "capped");

        Assert.Equal(2, await cappedWorker.DispatchDueWatchesAsync(Ct));
        Assert.Equal(0, await cappedWorker.DispatchDueWatchesAsync(Ct));
        await blocking.FirstTwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(2, blocking.MaxConcurrent);

        blocking.Release.SetResult();
        await cappedWorker.WaitForInFlightChecksAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // 2. race two schedulers for the remaining 2 watches via SKIP LOCKED
        var raced = new FakeCheckExecutionService();
        using var workerA = CreateScheduler(leaseStore, raced, maxConcurrent: 2, "worker-a");
        using var workerB = CreateScheduler(leaseStore, raced, maxConcurrent: 2, "worker-b");

        await Task.WhenAll(workerA.DispatchDueWatchesAsync(Ct), workerB.DispatchDueWatchesAsync(Ct));
        await Task.WhenAll(workerA.WaitForInFlightChecksAsync(), workerB.WaitForInFlightChecksAsync());

        var remaining = raced.ExecutedIds.ToList();
        Assert.Equal(2, remaining.Count);
        Assert.Equal(2, remaining.Distinct().Count());
        Assert.Empty(remaining.Intersect(blocking.ExecutedIds));

        // 3. expired lease recovery
        var expiredWatch = await SeedWatchAsync(now, nextRunAt: now.AddMinutes(-10), leaseExpiresAt: now.AddMinutes(-1), lockedBy: "crashed-worker");
        var recovered = new FakeCheckExecutionService();
        using var recoveryWorker = CreateScheduler(leaseStore, recovered, maxConcurrent: 1, "recovery-worker");

        Assert.Equal(1, await recoveryWorker.DispatchDueWatchesAsync(Ct));
        await recoveryWorker.WaitForInFlightChecksAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal([expiredWatch.Id], recovered.ExecutedIds.ToList());
    }

    private static CheckSchedulerWorker CreateScheduler(IWorkerLeaseStore leaseStore, ICheckExecutionService execution, int maxConcurrent, string workerId) =>
        new(leaseStore, execution, Options.Create(new RuntimeOptions { MaxConcurrentChecks = maxConcurrent }),
            TimeProvider.System, NullLogger<CheckSchedulerWorker>.Instance, workerId: workerId);

    private sealed class FakePageCaptureService : IPageCaptureService
    {
        private readonly Queue<(CaptureResult? Result, Exception? Error)> _script = new();
        public int CallCount { get; private set; }
        public Action? OnCaptureFinished { get; set; }

        public void EnqueueResult(CaptureResult result) => _script.Enqueue((result, null));
        public void EnqueueFailure(Exception error) => _script.Enqueue((null, error));

        public Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken = default)
        {
            CallCount++;
            var (result, error) = _script.Dequeue();
            OnCaptureFinished?.Invoke();
            return error is not null ? Task.FromException<CaptureResult>(error) : Task.FromResult(result!);
        }

        public Task<PreviewCaptureResult> CapturePreviewAsync(string url, int settleDelayMs = 1500, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SelectorTestResult> TestSelectorAsync(string url, string cssSelector, int settleDelayMs = 1500, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDiffEvaluator : IDiffEvaluator
    {
        public DiffEvalResult NextResult { get; set; } = new(ShouldAlert: true, Summary: "Change detected.");
        public Action? OnEvaluateStarted { get; set; }

        public Task<DiffEvalResult> EvaluateAsync(DiffEvalRequest request, CancellationToken cancellationToken = default)
        {
            OnEvaluateStarted?.Invoke();
            return Task.FromResult(NextResult);
        }
    }

    private sealed class FakeCheckExecutionService(bool waitForTwo = false) : ICheckExecutionService
    {
        private readonly object _gate = new();
        private int _active;
        public int MaxConcurrent { get; private set; }
        public ConcurrentBag<Guid> ExecutedIds { get; } = [];
        public TaskCompletionSource FirstTwoStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteCheckAsync(Guid watchId, CancellationToken cancellationToken = default)
        {
            ExecutedIds.Add(watchId);
            if (!waitForTwo)
            {
                return;
            }

            lock (_gate)
            {
                _active++;
                MaxConcurrent = Math.Max(MaxConcurrent, _active);
                if (_active == 2)
                {
                    FirstTwoStarted.TrySetResult();
                }
            }

            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_gate) { _active--; }
            }
        }
    }

    private sealed class FakeHubContext : IHubContext<WatchUpdatesHub, IWatchUpdatesClient>, IHubClients<IWatchUpdatesClient>, IWatchUpdatesClient
    {
        public List<CheckStartedEvent> StartedEvents { get; } = [];
        public List<CheckCompletedEvent> CompletedEvents { get; } = [];
        public List<CheckFailedEvent> FailedEvents { get; } = [];
        public List<WatchUpdatedEvent> UpdatedEvents { get; } = [];

        public IHubClients<IWatchUpdatesClient> Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IWatchUpdatesClient All => this;
        public IWatchUpdatesClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
        public IWatchUpdatesClient Client(string connectionId) => this;
        public IWatchUpdatesClient Group(string groupName) => this;
        public IWatchUpdatesClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
        public IWatchUpdatesClient User(string userId) => this;
        public IWatchUpdatesClient Users(IReadOnlyList<string> userIds) => this;
        IWatchUpdatesClient IHubClients<IWatchUpdatesClient>.Clients(IReadOnlyList<string> connectionIds) => this;
        IWatchUpdatesClient IHubClients<IWatchUpdatesClient>.Groups(IReadOnlyList<string> groupNames) => this;

        public Task CheckStarted(CheckStartedEvent payload) { StartedEvents.Add(payload); return Task.CompletedTask; }
        public Task CheckCompleted(CheckCompletedEvent payload) { CompletedEvents.Add(payload); return Task.CompletedTask; }
        public Task CheckFailed(CheckFailedEvent payload) { FailedEvents.Add(payload); return Task.CompletedTask; }
        public Task WatchUpdated(WatchUpdatedEvent payload) { UpdatedEvents.Add(payload); return Task.CompletedTask; }
    }

    // throws DbUpdateException specifically when saving an AlertDelivery row to exercise write-before-commit rollback
    private sealed class FailingAlertSaveDbContextFactory(string connectionString) : IDbContextFactory<DiffWatchDbContext>
    {
        private readonly DbContextOptions<DiffWatchDbContext> _options = new DbContextOptionsBuilder<DiffWatchDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(new FailAlertInsertInterceptor())
            .Options;

        public DiffWatchDbContext CreateDbContext() => new(_options);

        private sealed class FailAlertInsertInterceptor : SaveChangesInterceptor
        {
            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                if (eventData.Context is not null && eventData.Context.ChangeTracker.Entries<AlertDelivery>().Any(e => e.State == EntityState.Added))
                {
                    throw new DbUpdateException("Simulated alert outbox write failure.");
                }

                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }
    }
}
