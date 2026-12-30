using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Server.Services.Alerting;
using DiffWatch.Server.Services.Diff;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Server.Services.Workers;
using DiffWatch.Shared.Enums;
using DiffWatch.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DiffWatch.Tests.Workers;

[Collection(PostgresDatabaseCollection.Name)]
public sealed class AlertDispatcherAndCleanupTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] SampleOverlayPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    private readonly PostgresDatabaseFixture _fixture;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"diffwatch-alerts-{Guid.NewGuid():N}");
    private readonly LocalFileSnapshotStore _snapshotStore;
    private readonly DiskPreviewCache _previewCache;
    private readonly WorkerLeaseStore _leaseStore;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

    public AlertDispatcherAndCleanupTests(PostgresDatabaseFixture fixture)
    {
        _fixture = fixture;
        Directory.CreateDirectory(_tempRoot);
        var runtimeOptions = Options.Create(new RuntimeOptions { SnapshotStoragePath = _tempRoot });
        _snapshotStore = new LocalFileSnapshotStore(runtimeOptions, NullLogger<LocalFileSnapshotStore>.Instance);
        _previewCache = new DiskPreviewCache(runtimeOptions, _clock, NullLogger<DiskPreviewCache>.Instance);
        _leaseStore = new WorkerLeaseStore(fixture.DbContextFactory);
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

    private AlertDispatcherWorker CreateWorker(FakeEmailSender emailSender) =>
        new(_leaseStore, _fixture.DbContextFactory, _snapshotStore, emailSender, _clock, NullLogger<AlertDispatcherWorker>.Instance);

    private SnapshotCleanupWorker CreateCleanupWorker() =>
        new(_fixture.DbContextFactory, _snapshotStore, _previewCache, _clock, NullLogger<SnapshotCleanupWorker>.Instance);

    private Watch CreateWatch(bool enabled = true, int consecutiveFailures = 0)
    {
        var now = _clock.GetUtcNow();
        return new Watch
        {
            Id = Guid.NewGuid(),
            Name = "Pricing Watch",
            Url = "https://example.com/pricing",
            Enabled = enabled,
            NextRunAt = now.AddMinutes(5),
            ConsecutiveFailures = consecutiveFailures,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private async Task<AlertDelivery> SeedAlertAsync(
        Watch watch,
        AlertType alertType,
        CheckRun? run = null,
        string recipient = "alerts@example.com")
    {
        var now = _clock.GetUtcNow();
        var alert = new AlertDelivery
        {
            Id = Guid.NewGuid(),
            WatchId = watch.Id,
            CheckRunId = run?.Id,
            AlertType = alertType,
            RecipientEmail = recipient,
            Status = AlertDeliveryStatus.Pending,
            NextAttemptAt = now,
            CreatedAt = now
        };

        await using var db = _fixture.CreateDbContext();
        db.Watches.Add(watch);
        if (run is not null)
        {
            db.CheckRuns.Add(run);
        }

        db.AlertDeliveries.Add(alert);
        await db.SaveChangesAsync(Ct);
        return alert;
    }

    private async Task<AlertDelivery> LoadAlertAsync(Guid alertId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.AlertDeliveries.SingleAsync(a => a.Id == alertId, Ct);
    }

    [Fact]
    public async Task AlertDispatcher_ChangeAlert_SendsOverlayPngAndTextExcerptAndMarksSent()
    {
        await ResetTablesAsync();
        var now = _clock.GetUtcNow();
        var watch = CreateWatch();
        var runId = Guid.NewGuid();

        string overlayPath;
        using (var batch = _snapshotStore.BeginWriteBatch())
        {
            overlayPath = await batch.SaveDiffOverlayAsync(watch.Id, runId, SampleOverlayPng, Ct);
            batch.Keep();
        }

        var run = new CheckRun
        {
            Id = runId,
            WatchId = watch.Id,
            Status = CheckRunStatus.Changed,
            PixelDiffPercent = 4.25,
            DiffImagePath = overlayPath,
            TextDiffJson = new DiffPlexDomDiffService().Compare("Price: $20", "Price: $15").DiffJson,
            AiSummary = "Price dropped.",
            AiShouldAlert = true,
            DurationMs = 150,
            CreatedAt = now
        };
        var alert = await SeedAlertAsync(watch, AlertType.Change, run, recipient: "custom@example.com");

        var emailSender = new FakeEmailSender();
        var worker = CreateWorker(emailSender);

        Assert.True(await worker.ProcessNextDueAlertAsync(Ct));
        Assert.False(await worker.ProcessNextDueAlertAsync(Ct));

        var sent = Assert.Single(emailSender.DiffAlerts);
        Assert.Equal("Pricing Watch", sent.WatchName);
        Assert.Equal("https://example.com/pricing", sent.WatchUrl);
        Assert.Equal(4.25, sent.PixelDiffPercent);
        Assert.Equal("Price dropped.", sent.AiSummary);
        Assert.Equal("custom@example.com", sent.RecipientEmailOverride);
        Assert.Equal(SampleOverlayPng, sent.DiffOverlayPng);
        Assert.NotNull(sent.TextDiffExcerpt);
        Assert.Contains("- Price: $20", sent.TextDiffExcerpt);
        Assert.Contains("+ Price: $15", sent.TextDiffExcerpt);

        var stored = await LoadAlertAsync(alert.Id);
        Assert.Equal(AlertDeliveryStatus.Sent, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal(now, stored.SentAt);
        Assert.Null(stored.LastError);
    }

    // missing overlay files and unexpected text_diff_json shapes should degrade gracefully instead of blocking delivery
    [Fact]
    public async Task AlertDispatcher_ChangeAlertWithMissingOverlayAndMalformedJson_StillSendsEmail()
    {
        await ResetTablesAsync();
        var now = _clock.GetUtcNow();
        var watch = CreateWatch();
        var run = new CheckRun
        {
            Id = Guid.NewGuid(),
            WatchId = watch.Id,
            Status = CheckRunStatus.Changed,
            PixelDiffPercent = 1.5,
            DiffImagePath = $"{watch.Id:D}/{Guid.NewGuid():D}.diff.png",
            // valid jsonb for Postgres, but wrong shape for List<TextDiffLineDto> so deserialization throws JsonException
            TextDiffJson = """{"unexpected":true}""",
            DurationMs = 120,
            CreatedAt = now
        };
        var alert = await SeedAlertAsync(watch, AlertType.Change, run);

        var emailSender = new FakeEmailSender();
        var worker = CreateWorker(emailSender);

        Assert.True(await worker.ProcessNextDueAlertAsync(Ct));

        var sent = Assert.Single(emailSender.DiffAlerts);
        Assert.Null(sent.DiffOverlayPng);
        Assert.Null(sent.TextDiffExcerpt);

        var stored = await LoadAlertAsync(alert.Id);
        Assert.Equal(AlertDeliveryStatus.Sent, stored.Status);
    }

    [Fact]
    public async Task AlertDispatcher_AutoPausedAlert_SendsFailureDetailsAndMarksSent()
    {
        await ResetTablesAsync();
        var now = _clock.GetUtcNow();
        var watch = CreateWatch(enabled: false, consecutiveFailures: 10);
        var run = new CheckRun
        {
            Id = Guid.NewGuid(),
            WatchId = watch.Id,
            Status = CheckRunStatus.Failed,
            ErrorMessage = "Navigation timed out",
            DurationMs = 45000,
            CreatedAt = now
        };
        var alert = await SeedAlertAsync(watch, AlertType.AutoPaused, run, recipient: "ops@example.com");

        var emailSender = new FakeEmailSender();
        var worker = CreateWorker(emailSender);

        Assert.True(await worker.ProcessNextDueAlertAsync(Ct));

        var sent = Assert.Single(emailSender.AutoPausedAlerts);
        Assert.Equal("Pricing Watch", sent.WatchName);
        Assert.Equal("https://example.com/pricing", sent.WatchUrl);
        Assert.Equal(10, sent.ConsecutiveFailures);
        Assert.Equal("Navigation timed out", sent.LastError);
        Assert.Equal("ops@example.com", sent.RecipientEmailOverride);

        var stored = await LoadAlertAsync(alert.Id);
        Assert.Equal(AlertDeliveryStatus.Sent, stored.Status);
        Assert.Equal(now, stored.SentAt);
    }

    // checks SKIP LOCKED single-claim behavior, 30s/60s/120s/240s exponential backoff, and Failed status on attempt 5
    [Fact]
    public async Task AlertDispatcher_TransientSmtpFailures_BacksOffWithoutDoubleClaims_AndMarksFailedAtMaxAttempts()
    {
        await ResetTablesAsync();
        var alert = await SeedAlertAsync(CreateWatch(), AlertType.AutoPaused);

        var emailSender = new FakeEmailSender { ExceptionToThrow = new IOException("SMTP unavailable") };
        var worker1 = CreateWorker(emailSender);
        var worker2 = CreateWorker(emailSender);

        for (var attempt = 1; attempt < AlertDispatcherWorker.MaxAttempts; attempt++)
        {
            var beforeAttempt = _clock.GetUtcNow();
            var results = await Task.WhenAll(
                worker1.ProcessNextDueAlertAsync(Ct),
                worker2.ProcessNextDueAlertAsync(Ct));
            Assert.Single(results, processed => processed);

            var expectedDelay = TimeSpan.FromSeconds(30 * (1 << (attempt - 1)));
            var stored = await LoadAlertAsync(alert.Id);
            Assert.Equal(AlertDeliveryStatus.Pending, stored.Status);
            Assert.Equal(attempt, stored.AttemptCount);
            Assert.Equal("SMTP unavailable", stored.LastError);
            Assert.Equal(beforeAttempt.Add(expectedDelay), stored.NextAttemptAt);

            // should not be claimed before the backoff window elapses
            _clock.Advance(expectedDelay - TimeSpan.FromSeconds(1));
            Assert.False(await worker1.ProcessNextDueAlertAsync(Ct));

            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(await worker1.ProcessNextDueAlertAsync(Ct));

        var failed = await LoadAlertAsync(alert.Id);
        Assert.Equal(AlertDeliveryStatus.Failed, failed.Status);
        Assert.Equal(AlertDispatcherWorker.MaxAttempts, failed.AttemptCount);
        Assert.Null(failed.SentAt);
        Assert.Equal("SMTP unavailable", failed.LastError);

        _clock.Advance(TimeSpan.FromHours(1));
        Assert.False(await worker1.ProcessNextDueAlertAsync(Ct));
    }

    [Fact]
    public async Task SnapshotCleanup_PrunesExpiredPreviews_AndKeepsActivePreviews()
    {
        await ResetTablesAsync();
        var expiredId = await _previewCache.StoreAsync(SampleOverlayPng, TimeSpan.FromMinutes(2), Ct);
        var activeId = await _previewCache.StoreAsync(SampleOverlayPng, TimeSpan.FromMinutes(15), Ct);

        _clock.Advance(TimeSpan.FromMinutes(3));
        var result = await CreateCleanupWorker().RunCleanupPassAsync(Ct);

        Assert.Equal(1, result.PrunedPreviews);
        Assert.Null(_previewCache.TryOpenRead(expiredId));
        await using var activeStream = _previewCache.TryOpenRead(activeId);
        Assert.NotNull(activeStream);
    }

    // pins the oldest run as active baseline to verify retention keeps its snapshot while pruning its old diff overlay
    [Fact]
    public async Task SnapshotCleanup_EnforcesRetentionLimit_WhilePreservingActiveBaseline()
    {
        await ResetTablesAsync();
        var now = _clock.GetUtcNow();
        var watch = CreateWatch();
        var totalRuns = RuntimeOptions.RetentionChangedRuns + 3;
        var runs = new List<CheckRun>(totalRuns);

        using (var batch = _snapshotStore.BeginWriteBatch())
        {
            for (var i = 0; i < totalRuns; i++)
            {
                var runId = Guid.NewGuid();
                runs.Add(new CheckRun
                {
                    Id = runId,
                    WatchId = watch.Id,
                    Status = i % 2 == 0 ? CheckRunStatus.Changed : CheckRunStatus.ChangedFiltered,
                    SnapshotPath = await batch.SaveSnapshotAsync(watch.Id, runId, SampleOverlayPng, Ct),
                    DiffImagePath = await batch.SaveDiffOverlayAsync(watch.Id, runId, SampleOverlayPng, Ct),
                    DurationMs = 100,
                    CreatedAt = now.AddMinutes(i)
                });
            }

            batch.Keep();
        }

        var baselineRun = runs[0];
        await using (var db = _fixture.CreateDbContext())
        {
            db.Watches.Add(watch);
            db.CheckRuns.AddRange(runs);
            await db.SaveChangesAsync(Ct);

            // set baseline FK after both rows exist to avoid an EF circular insert dependency
            watch.BaselineRunId = baselineRun.Id;
            watch.BaselineSnapshotPath = baselineRun.SnapshotPath;
            await db.SaveChangesAsync(Ct);
        }

        var result = await CreateCleanupWorker().RunCleanupPassAsync(Ct);

        // 2 old non-baseline runs (snapshot + diff) + baseline run's diff overlay = 5
        Assert.Equal(5, result.PrunedRetentionFiles);

        await using var verifyDb = _fixture.CreateDbContext();
        var dbRuns = await verifyDb.CheckRuns
            .AsNoTracking()
            .Where(r => r.WatchId == watch.Id)
            .ToDictionaryAsync(r => r.Id, Ct);

        Assert.Equal(baselineRun.SnapshotPath, dbRuns[baselineRun.Id].SnapshotPath);
        Assert.Null(dbRuns[baselineRun.Id].DiffImagePath);
        Assert.True(_snapshotStore.Exists(baselineRun.SnapshotPath!));
        Assert.False(_snapshotStore.Exists(baselineRun.DiffImagePath!));

        foreach (var oldRun in runs.Skip(1).Take(2))
        {
            Assert.Null(dbRuns[oldRun.Id].SnapshotPath);
            Assert.Null(dbRuns[oldRun.Id].DiffImagePath);
            Assert.False(_snapshotStore.Exists(oldRun.SnapshotPath!));
            Assert.False(_snapshotStore.Exists(oldRun.DiffImagePath!));
        }

        foreach (var retained in runs.Skip(3))
        {
            Assert.Equal(retained.SnapshotPath, dbRuns[retained.Id].SnapshotPath);
            Assert.Equal(retained.DiffImagePath, dbRuns[retained.Id].DiffImagePath);
            Assert.True(_snapshotStore.Exists(retained.SnapshotPath!));
            Assert.True(_snapshotStore.Exists(retained.DiffImagePath!));
        }
    }

    [Fact]
    public async Task SnapshotCleanup_DeletesOldOrphans_AndSkipsGraceWindowPreviewsAndTempFiles()
    {
        await ResetTablesAsync();
        var now = _clock.GetUtcNow();
        var watch = CreateWatch();

        string baselinePath, oldOrphanPath, recentOrphanPath;
        using (var batch = _snapshotStore.BeginWriteBatch())
        {
            baselinePath = await batch.SaveSnapshotAsync(watch.Id, Guid.NewGuid(), SampleOverlayPng, Ct);
            oldOrphanPath = await batch.SaveSnapshotAsync(watch.Id, Guid.NewGuid(), SampleOverlayPng, Ct);
            recentOrphanPath = await batch.SaveSnapshotAsync(watch.Id, Guid.NewGuid(), SampleOverlayPng, Ct);
            batch.Keep();
        }

        var oldTempFullPath = Path.Combine(_tempRoot, watch.Id.ToString("D"), "in-flight.png.tmp");
        await File.WriteAllBytesAsync(oldTempFullPath, SampleOverlayPng, Ct);
        var activePreviewId = await _previewCache.StoreAsync(SampleOverlayPng, TimeSpan.FromMinutes(15), Ct);

        // set mtimes relative to FakeTimeProvider so the grace-window check ignores wall clock
        var olderThanGrace = now.AddMinutes(-10).UtcDateTime;
        var insideGrace = now.AddMinutes(-1).UtcDateTime;
        File.SetLastWriteTimeUtc(Path.Combine(_tempRoot, baselinePath), olderThanGrace);
        File.SetLastWriteTimeUtc(Path.Combine(_tempRoot, oldOrphanPath), olderThanGrace);
        File.SetLastWriteTimeUtc(Path.Combine(_tempRoot, recentOrphanPath), insideGrace);
        File.SetLastWriteTimeUtc(oldTempFullPath, olderThanGrace);

        watch.BaselineSnapshotPath = baselinePath;
        await using (var db = _fixture.CreateDbContext())
        {
            db.Watches.Add(watch);
            await db.SaveChangesAsync(Ct);
        }

        var result = await CreateCleanupWorker().RunCleanupPassAsync(Ct);

        Assert.Equal(1, result.DeletedOrphanFiles);
        Assert.False(_snapshotStore.Exists(oldOrphanPath));
        Assert.True(_snapshotStore.Exists(baselinePath));
        Assert.True(_snapshotStore.Exists(recentOrphanPath));
        Assert.True(File.Exists(oldTempFullPath));
        await using var previewStream = _previewCache.TryOpenRead(activePreviewId);
        Assert.NotNull(previewStream);
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public List<DiffAlertEmailRequest> DiffAlerts { get; } = [];
        public List<AutoPausedAlertEmailRequest> AutoPausedAlerts { get; } = [];
        public Exception? ExceptionToThrow { get; set; }

        public Task SendTestEmailAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SendDiffAlertAsync(DiffAlertEmailRequest request, CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                return Task.FromException(ExceptionToThrow);
            }

            DiffAlerts.Add(request);
            return Task.CompletedTask;
        }

        public Task SendAutoPausedAlertAsync(AutoPausedAlertEmailRequest request, CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                return Task.FromException(ExceptionToThrow);
            }

            AutoPausedAlerts.Add(request);
            return Task.CompletedTask;
        }
    }
}
