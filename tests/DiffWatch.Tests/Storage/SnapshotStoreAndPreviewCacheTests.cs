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

        var (snapPath, diffPath) = await SavePairAsync(watchId, runId, snapshotBytes, diffBytes);

        Assert.Equal($"{watchId:D}/{runId:D}.png", snapPath);
        Assert.Equal($"{watchId:D}/{runId:D}.diff.png", diffPath);
        Assert.Equal(snapshotBytes, await StorageTestHelpers.ReadAllBytesAsync(_store.OpenRead(snapPath), Ct));
        Assert.Equal(diffBytes, await StorageTestHelpers.ReadAllBytesAsync(_store.OpenRead(diffPath), Ct));

        _store.DeleteIfExists(snapPath);
        _store.DeleteIfExists(snapPath); // deleting a missing file should be a no-op
        Assert.False(_store.Exists(snapPath));
        Assert.Null(_store.OpenRead(snapPath));
    }

    private async Task<(string SnapPath, string DiffPath)> SavePairAsync(Guid watchId, Guid runId, byte[] snapshotBytes, byte[] diffBytes)
    {
        using var batch = _store.BeginWriteBatch();
        var snapPath = await batch.SaveSnapshotAsync(watchId, runId, snapshotBytes, Ct);
        var diffPath = await batch.SaveDiffOverlayAsync(watchId, runId, diffBytes, Ct);
        batch.Keep();
        return (snapPath, diffPath);
    }

    [Theory]
    [InlineData("../escape.png")]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    public void InvalidAndTraversalPaths_AreRejected(string badPath)
    {
        Assert.Throws<ArgumentException>(() => _store.Exists(badPath));
        Assert.Throws<ArgumentException>(() => _store.OpenRead(badPath));
        Assert.Throws<ArgumentException>(() => _store.DeleteIfExists(badPath));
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
    public async Task BeginWriteBatch_DbTransactionFailure_RollsBackFilesAndLeavesExistingBaselineIntact()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var watchId = Guid.NewGuid();
        var baselineRunId = Guid.NewGuid();
        var failedRunId = Guid.NewGuid();

        string baselinePath;
        using (var batch = _store.BeginWriteBatch())
        {
            baselinePath = await batch.SaveSnapshotAsync(watchId, baselineRunId, [1, 2, 3], Ct);

            await using var db = _fixture.CreateDbContext();
            db.Watches.Add(CreateWatch(watchId, "Baseline Watch", now, baselinePath));
            db.CheckRuns.Add(new CheckRun
            {
                Id = baselineRunId,
                WatchId = watchId,
                Status = CheckRunStatus.Baseline,
                SnapshotPath = baselinePath,
                CreatedAt = now
            });
            await db.SaveChangesAsync(Ct);
            batch.Keep();
        }

        await Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            using var batch = _store.BeginWriteBatch();
            var newSnap = await batch.SaveSnapshotAsync(watchId, failedRunId, [4, 5, 6], Ct);
            var newDiff = await batch.SaveDiffOverlayAsync(watchId, failedRunId, [7, 8, 9], Ct);

            await using var db = _fixture.CreateDbContext();
            await using var dbTx = await db.Database.BeginTransactionAsync(Ct);
            db.CheckRuns.Add(new CheckRun
            {
                Id = failedRunId,
                WatchId = Guid.NewGuid(), // nonexistent FK triggers real Postgres error
                Status = CheckRunStatus.Changed,
                SnapshotPath = newSnap,
                DiffImagePath = newDiff,
                CreatedAt = now.AddMinutes(1)
            });
            await db.SaveChangesAsync(Ct);
            await dbTx.CommitAsync(Ct);
            batch.Keep();
        });

        Assert.True(_store.Exists(baselinePath));
        Assert.False(_store.Exists(_store.GetSnapshotRelativePath(watchId, failedRunId)));
        Assert.False(_store.Exists(_store.GetDiffOverlayRelativePath(watchId, failedRunId)));

        await using var verifyDb = _fixture.CreateDbContext();
        Assert.NotNull(await verifyDb.CheckRuns.FindAsync([baselineRunId], Ct));
        Assert.Null(await verifyDb.CheckRuns.FindAsync([failedRunId], Ct));
    }

    // stages files, commits Watch + CheckRun, and verifies disk files match the relative paths in Postgres
    [Fact]
    public async Task BeginWriteBatch_SuccessfulCommit_PersistsFilesAndMatchingRelativePaths()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var watchId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        string snapPath;
        string diffPath;
        using (var batch = _store.BeginWriteBatch())
        {
            snapPath = await batch.SaveSnapshotAsync(watchId, runId, [10, 20, 30], Ct);
            diffPath = await batch.SaveDiffOverlayAsync(watchId, runId, [40, 50, 60], Ct);

            await using var db = _fixture.CreateDbContext();
            await using var dbTx = await db.Database.BeginTransactionAsync(Ct);
            db.Watches.Add(CreateWatch(watchId, "Committed Watch", now, snapPath));
            db.CheckRuns.Add(new CheckRun
            {
                Id = runId,
                WatchId = watchId,
                Status = CheckRunStatus.Changed,
                SnapshotPath = snapPath,
                DiffImagePath = diffPath,
                CreatedAt = now
            });
            await db.SaveChangesAsync(Ct);
            await dbTx.CommitAsync(Ct);
            batch.Keep();
        }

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
        Assert.Equal(pngBytes, await StorageTestHelpers.ReadAllBytesAsync(_cache.TryOpenRead(previewId), Ct));

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(_cache.TryOpenRead(previewId));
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
