using DiffWatch.Shared.Enums;

namespace DiffWatch.Server.Data.Entities;

public sealed class Watch
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public SelectorMode SelectorMode { get; set; } = SelectorMode.Box;
    public int? CropX { get; set; }
    public int? CropY { get; set; }
    public int? CropW { get; set; }
    public int? CropH { get; set; }
    public string? CssSelector { get; set; }
    public int SettleDelayMs { get; set; } = 1500;
    public double PixelThresholdPercent { get; set; } = 0.1;

    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 5;
    public DateTimeOffset NextRunAt { get; set; }
    public DateTimeOffset? ManualTriggerRequestedAt { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public string? LockedBy { get; set; }

    public Guid? BaselineRunId { get; set; }
    public string? BaselineSnapshotPath { get; set; }
    public string? BaselineText { get; set; }
    public int ConsecutiveFailures { get; set; }

    // TODO: Wire up optional AI evaluation later.
    public string? AiPrompt { get; set; }
    public string? RecipientEmailOverride { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public CheckRun? BaselineRun { get; set; }
    public ICollection<CheckRun> CheckRuns { get; set; } = new List<CheckRun>();
    public ICollection<AlertDelivery> AlertDeliveries { get; set; } = new List<AlertDelivery>();
}
