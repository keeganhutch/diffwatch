using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Server.Services.Storage;
using DiffWatch.Shared.Enums;
using DiffWatch.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DiffWatch.Tests.Storage;

public sealed class SnapshotStoreTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"diffwatch-store-{Guid.NewGuid():N}");
    private readonly LocalFileSnapshotStore _store;

    public SnapshotStoreTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _store = new LocalFileSnapshotStore(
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

    // checks {watchId}/{runId}.png and .diff.png format, byte round-trip, and idempotent deletes
    [Fact]
    public async Task SaveAndRead_UsesNormalizedRelativePathsAndRoundTripsBytes()
    {
        var watchId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        byte[] snapshotBytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        byte[] diffBytes = [0x89, 0x50, 0x4E, 0x47, 4, 5, 6];

        var (snapPath, diffPath) = await _store.ExecuteWithSnapshotSafetyAsync(async (tx, ct) =>
            (await tx.SaveSnapshotAsync(watchId, runId, snapshotBytes, ct),
             await tx.SaveDiffOverlayAsync(watchId, runId, diffBytes, ct)), Ct);

        Assert.Equal($"{watchId:D}/{runId:D}.png", snapPath);
        Assert.Equal($"{watchId:D}/{runId:D}.diff.png", diffPath);
        Assert.Equal(snapshotBytes, await StorageTestHelpers.ReadAllBytesAsync(await _store.OpenReadAsync(snapPath, Ct), Ct));
        Assert.Equal(diffBytes, await StorageTestHelpers.ReadAllBytesAsync(await _store.OpenReadAsync(diffPath, Ct), Ct));

        await _store.DeleteIfExistsAsync(snapPath, Ct);
        await _store.DeleteIfExistsAsync(snapPath, Ct); // deleting a missing file should be a no-op
        Assert.False(_store.Exists(snapPath));
        Assert.Null(await _store.OpenReadAsync(snapPath, Ct));
    }

    [Theory]
    [InlineData("../escape.png")]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    public async Task InvalidAndTraversalPaths_AreRejected(string badPath)
    {
        Assert.Throws<ArgumentException>(() => _store.Exists(badPath));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.OpenReadAsync(badPath, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.DeleteIfExistsAsync(badPath, Ct));
    }
}

