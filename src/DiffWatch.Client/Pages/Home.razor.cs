using DiffWatch.Client.Services;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Components;

namespace DiffWatch.Client.Pages;

public partial class Home : ComponentBase, IDisposable
{
    private const string SettingsMenuKey = "__settings__";

    private enum FilterMode
    {
        All,
        Active,
        Paused,
        Issues
    }

    private sealed record FilterTab(FilterMode Key, string Label);

    private static readonly FilterTab[] FilterTabs =
    [
        new(FilterMode.All, "All"),
        new(FilterMode.Active, "Active"),
        new(FilterMode.Paused, "Paused"),
        new(FilterMode.Issues, "Issues")
    ];

    [Inject] private DiffWatchApiClient ApiClient { get; set; } = default!;
    [Inject] private WatchUpdatesClient UpdatesClient { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    private readonly List<WatchSummaryDto> _watches = [];
    private readonly HashSet<Guid> _busyWatchIds = [];
    private readonly HashSet<Guid> _queuedFeedbackIds = [];

    private bool _loading = true;
    private bool _sendingTestEmail;
    private bool _attentionCollapsed;
    private bool _otherCollapsed;
    private FilterMode _activeFilter = FilterMode.All;
    private string _searchQuery = string.Empty;
    private string? _openMenuKey;
    private Guid? _pendingDeleteId;
    private string? _successMessage;
    private string? _errorMessage;

    protected override async Task OnInitializedAsync()
    {
        UpdatesClient.CheckStarted += HandleCheckStarted;
        UpdatesClient.CheckCompleted += HandleCheckCompleted;
        UpdatesClient.CheckFailed += HandleCheckFailed;
        UpdatesClient.WatchUpdated += HandleWatchUpdated;
        UpdatesClient.Reconnected += HandleReconnectedAsync;

        await LoadWatchesAsync();
        await UpdatesClient.EnsureStartedAsync();
    }

    private async Task LoadWatchesAsync()
    {
        try
        {
            var items = await ApiClient.GetWatchesAsync();
            _watches.Clear();
            _watches.AddRange(items);
            _errorMessage = null;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Failed to load watches: {ex.Message}";
        }
        finally
        {
            _loading = false;
            StateHasChanged();
        }
    }

    private IEnumerable<WatchSummaryDto> GetFilteredWatches()
    {
        var query = _searchQuery.Trim();
        return _watches.Where(w =>
            MatchesFilter(w, _activeFilter)
            && (query.Length == 0
                || w.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || w.Url.Contains(query, StringComparison.OrdinalIgnoreCase)));
    }

    // Failed and auto-paused rows sort above Changed inside Needs attention
    private List<WatchSummaryDto> GetNeedsAttentionWatches() =>
        GetFilteredWatches()
            .Where(NeedsAttention)
            .OrderBy(w => IsFailedOrAutoPaused(w) ? 0 : 1)
            .ThenByDescending(w => w.LatestRunAt ?? DateTimeOffset.MinValue)
            .ToList();

    private List<WatchSummaryDto> GetOtherWatches() =>
        GetFilteredWatches()
            .Where(w => !NeedsAttention(w))
            .OrderByDescending(w => w.IsRunning)
            .ThenByDescending(w => w.Enabled)
            .ThenByDescending(w => w.LatestRunAt ?? DateTimeOffset.MinValue)
            .ToList();

    private int GetFilterCount(FilterMode mode) => _watches.Count(w => MatchesFilter(w, mode));

    private string GetOtherSectionTitle(bool hasAttention) => (_activeFilter, hasAttention) switch
    {
        (FilterMode.Paused, false) => "Paused watches",
        (FilterMode.Active, false) => "Active watches",
        (_, false) => "Watches",
        _ => "Other watches"
    };

    private static bool MatchesFilter(WatchSummaryDto watch, FilterMode mode) => mode switch
    {
        FilterMode.All => true,
        FilterMode.Active => watch.Enabled,
        FilterMode.Paused => !watch.Enabled,
        FilterMode.Issues => IsIssue(watch),
        _ => true
    };

    private static bool IsFailedOrAutoPaused(WatchSummaryDto watch) =>
        watch.IsAutoPaused || watch.LatestRunStatus == CheckRunStatus.Failed;

    private static bool NeedsAttention(WatchSummaryDto watch) =>
        IsFailedOrAutoPaused(watch) || watch.LatestRunStatus == CheckRunStatus.Changed;

    private static bool IsIssue(WatchSummaryDto watch) =>
        watch.IsAutoPaused || watch.LatestRunStatus == CheckRunStatus.Failed || watch.ConsecutiveFailures > 0;

    private void SetFilter(FilterMode mode)
    {
        _activeFilter = mode;
        CloseMenus();
    }

    private void ToggleSettingsMenu()
    {
        _pendingDeleteId = null;
        _openMenuKey = _openMenuKey == SettingsMenuKey ? null : SettingsMenuKey;
    }

    private void ToggleRowMenu(string menuKey)
    {
        if (_openMenuKey == menuKey)
        {
            CloseMenus();
        }
        else
        {
            _pendingDeleteId = null;
            _openMenuKey = menuKey;
        }
    }

    private void CloseMenus()
    {
        _openMenuKey = null;
        _pendingDeleteId = null;
    }

    private void NavigateToHistory(Guid watchId)
    {
        CloseMenus();
        Navigation.NavigateTo($"/watches/{watchId:D}/runs");
    }

    private void NavigateToEdit(Guid watchId)
    {
        CloseMenus();
        Navigation.NavigateTo($"/watches/{watchId:D}/edit");
    }

    private async Task SendTestEmailAsync()
    {
        _sendingTestEmail = true;
        _errorMessage = null;
        _successMessage = null;

        try
        {
            var result = await ApiClient.SendTestEmailAsync();
            CloseMenus();
            _successMessage = $"Test email sent to {result.RecipientEmail} at {result.SentAt.ToLocalTime():t}.";
        }
        catch (Exception ex)
        {
            CloseMenus();
            _errorMessage = $"Test email failed: {ex.Message}";
        }
        finally
        {
            _sendingTestEmail = false;
        }
    }

    private async Task RunMenuActionAsync(
        Guid watchId,
        Func<Guid, CancellationToken, Task<WatchDetailDto>> action,
        string successMessage)
    {
        CloseMenus();
        await RunWatchActionAsync(watchId, action, successMessage, showQueuedFeedback: false);
    }

    private async Task RunWatchActionAsync(
        Guid watchId,
        Func<Guid, CancellationToken, Task<WatchDetailDto>> action,
        string successMessage,
        bool showQueuedFeedback)
    {
        _busyWatchIds.Add(watchId);
        _errorMessage = null;

        try
        {
            await action(watchId, CancellationToken.None);
            _successMessage = successMessage;

            if (showQueuedFeedback)
            {
                _queuedFeedbackIds.Add(watchId);
                _ = ClearQueuedFeedbackAsync(watchId);
            }
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _busyWatchIds.Remove(watchId);
        }
    }

    private async Task ClearQueuedFeedbackAsync(Guid watchId)
    {
        await Task.Delay(1400);
        _queuedFeedbackIds.Remove(watchId);
        await InvokeAsync(StateHasChanged);
    }

    private async Task ConfirmDeleteAsync(Guid watchId)
    {
        _busyWatchIds.Add(watchId);
        _errorMessage = null;

        try
        {
            await ApiClient.DeleteWatchAsync(watchId);
            _watches.RemoveAll(w => w.Id == watchId);
            CloseMenus();
            _successMessage = "Watch deleted.";
        }
        catch (Exception ex)
        {
            CloseMenus();
            _errorMessage = $"Failed to delete watch: {ex.Message}";
        }
        finally
        {
            _busyWatchIds.Remove(watchId);
        }
    }

    private void ApplyUpdate(Action apply)
    {
        apply();
        _ = InvokeAsync(StateHasChanged);
    }

    private void HandleCheckStarted(CheckStartedEvent evt) => ApplyUpdate(() => WatchUpdatesClient.Apply(_watches, evt));
    private void HandleCheckCompleted(CheckCompletedEvent evt) => ApplyUpdate(() => WatchUpdatesClient.Apply(_watches, evt));
    private void HandleCheckFailed(CheckFailedEvent evt) => ApplyUpdate(() => WatchUpdatesClient.Apply(_watches, evt));
    private void HandleWatchUpdated(WatchUpdatedEvent evt) => ApplyUpdate(() => WatchUpdatesClient.Apply(_watches, evt));

    private Task HandleReconnectedAsync() => InvokeAsync(LoadWatchesAsync);

    private static string GetDotClass(WatchSummaryDto watch)
    {
        if (watch.IsRunning)
        {
            return "dot dot-running";
        }

        if (IsFailedOrAutoPaused(watch))
        {
            return "dot dot-err";
        }

        return watch.LatestRunStatus == CheckRunStatus.Changed
            ? "dot dot-warn"
            : "dot dot-neutral";
    }

    private static string GetStatusPillClass(WatchSummaryDto watch) => watch.LatestRunStatus switch
    {
        CheckRunStatus.Failed => "pill pill-err tabular",
        CheckRunStatus.Changed => "pill pill-warn tabular",
        CheckRunStatus.ChangedFiltered => "pill pill-filtered tabular",
        _ => "pill pill-neutral tabular"
    };

    private static string FormatStatusPill(WatchSummaryDto watch) => watch.LatestRunStatus switch
    {
        CheckRunStatus.Failed => "Failed",
        CheckRunStatus.Changed => watch.LatestPixelDiffPercent.HasValue
            ? $"Changed · {watch.LatestPixelDiffPercent.Value:0.00}%"
            : "Changed",
        CheckRunStatus.Unchanged => watch.LatestPixelDiffPercent.HasValue
            ? $"Unchanged · {watch.LatestPixelDiffPercent.Value:0.00}%"
            : "Unchanged",
        CheckRunStatus.ChangedFiltered => watch.LatestPixelDiffPercent.HasValue
            ? $"Filtered · {watch.LatestPixelDiffPercent.Value:0.00}%"
            : "Filtered",
        CheckRunStatus.Baseline => "Baseline",
        _ => "Pending"
    };

    private static string FormatTimestamp(DateTimeOffset? value)
    {
        if (!value.HasValue)
        {
            return "never";
        }

        var local = value.Value.ToLocalTime();
        var delta = DateTimeOffset.UtcNow - value.Value;
        var absDelta = delta.Duration();

        if (absDelta < TimeSpan.FromSeconds(45))
        {
            return delta.TotalSeconds >= 0 ? "just now" : "in <1m";
        }

        if (absDelta < TimeSpan.FromHours(1))
        {
            var mins = Math.Max(1, (int)Math.Round(absDelta.TotalMinutes));
            return delta.TotalSeconds >= 0 ? $"{mins}m ago" : $"in {mins}m";
        }

        if (absDelta < TimeSpan.FromHours(24))
        {
            var hrs = Math.Max(1, (int)Math.Round(absDelta.TotalHours));
            return delta.TotalSeconds >= 0 ? $"{hrs}h ago" : $"in {hrs}h";
        }

        return local.Date == DateTime.Now.Date.AddDays(-1)
            ? "Yesterday"
            : local.ToString("MMM d");
    }

    public void Dispose()
    {
        UpdatesClient.CheckStarted -= HandleCheckStarted;
        UpdatesClient.CheckCompleted -= HandleCheckCompleted;
        UpdatesClient.CheckFailed -= HandleCheckFailed;
        UpdatesClient.WatchUpdated -= HandleWatchUpdated;
        UpdatesClient.Reconnected -= HandleReconnectedAsync;
    }
}
