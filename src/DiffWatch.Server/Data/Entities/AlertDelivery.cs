using DiffWatch.Shared.Enums;

namespace DiffWatch.Server.Data.Entities;

public sealed class AlertDelivery
{
    public Guid Id { get; set; }
    public Guid? CheckRunId { get; set; }
    public Guid WatchId { get; set; }
    public AlertType AlertType { get; set; }
    public string RecipientEmail { get; set; } = string.Empty;
    public AlertDeliveryStatus Status { get; set; } = AlertDeliveryStatus.Pending;
    public int AttemptCount { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Watch Watch { get; set; } = null!;
    public CheckRun? CheckRun { get; set; }
}
