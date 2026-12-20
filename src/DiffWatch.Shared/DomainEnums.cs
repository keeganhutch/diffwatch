namespace DiffWatch.Shared.Enums;

public enum SelectorMode
{
    Box,
    Css
}

public enum CheckRunStatus
{
    Baseline,
    Unchanged,
    Changed,
    ChangedFiltered, // TODO: Used when optional AI evaluation is added later.
    Failed
}

public enum AlertType
{
    Change,
    AutoPaused
}

public enum AlertDeliveryStatus
{
    Pending,
    Sent,
    Failed
}
