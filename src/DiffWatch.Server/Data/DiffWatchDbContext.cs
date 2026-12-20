using DiffWatch.Server.Data.Entities;
using DiffWatch.Shared.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DiffWatch.Server.Data;

// EF Core DbContext mapping watches, check_runs, and alert_deliveries to PostgreSQL
public sealed class DiffWatchDbContext(DbContextOptions<DiffWatchDbContext> options) : DbContext(options)
{
    public DbSet<Watch> Watches => Set<Watch>();
    public DbSet<CheckRun> CheckRuns => Set<CheckRun>();
    public DbSet<AlertDelivery> AlertDeliveries => Set<AlertDelivery>();

    // configures snake_case columns, enum converters, check constraints, FKs, and indexes
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var selectorModeConverter = CreateSnakeCaseEnumConverter<SelectorMode>();
        var checkRunStatusConverter = CreateSnakeCaseEnumConverter<CheckRunStatus>();
        var alertTypeConverter = CreateSnakeCaseEnumConverter<AlertType>();
        var alertDeliveryStatusConverter = CreateSnakeCaseEnumConverter<AlertDeliveryStatus>();

        // watches table: target config, schedule, lease state, and active baseline
        modelBuilder.Entity<Watch>(entity =>
        {
            entity.ToTable("watches", table =>
            {
                table.HasCheckConstraint("ck_watches_selector_mode", "selector_mode IN ('box', 'css')");
                table.HasCheckConstraint("ck_watches_interval_minutes", "interval_minutes >= 1");
                table.HasCheckConstraint("ck_watches_settle_delay_ms", "settle_delay_ms >= 0");
                table.HasCheckConstraint(
                    "ck_watches_pixel_threshold_percent",
                    "pixel_threshold_percent >= 0 AND pixel_threshold_percent <= 100");
                table.HasCheckConstraint("ck_watches_consecutive_failures", "consecutive_failures >= 0");
            });

            entity.HasKey(w => w.Id);

            entity.Property(w => w.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(w => w.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            entity.Property(w => w.Url).HasColumnName("url").HasMaxLength(2048).IsRequired();
            entity.Property(w => w.SelectorMode)
                .HasColumnName("selector_mode")
                .HasMaxLength(16)
                .HasConversion(selectorModeConverter)
                .IsRequired();
            entity.Property(w => w.CropX).HasColumnName("crop_x");
            entity.Property(w => w.CropY).HasColumnName("crop_y");
            entity.Property(w => w.CropW).HasColumnName("crop_w");
            entity.Property(w => w.CropH).HasColumnName("crop_h");
            entity.Property(w => w.CssSelector).HasColumnName("css_selector").HasMaxLength(1024);
            entity.Property(w => w.SettleDelayMs).HasColumnName("settle_delay_ms").HasDefaultValue(1500).ValueGeneratedNever().IsRequired();
            entity.Property(w => w.PixelThresholdPercent)
                .HasColumnName("pixel_threshold_percent")
                .HasDefaultValue(0.1)
                .ValueGeneratedNever()
                .IsRequired();

            entity.Property(w => w.Enabled).HasColumnName("enabled").HasDefaultValue(true).ValueGeneratedNever().IsRequired();
            entity.Property(w => w.IntervalMinutes).HasColumnName("interval_minutes").HasDefaultValue(5).ValueGeneratedNever().IsRequired();
            entity.Property(w => w.NextRunAt).HasColumnName("next_run_at").IsRequired();
            entity.Property(w => w.ManualTriggerRequestedAt).HasColumnName("manual_trigger_requested_at");
            entity.Property(w => w.LeaseExpiresAt).HasColumnName("lease_expires_at");
            entity.Property(w => w.LockedBy).HasColumnName("locked_by").HasMaxLength(128);

            entity.Property(w => w.BaselineRunId).HasColumnName("baseline_run_id");
            entity.Property(w => w.BaselineSnapshotPath).HasColumnName("baseline_snapshot_path").HasMaxLength(1024);
            entity.Property(w => w.BaselineText).HasColumnName("baseline_text");
            entity.Property(w => w.ConsecutiveFailures)
                .HasColumnName("consecutive_failures")
                .HasDefaultValue(0)
                .IsRequired();

            entity.Property(w => w.AiPrompt).HasColumnName("ai_prompt");
            entity.Property(w => w.RecipientEmailOverride)
                .HasColumnName("recipient_email_override")
                .HasMaxLength(320);
            entity.Property(w => w.CreatedAt).HasColumnName("created_at").IsRequired();
            entity.Property(w => w.UpdatedAt).HasColumnName("updated_at").IsRequired();

            entity.HasOne(w => w.BaselineRun)
                .WithMany()
                .HasForeignKey(w => w.BaselineRunId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("fk_watches_baseline_run_id");

            entity.HasIndex(w => new { w.Enabled, w.NextRunAt })
                .HasDatabaseName("ix_watches_enabled_next_run_at");

            entity.HasIndex(w => w.ManualTriggerRequestedAt)
                .HasDatabaseName("ix_watches_manual_trigger_requested_at")
                .HasFilter("manual_trigger_requested_at IS NOT NULL");

            entity.HasIndex(w => w.BaselineRunId)
                .HasDatabaseName("ix_watches_baseline_run_id");
        });

        // check_runs table: immutable history of each check execution
        modelBuilder.Entity<CheckRun>(entity =>
        {
            entity.ToTable("check_runs", table =>
            {
                table.HasCheckConstraint(
                    "ck_check_runs_status",
                    "status IN ('baseline', 'unchanged', 'changed', 'changed_filtered', 'failed')");
                table.HasCheckConstraint("ck_check_runs_duration_ms", "duration_ms >= 0");
            });

            entity.HasKey(r => r.Id);

            entity.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(r => r.WatchId).HasColumnName("watch_id").IsRequired();
            entity.Property(r => r.Status)
                .HasColumnName("status")
                .HasMaxLength(32)
                .HasConversion(checkRunStatusConverter)
                .IsRequired();
            entity.Property(r => r.PixelDiffPercent).HasColumnName("pixel_diff_percent");
            entity.Property(r => r.SnapshotPath).HasColumnName("snapshot_path").HasMaxLength(1024);
            entity.Property(r => r.DiffImagePath).HasColumnName("diff_image_path").HasMaxLength(1024);
            entity.Property(r => r.ExtractedText).HasColumnName("extracted_text");
            entity.Property(r => r.TextDiffJson).HasColumnName("text_diff_json").HasColumnType("jsonb");
            entity.Property(r => r.AiSummary).HasColumnName("ai_summary");
            entity.Property(r => r.AiShouldAlert).HasColumnName("ai_should_alert");
            entity.Property(r => r.ErrorMessage).HasColumnName("error_message");
            entity.Property(r => r.DurationMs).HasColumnName("duration_ms").HasDefaultValue(0).IsRequired();
            entity.Property(r => r.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasOne(r => r.Watch)
                .WithMany(w => w.CheckRuns)
                .HasForeignKey(r => r.WatchId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("fk_check_runs_watch_id");

            entity.HasIndex(r => new { r.WatchId, r.CreatedAt })
                .IsDescending(false, true)
                .HasDatabaseName("ix_check_runs_watch_id_created_at");
        });

        // alert_deliveries table: transactional outbox for retryable email alerts
        modelBuilder.Entity<AlertDelivery>(entity =>
        {
            entity.ToTable("alert_deliveries", table =>
            {
                table.HasCheckConstraint("ck_alert_deliveries_alert_type", "alert_type IN ('change', 'auto_paused')");
                table.HasCheckConstraint("ck_alert_deliveries_status", "status IN ('pending', 'sent', 'failed')");
                table.HasCheckConstraint("ck_alert_deliveries_attempt_count", "attempt_count >= 0");
            });

            entity.HasKey(a => a.Id);

            entity.Property(a => a.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(a => a.CheckRunId).HasColumnName("check_run_id");
            entity.Property(a => a.WatchId).HasColumnName("watch_id").IsRequired();
            entity.Property(a => a.AlertType)
                .HasColumnName("alert_type")
                .HasMaxLength(32)
                .HasConversion(alertTypeConverter)
                .IsRequired();
            entity.Property(a => a.RecipientEmail).HasColumnName("recipient_email").HasMaxLength(320).IsRequired();
            entity.Property(a => a.Status)
                .HasColumnName("status")
                .HasMaxLength(32)
                .HasConversion(alertDeliveryStatusConverter)
                .IsRequired();
            entity.Property(a => a.AttemptCount).HasColumnName("attempt_count").HasDefaultValue(0).IsRequired();
            entity.Property(a => a.NextAttemptAt).HasColumnName("next_attempt_at").IsRequired();
            entity.Property(a => a.LastError).HasColumnName("last_error");
            entity.Property(a => a.SentAt).HasColumnName("sent_at");
            entity.Property(a => a.CreatedAt).HasColumnName("created_at").IsRequired();

            entity.HasOne(a => a.Watch)
                .WithMany(w => w.AlertDeliveries)
                .HasForeignKey(a => a.WatchId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("fk_alert_deliveries_watch_id");

            entity.HasOne(a => a.CheckRun)
                .WithMany(r => r.AlertDeliveries)
                .HasForeignKey(a => a.CheckRunId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("fk_alert_deliveries_check_run_id");

            entity.HasIndex(a => new { a.Status, a.NextAttemptAt })
                .HasDatabaseName("ix_alert_deliveries_status_next_attempt_at");

            entity.HasIndex(a => a.WatchId)
                .HasDatabaseName("ix_alert_deliveries_watch_id");

            entity.HasIndex(a => a.CheckRunId)
                .HasDatabaseName("ix_alert_deliveries_check_run_id");
        });
    }

    // builds a bidirectional EF value converter storing PascalCase enums as snake_case strings
    private static ValueConverter<TEnum, string> CreateSnakeCaseEnumConverter<TEnum>()
        where TEnum : struct, Enum
    {
        var toDb = Enum.GetValues<TEnum>()
            .ToDictionary(v => v, v => ToSnakeCase(v.ToString()));
        var fromDb = toDb.ToDictionary(kvp => kvp.Value, kvp => kvp.Key, StringComparer.Ordinal);

        return new ValueConverter<TEnum, string>(
            v => toDb[v],
            v => fromDb[v]);
    }

    // converts a PascalCase enum name to snake_case (e.g. ChangedFiltered -> changed_filtered)
    private static string ToSnakeCase(string pascalCase) =>
        string.Concat(pascalCase.Select((c, i) =>
            i > 0 && char.IsUpper(c)
                ? $"_{char.ToLowerInvariant(c)}"
                : char.ToLowerInvariant(c).ToString()));
}

// lets dotnet ef CLI instantiate DiffWatchDbContext when generating migrations
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<DiffWatchDbContext>
{
    public DiffWatchDbContext CreateDbContext(string[] args)
    {
        var connectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__Default")
            ?? "Host=localhost;Port=5432;Database=diffwatch;Username=diffwatch;Password=changeme";

        var optionsBuilder = new DbContextOptionsBuilder<DiffWatchDbContext>();
        optionsBuilder.UseNpgsql(connectionString);

        return new DiffWatchDbContext(optionsBuilder.Options);
    }
}

// applies pending EF Core migrations automatically on server startup
public sealed class DatabaseMigrationHostedService(
    IDbContextFactory<DiffWatchDbContext> dbFactory,
    ILogger<DatabaseMigrationHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Applying PostgreSQL database migrations...");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.Database.MigrateAsync(cancellationToken);
        logger.LogInformation("PostgreSQL database migrations applied.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
