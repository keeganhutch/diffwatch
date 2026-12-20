using System.Data;
using DiffWatch.Server.Data;
using DiffWatch.Server.Data.Entities;
using DiffWatch.Shared.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace DiffWatch.Tests.Data;

[Collection(PostgresDatabaseCollection.Name)]
public sealed class DatabaseSchemaAndMigrationTests(PostgresDatabaseFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // truncates all tables between tests while reusing the Postgres container
    private async Task ResetTablesAsync()
    {
        await using var db = fixture.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE alert_deliveries, check_runs, watches RESTART IDENTITY CASCADE;",
            Ct);
    }

    private static Watch CreateWatch(
        DateTimeOffset now,
        bool enabled = true,
        DateTimeOffset? nextRunAt = null,
        DateTimeOffset? manualTriggerRequestedAt = null,
        DateTimeOffset? leaseExpiresAt = null,
        string? lockedBy = null,
        int intervalMinutes = 5,
        int settleDelayMs = 1500,
        double pixelThresholdPercent = 0.5) => new()
        {
            Id = Guid.NewGuid(),
            Name = "Example Watch",
            Url = "https://example.com",
            SelectorMode = SelectorMode.Box,
            CropX = 10,
            CropY = 20,
            CropW = 300,
            CropH = 200,
            SettleDelayMs = settleDelayMs,
            PixelThresholdPercent = pixelThresholdPercent,
            Enabled = enabled,
            IntervalMinutes = intervalMinutes,
            NextRunAt = nextRunAt ?? now.AddMinutes(-1),
            ManualTriggerRequestedAt = manualTriggerRequestedAt,
            LeaseExpiresAt = leaseExpiresAt,
            LockedBy = lockedBy,
            CreatedAt = now,
            UpdatedAt = now
        };

    [Fact]
    public async Task Migrations_ApplyCleanly_WithNoPendingMigrations()
    {
        await using var db = fixture.CreateDbContext();

        var applied = (await db.Database.GetAppliedMigrationsAsync(Ct)).ToList();
        var pending = (await db.Database.GetPendingMigrationsAsync(Ct)).ToList();

        Assert.NotEmpty(applied);
        Assert.Empty(pending);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Schema_ContainsExpectedTablesAndCompositeIndexes()
    {
        await using var db = fixture.CreateDbContext();
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(Ct);
        }

        var tables = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT tablename FROM pg_tables WHERE schemaname = 'public';";
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.Contains("watches", tables);
        Assert.Contains("check_runs", tables);
        Assert.Contains("alert_deliveries", tables);

        var indexes = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT indexname FROM pg_indexes WHERE schemaname = 'public';";
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                indexes.Add(reader.GetString(0));
            }
        }

        Assert.Contains("ix_watches_enabled_next_run_at", indexes);
        Assert.Contains("ix_alert_deliveries_status_next_attempt_at", indexes);
        Assert.Contains("ix_check_runs_watch_id_created_at", indexes);
        Assert.Contains("ix_watches_manual_trigger_requested_at", indexes);
    }

    [Fact]
    public async Task CrudAndRelations_PersistAndCascadeCorrectly()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;

        var watch = CreateWatch(now);
        var run = new CheckRun
        {
            Id = Guid.NewGuid(),
            WatchId = watch.Id,
            Status = CheckRunStatus.ChangedFiltered,
            PixelDiffPercent = 3.25,
            SnapshotPath = $"{watch.Id}/run.png",
            DiffImagePath = $"{watch.Id}/run-diff.png",
            ExtractedText = "Price: $12",
            TextDiffJson = """{"added":["$12"],"removed":["$10"]}""",
            AiSummary = "Price increased from $10 to $12.",
            AiShouldAlert = false,
            DurationMs = 420,
            CreatedAt = now
        };
        var alert = new AlertDelivery
        {
            Id = Guid.NewGuid(),
            WatchId = watch.Id,
            CheckRunId = run.Id,
            AlertType = AlertType.Change,
            RecipientEmail = "alerts@example.com",
            Status = AlertDeliveryStatus.Pending,
            AttemptCount = 0,
            NextAttemptAt = now,
            CreatedAt = now
        };

        await using (var db = fixture.CreateDbContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            db.Watches.Add(watch);
            db.CheckRuns.Add(run);
            await db.SaveChangesAsync(Ct);

            watch.BaselineRunId = run.Id;
            watch.BaselineSnapshotPath = run.SnapshotPath;
            watch.BaselineText = run.ExtractedText;
            db.AlertDeliveries.Add(alert);
            await db.SaveChangesAsync(Ct);

            await tx.CommitAsync(Ct);
        }

        await using (var verifyDb = fixture.CreateDbContext())
        {
            var loadedWatch = await verifyDb.Watches
                .Include(w => w.BaselineRun)
                .Include(w => w.CheckRuns)
                .Include(w => w.AlertDeliveries)
                .SingleAsync(w => w.Id == watch.Id, Ct);

            Assert.Equal(SelectorMode.Box, loadedWatch.SelectorMode);
            Assert.Equal(run.Id, loadedWatch.BaselineRunId);
            Assert.NotNull(loadedWatch.BaselineRun);
            Assert.Equal(CheckRunStatus.ChangedFiltered, loadedWatch.BaselineRun.Status);
            Assert.Contains("$12", loadedWatch.BaselineRun.TextDiffJson);
            Assert.Single(loadedWatch.CheckRuns);
            Assert.Single(loadedWatch.AlertDeliveries);
            Assert.Equal(AlertType.Change, loadedWatch.AlertDeliveries.Single().AlertType);
            Assert.Equal(AlertDeliveryStatus.Pending, loadedWatch.AlertDeliveries.Single().Status);

            await verifyDb.Watches.Where(w => w.Id == watch.Id).ExecuteDeleteAsync(Ct);
        }

        await using (var afterDeleteDb = fixture.CreateDbContext())
        {
            Assert.Empty(await afterDeleteDb.Watches.ToListAsync(Ct));
            Assert.Empty(await afterDeleteDb.CheckRuns.ToListAsync(Ct));
            Assert.Empty(await afterDeleteDb.AlertDeliveries.ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task CheckConstraints_RejectInvalidInterval()
    {
        await ResetTablesAsync();
        var watch = CreateWatch(DateTimeOffset.UtcNow, intervalMinutes: 0);

        await using var db = fixture.CreateDbContext();
        db.Watches.Add(watch);

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        var pgEx = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal("23514", pgEx.SqlState);
        Assert.Equal("ck_watches_interval_minutes", pgEx.ConstraintName);
    }

    // EF Core omits CLR defaults (false/0) on insert unless ValueGeneratedNever is set
    [Fact]
    public async Task ExplicitClrDefaults_PersistVerbatimInsteadOfSqlDefaults()
    {
        await ResetTablesAsync();
        var watch = CreateWatch(
            DateTimeOffset.UtcNow,
            enabled: false,
            settleDelayMs: 0,
            pixelThresholdPercent: 0.0);

        await using (var db = fixture.CreateDbContext())
        {
            db.Watches.Add(watch);
            await db.SaveChangesAsync(Ct);
        }

        await using var verifyDb = fixture.CreateDbContext();
        var reloaded = await verifyDb.Watches.SingleAsync(w => w.Id == watch.Id, Ct);
        Assert.False(reloaded.Enabled);
        Assert.Equal(0, reloaded.SettleDelayMs);
        Assert.Equal(0.0, reloaded.PixelThresholdPercent);
    }

    [Fact]
    public async Task WorkerLeaseStore_ClaimNextDueWatch_PreventsDoubleClaimsAndRecoversExpiredLeases()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var leaseStore = new WorkerLeaseStore(fixture.DbContextFactory);

        var dueWatch = CreateWatch(now, enabled: true, nextRunAt: now.AddMinutes(-5));
        await using (var db = fixture.CreateDbContext())
        {
            db.Watches.Add(dueWatch);
            await db.SaveChangesAsync(Ct);
        }

        // Concurrent race: only 1 worker should claim the single due watch.
        var results = await Task.WhenAll(
            Enumerable.Range(0, 6)
                .Select(i => leaseStore.ClaimNextDueWatchAsync($"worker-{i}", TimeSpan.FromMinutes(2), now, Ct)));

        var claimedIds = results.Where(id => id.HasValue).Select(id => id!.Value).ToList();
        Assert.Single(claimedIds);
        Assert.Equal(dueWatch.Id, claimedIds[0]);

        // Expired lease recovery: after lease expiry, another worker can claim it.
        var afterExpiry = now.AddMinutes(3);
        var recoveredId = await leaseStore.ClaimNextDueWatchAsync("recovery-worker", TimeSpan.FromMinutes(2), afterExpiry, Ct);
        Assert.Equal(dueWatch.Id, recoveredId);

        // Disabled watch with manual_trigger_requested_at is still claimed.
        var manualWatch = CreateWatch(
            afterExpiry,
            enabled: false,
            nextRunAt: afterExpiry.AddDays(1),
            manualTriggerRequestedAt: afterExpiry.AddSeconds(-1));
        await using (var db = fixture.CreateDbContext())
        {
            db.Watches.Add(manualWatch);
            await db.SaveChangesAsync(Ct);
        }

        var manualClaimedId = await leaseStore.ClaimNextDueWatchAsync("manual-worker", TimeSpan.FromMinutes(2), afterExpiry, Ct);
        Assert.Equal(manualWatch.Id, manualClaimedId);
    }

    [Fact]
    public async Task WorkerLeaseStore_ClaimNextDueAlert_PreventsDoubleClaims()
    {
        await ResetTablesAsync();
        var now = DateTimeOffset.UtcNow;
        var leaseStore = new WorkerLeaseStore(fixture.DbContextFactory);

        var watch = CreateWatch(now);
        var alert = new AlertDelivery
        {
            Id = Guid.NewGuid(),
            WatchId = watch.Id,
            AlertType = AlertType.AutoPaused,
            RecipientEmail = "alerts@example.com",
            Status = AlertDeliveryStatus.Pending,
            AttemptCount = 0,
            NextAttemptAt = now.AddSeconds(-10),
            CreatedAt = now
        };

        await using (var db = fixture.CreateDbContext())
        {
            db.Watches.Add(watch);
            db.AlertDeliveries.Add(alert);
            await db.SaveChangesAsync(Ct);
        }

        var results = await Task.WhenAll(
            Enumerable.Range(0, 6)
                .Select(_ => leaseStore.ClaimNextDueAlertAsync(TimeSpan.FromMinutes(1), now, Ct)));

        var claimedIds = results.Where(id => id.HasValue).Select(id => id!.Value).ToList();
        Assert.Single(claimedIds);
        Assert.Equal(alert.Id, claimedIds[0]);

        await using var verifyDb = fixture.CreateDbContext();
        var updatedAlert = await verifyDb.AlertDeliveries.SingleAsync(a => a.Id == alert.Id, Ct);
        Assert.Equal(1, updatedAlert.AttemptCount);
        Assert.True(updatedAlert.NextAttemptAt > now);
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresDatabaseCollection : ICollectionFixture<PostgresDatabaseFixture>
{
    public const string Name = "PostgresDatabase";
}

public sealed class PostgresDatabaseFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    public IDbContextFactory<DiffWatchDbContext> DbContextFactory { get; private set; } = null!;

    // starts a Postgres 17 container and runs migrations once for the test collection
    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();

        var options = new DbContextOptionsBuilder<DiffWatchDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;

        DbContextFactory = new SimpleDbContextFactory(options);

        await using var db = await DbContextFactory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    public DiffWatchDbContext CreateDbContext() => DbContextFactory.CreateDbContext();

    private sealed class SimpleDbContextFactory(DbContextOptions<DiffWatchDbContext> options)
        : IDbContextFactory<DiffWatchDbContext>
    {
        public DiffWatchDbContext CreateDbContext() => new(options);
    }
}
