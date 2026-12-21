using System.Text.Json.Serialization;

namespace DiffWatch.Shared.Enums;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SelectorMode
{
    Box,
    Css
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CheckRunStatus
{
    Baseline,
    Unchanged,
    Changed,
    ChangedFiltered, // TODO: Used when optional AI evaluation is added later.
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlertType
{
    Change,
    AutoPaused
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlertDeliveryStatus
{
    Pending,
    Sent,
    Failed
}
