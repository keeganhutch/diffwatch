using DiffWatch.Shared.Enums;

namespace DiffWatch.Server.Data.Entities;

public sealed class CheckRun
{
    public Guid Id { get; set; }
    public Guid WatchId { get; set; }
    public CheckRunStatus Status { get; set; }
    public double? PixelDiffPercent { get; set; }
    public string? SnapshotPath { get; set; }
    public string? DiffImagePath { get; set; }
    public string? ExtractedText { get; set; }
    public string? TextDiffJson { get; set; }
    // TODO: Wire up optional AI evaluation later.
    public string? AiSummary { get; set; }
    public bool? AiShouldAlert { get; set; }
    public string? ErrorMessage { get; set; }
    public int DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Watch Watch { get; set; } = null!;
    public ICollection<AlertDelivery> AlertDeliveries { get; set; } = new List<AlertDelivery>();
}