[Collection(PostgresDatabaseCollection.Name)]
public sealed class SnapshotStorePostgresTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly PostgresDatabaseFixture _fixture;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"diffwatch-store-pg-{Guid.NewGuid():N}");
    private readonly LocalFileSnapshotStore _store;

    public SnapshotStorePostgresTests(PostgresDatabaseFixture fixture)
    {
        _fixture = fixture;
        Directory.CreateDirectory(_tempRoot);
        _store = new LocalFileSnapshotStore(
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
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE alert_deliveries, check_runs, watches RESTART IDENTITY CASCADE;",
            Ct);
    }

    private static Watch CreateWatch(Guid id, string name, DateTimeOffset now, string baselinePath) => new()
    {
        Id = id,
        Name = name,
        Url = "https://example.com",
        SelectorMode = SelectorMode.Box,
        CreatedAt = now,
        UpdatedAt = now,
        NextRunAt = now.AddMinutes(5),
        BaselineSnapshotPath = baselinePath
    };

    // stages snapshot + overlay files before hitting a Postgres FK failure and checks zero orphans remain
    [Fact]
    public async Task ExecuteWithSnapshotSafetyAsync_DbTransactionFailure_RollsBackFilesAndLeavesExistingBaselineIntact()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var watchId = Guid.NewGuid();
        var baselineRunId = Guid.NewGuid();
        var failedRunId = Guid.NewGuid();

        var baselinePath = await _store.ExecuteWithSnapshotSafetyAsync(async (tx, ct) =>
        {
            var relPath = await tx.SaveSnapshotAsync(watchId, baselineRunId, new byte[] { 1, 2, 3 }, ct);

            await using var db = _fixture.CreateDbContext();
            db.Watches.Add(CreateWatch(watchId, "Baseline Watch", now, relPath));
            db.CheckRuns.Add(new CheckRun
            {
                Id = baselineRunId,
                WatchId = watchId,
                Status = CheckRunStatus.Baseline,
                SnapshotPath = relPath,
                CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
            return relPath;
        }, Ct);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            _store.ExecuteWithSnapshotSafetyAsync<bool>(async (tx, ct) =>
            {
                var newSnap = await tx.SaveSnapshotAsync(watchId, failedRunId, new byte[] { 4, 5, 6 }, ct);
                var newDiff = await tx.SaveDiffOverlayAsync(watchId, failedRunId, new byte[] { 7, 8, 9 }, ct);

                await using var db = _fixture.CreateDbContext();
                await using var dbTx = await db.Database.BeginTransactionAsync(ct);
                db.CheckRuns.Add(new CheckRun
                {
                    Id = failedRunId,
                    WatchId = Guid.NewGuid(), // nonexistent FK triggers real Postgres error
                    Status = CheckRunStatus.Changed,
                    SnapshotPath = newSnap,
                    DiffImagePath = newDiff,
                    CreatedAt = now.AddMinutes(1)
                });
                await db.SaveChangesAsync(ct);
                await dbTx.CommitAsync(ct);
                return true;
            }, Ct));

        Assert.True(_store.Exists(baselinePath));
        Assert.False(_store.Exists(_store.GetSnapshotRelativePath(watchId, failedRunId)));
        Assert.False(_store.Exists(_store.GetDiffOverlayRelativePath(watchId, failedRunId)));

        await using var verifyDb = _fixture.CreateDbContext();
        Assert.NotNull(await verifyDb.CheckRuns.FindAsync([baselineRunId], Ct));
        Assert.Null(await verifyDb.CheckRuns.FindAsync([failedRunId], Ct));
    }

    // stages files, commits Watch + CheckRun, and verifies disk files match the relative paths in Postgres
    [Fact]
    public async Task ExecuteWithSnapshotSafetyAsync_SuccessfulCommit_PersistsFilesAndMatchingRelativePaths()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var watchId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        var (snapPath, diffPath) = await _store.ExecuteWithSnapshotSafetyAsync(async (tx, ct) =>
        {
            var s = await tx.SaveSnapshotAsync(watchId, runId, new byte[] { 10, 20, 30 }, ct);
            var d = await tx.SaveDiffOverlayAsync(watchId, runId, new byte[] { 40, 50, 60 }, ct);

            await using var db = _fixture.CreateDbContext();
            await using var dbTx = await db.Database.BeginTransactionAsync(ct);
            db.Watches.Add(CreateWatch(watchId, "Committed Watch", now, s));
            db.CheckRuns.Add(new CheckRun
            {
                Id = runId,
                WatchId = watchId,
                Status = CheckRunStatus.Changed,
                SnapshotPath = s,
                DiffImagePath = d,
                CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
            await dbTx.CommitAsync(ct);
            return (s, d);
        }, Ct);

        Assert.True(_store.Exists(snapPath));
        Assert.True(_store.Exists(diffPath));

        await using var verifyDb = _fixture.CreateDbContext();
        var run = await verifyDb.CheckRuns.SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(snapPath, run.SnapshotPath);
        Assert.Equal(diffPath, run.DiffImagePath);
    }
}

public sealed class PreviewCacheTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"diffwatch-preview-{Guid.NewGuid():N}");
    private readonly string _previewDir;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
    private readonly DiskPreviewCache _cache;

    public PreviewCacheTests()
    {
        Directory.CreateDirectory(_tempRoot);
        _previewDir = Path.Combine(_tempRoot, "_previews");
        _cache = new DiskPreviewCache(
            Options.Create(new RuntimeOptions { SnapshotStoragePath = _tempRoot, PreviewTtlMinutes = 15 }),
            _clock,
            NullLogger<DiskPreviewCache>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    // advances fake clock past TTL to verify lazy deletion on read
    [Fact]
    public async Task StoreAndRead_ServesPngBeforeTtlAndReturnsNullAfterExpiration()
    {
        byte[] pngBytes = [0x89, 0x50, 0x4E, 0x47, 7, 8, 9];
        var previewId = await _cache.StoreAsync(pngBytes, TimeSpan.FromMinutes(5), Ct);

        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(pngBytes, await StorageTestHelpers.ReadAllBytesAsync(await _cache.TryOpenReadAsync(previewId, Ct), Ct));

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await _cache.TryOpenReadAsync(previewId, Ct));
        Assert.False(File.Exists(Path.Combine(_previewDir, $"{previewId:N}.png")));
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}

internal static class StorageTestHelpers
{
    public static async Task<byte[]> ReadAllBytesAsync(Stream? stream, CancellationToken ct)
    {
        Assert.NotNull(stream);
        await using (stream!)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            return ms.ToArray();
        }
    }
}
