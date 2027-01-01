using System.Net;
using DiffWatch.Client.Services;
using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace DiffWatch.Client.Pages;

public partial class WatchHistory : ComponentBase, IDisposable
{
    private const int PageSize = 10;
    private static readonly TimeSpan RelativeTimeRefreshInterval = TimeSpan.FromSeconds(20);

    private sealed record FilterTab(CheckRunStatus? Status, string Label);

    private static readonly FilterTab[] FilterTabs =
    [
        new(null, "All"),
        new(CheckRunStatus.Changed, "Changed"),
        new(CheckRunStatus.ChangedFiltered, "Filtered"),
        new(CheckRunStatus.Failed, "Failed")
    ];

    [Parameter] public Guid Id { get; set; }

    [Inject] private DiffWatchApiClient ApiClient { get; set; } = default!;
    [Inject] private WatchUpdatesClient UpdatesClient { get; set; } = default!;

    private readonly List<CheckRunSummaryDto> _runs = [];
    private readonly Dictionary<Guid, CheckRunDetailDto> _runDetailsCache = [];

    private Guid _loadedWatchId;
    private WatchDetailDto? _watch;
    private CheckRunDetailDto? _selectedRun;
    private Guid? _selectedRunId;
    private int _detailRequestVersion;

    private bool _loading = true;
    private bool _notFound;
    private bool _deleted;
    private string? _loadError;
    private bool _loadingRuns;
    private string? _runsLoadError;
    private bool _loadingMore;
    private bool _hasMoreRuns;
    private bool _loadingRunDetail;
    private string? _runDetailError;
    private bool _busyAction;
    private bool _menuOpen;
    private CheckRunStatus? _activeFilter;
    private string? _successMessage;
    private string? _errorMessage;
    private Timer? _relativeTimeTimer;
    private bool _disposed;

    protected override async Task OnInitializedAsync()
    {
        UpdatesClient.CheckStarted += HandleCheckStarted;
        UpdatesClient.CheckCompleted += HandleCheckCompleted;
        UpdatesClient.CheckFailed += HandleCheckFailed;
        UpdatesClient.WatchUpdated += HandleWatchUpdated;
        UpdatesClient.AddReconnectHandler(HandleReconnectedAsync);

        _relativeTimeTimer = new Timer(
            _ => HandleRelativeTimeTick(),
            null,
            RelativeTimeRefreshInterval,
            RelativeTimeRefreshInterval);

        await UpdatesClient.EnsureStartedAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_loadedWatchId == Id)
        {
            return;
        }

        _loadedWatchId = Id;
        await LoadInitialAsync();
    }

    private void ResetPageState()
    {
        _watch = null;
        _runs.Clear();
        _runDetailsCache.Clear();
        _selectedRun = null;
        _selectedRunId = null;
        _detailRequestVersion++;
        _loading = true;
        _notFound = false;
        _deleted = false;
        _loadError = null;
        _loadingRuns = false;
        _runsLoadError = null;
        _loadingMore = false;
        _hasMoreRuns = false;
        _loadingRunDetail = false;
        _runDetailError = null;
        _busyAction = false;
        _menuOpen = false;
        _activeFilter = null;
        _successMessage = null;
        _errorMessage = null;
    }

    private async Task LoadInitialAsync()
    {
        ResetPageState();

        try
        {
            _watch = await ApiClient.GetWatchAsync(Id);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _notFound = true;
        }
        catch (Exception ex)
        {
            _loadError = ex.Message;
        }

        if (_watch is not null)
        {
            await FetchFirstRunsPageAsync();
        }

        _loading = false;

        if (_watch is not null && _runs.Count > 0)
        {
            await SelectRunAsync(_runs[0].Id);
        }
    }

    private async Task RetryRunsAsync()
    {
        await FetchFirstRunsPageAsync();

        if (_runs.Count > 0)
        {
            await SelectRunAsync(_runs[0].Id);
        }
    }

    private async Task FetchFirstRunsPageAsync()
    {
        if (_loadingRuns)
        {
            return;
        }

        _loadingRuns = true;

        try
        {
            // fetch one extra item to know whether older runs exist without a total-count wrapper
            var batch = await ApiClient.GetWatchRunsAsync(Id, limit: PageSize + 1, offset: 0);
            _runs.Clear();
            _hasMoreRuns = batch.Count > PageSize;
            _runs.AddRange(batch.Take(PageSize));
            _runsLoadError = null;
        }
        catch (Exception ex)
        {
            _runsLoadError = ex.Message;
        }
        finally
        {
            _loadingRuns = false;
        }
    }

    private async Task LoadOlderRunsAsync()
    {
        if (_loadingMore || !_hasMoreRuns)
        {
            return;
        }

        _loadingMore = true;
        _errorMessage = null;

        try
        {
            var batch = await ApiClient.GetWatchRunsAsync(Id, limit: PageSize + 1, offset: _runs.Count);
            _hasMoreRuns = batch.Count > PageSize;

            var existingIds = _runs.Select(r => r.Id).ToHashSet();
            foreach (var run in batch.Take(PageSize))
            {
                if (existingIds.Add(run.Id))
                {
                    _runs.Add(run);
                }
            }
        }
        catch (Exception ex)
        {
            _errorMessage = $"Failed to load older runs: {ex.Message}";
        }
        finally
        {
            _loadingMore = false;
        }
    }

    private async Task SelectRunAsync(Guid runId)
    {
        // increment before checking the cache so any slower in-flight request cannot overwrite a cached hit
        var requestVersion = ++_detailRequestVersion;
        _selectedRunId = runId;
        _runDetailError = null;

        if (_runDetailsCache.TryGetValue(runId, out var cached))
        {
            _selectedRun = cached;
            _loadingRunDetail = false;
            return;
        }

        _selectedRun = null;
        _loadingRunDetail = true;

        try
        {
            var detail = await ApiClient.GetRunAsync(runId);
            _runDetailsCache[runId] = detail;

            if (requestVersion == _detailRequestVersion)
            {
                _selectedRun = detail;
            }
        }
        catch (Exception ex)
        {
            if (requestVersion == _detailRequestVersion)
            {
                _runDetailError = $"Failed to load run details: {ex.Message}";
            }
        }
        finally
        {
            if (requestVersion == _detailRequestVersion)
            {
                _loadingRunDetail = false;
            }
        }
    }

    private async Task RetrySelectedRunAsync()
    {
        if (!_selectedRunId.HasValue)
        {
            return;
        }

        _runDetailsCache.Remove(_selectedRunId.Value);
        await SelectRunAsync(_selectedRunId.Value);
    }

    private async Task SetFilterAsync(CheckRunStatus? filter)
    {
        _activeFilter = filter;

        var filtered = GetFilteredRuns();
        var selectionStillVisible = _selectedRunId.HasValue && filtered.Any(r => r.Id == _selectedRunId.Value);
        if (filtered.Count > 0 && !selectionStillVisible)
        {
            await SelectRunAsync(filtered[0].Id);
        }
    }

    private List<CheckRunSummaryDto> GetFilteredRuns() =>
        _activeFilter.HasValue ? _runs.Where(r => r.Status == _activeFilter.Value).ToList() : _runs;

    private string FormatTimelineCount(int visibleCount)
    {
        if (_activeFilter.HasValue)
        {
            return visibleCount == 1 ? "1 matching" : $"{visibleCount} matching";
        }

        if (_hasMoreRuns)
        {
            return $"{_runs.Count}+ runs";
        }

        return _runs.Count == 1 ? "1 run" : $"{_runs.Count} runs";
    }

    private void HandleKeyDown(KeyboardEventArgs e)
    {
        if (_menuOpen && e.Key == "Escape")
        {
            _menuOpen = false;
        }
    }

    private async Task CheckNowAsync()
    {
        if (_watch is null)
        {
            return;
        }

        _busyAction = true;
        _errorMessage = null;

        try
        {
            _watch = await ApiClient.CheckNowAsync(_watch.Id);
            _successMessage = "Check queued.";
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _busyAction = false;
        }
    }

    private async Task PauseWatchAsync()
    {
        if (_watch is null)
        {
            return;
        }

        _menuOpen = false;
        _busyAction = true;
        _errorMessage = null;

        try
        {
            _watch = await ApiClient.PauseWatchAsync(_watch.Id);
            _successMessage = "Watch paused.";
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _busyAction = false;
        }
    }

    private async Task ResumeWatchAsync()
    {
        if (_watch is null)
        {
            return;
        }

        _menuOpen = false;
        _busyAction = true;
        _errorMessage = null;

        try
        {
            _watch = await ApiClient.ResumeWatchAsync(_watch.Id);
            _successMessage = "Watch resumed.";
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _busyAction = false;
        }
    }

    private async Task ResetBaselineAsync()
    {
        if (_watch is null)
        {
            return;
        }

        _menuOpen = false;
        _busyAction = true;
        _errorMessage = null;

        try
        {
            _watch = await ApiClient.ResetBaselineAsync(_watch.Id);
            _successMessage = "Baseline reset queued.";
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
        }
        finally
        {
            _busyAction = false;
        }
    }

    private string? GetLatestFailureError() =>
        _runs.FirstOrDefault(r => r.Status == CheckRunStatus.Failed && !string.IsNullOrWhiteSpace(r.ErrorMessage))?.ErrorMessage;

    private static string GetWatchStatePillClass(WatchDetailDto watch)
    {
        if (watch.IsRunning)
        {
            return "pill pill-running tabular state-pill";
        }

        if (watch.IsAutoPaused)
        {
            return "pill pill-err tabular state-pill";
        }

        return "pill pill-neutral tabular state-pill";
    }

    private static string FormatWatchStateLabel(WatchDetailDto watch)
    {
        if (watch.IsRunning)
        {
            return "Checking now";
        }

        if (watch.IsAutoPaused)
        {
            return watch.ConsecutiveFailures == 1
                ? "Auto-paused · 1 failure"
                : $"Auto-paused · {watch.ConsecutiveFailures} failures";
        }

        return watch.Enabled ? "Active" : "Paused";
    }

    private static string FormatSelectorMode(WatchDetailDto watch)
    {
        if (watch.SelectorMode != SelectorMode.Css)
        {
            return "Bounding box";
        }

        return string.IsNullOrWhiteSpace(watch.CssSelector)
            ? "CSS selector"
            : $"CSS selector ({watch.CssSelector})";
    }

    private static string FormatNextRunLabel(WatchDetailDto watch)
    {
        if (watch.IsAutoPaused)
        {
            return "Auto-paused";
        }

        if (!watch.Enabled)
        {
            return "Paused";
        }

        if (watch.IsRunning)
        {
            return "Checking now";
        }

        return $"Next {RunFormatting.FormatRelativeTime(watch.NextRunAt)}";
    }

    private static string GetRunDotClass(CheckRunStatus status) => status switch
    {
        CheckRunStatus.Changed => "dot dot-warn",
        CheckRunStatus.ChangedFiltered => "dot dot-filtered",
        CheckRunStatus.Failed => "dot dot-err",
        _ => "dot dot-neutral"
    };

    private void HandleCheckStarted(CheckStartedEvent evt)
    {
        if (_disposed || evt.WatchId != Id || _watch is null)
        {
            return;
        }

        _watch = WatchUpdatesClient.Apply(_watch, evt);
        _ = InvokeAsync(StateHasChanged);
    }

    private void HandleCheckCompleted(CheckCompletedEvent evt)
    {
        if (_disposed || evt.WatchId != Id || _watch is null)
        {
            return;
        }

        _watch = WatchUpdatesClient.Apply(_watch, _runs, evt);
        _runDetailsCache.Remove(evt.CheckRunId);
        _runsLoadError = null;

        if (!_selectedRunId.HasValue)
        {
            _ = InvokeAsync(() => SelectRunAndRefreshAsync(evt.CheckRunId));
        }
        else
        {
            _ = InvokeAsync(StateHasChanged);
        }
    }

    private void HandleCheckFailed(CheckFailedEvent evt)
    {
        if (_disposed || evt.WatchId != Id || _watch is null)
        {
            return;
        }

        _watch = WatchUpdatesClient.Apply(_watch, _runs, evt);
        _runsLoadError = null;

        if (!_selectedRunId.HasValue && evt.CheckRunId.HasValue)
        {
            var runId = evt.CheckRunId.Value;
            _ = InvokeAsync(() => SelectRunAndRefreshAsync(runId));
        }
        else
        {
            _ = InvokeAsync(StateHasChanged);
        }
    }

    private void HandleWatchUpdated(WatchUpdatedEvent evt)
    {
        if (_disposed || evt.WatchId != Id)
        {
            return;
        }

        if (string.Equals(evt.Reason, "deleted", StringComparison.OrdinalIgnoreCase))
        {
            MarkDeleted();
            _ = InvokeAsync(StateHasChanged);
            return;
        }

        if (_watch is null)
        {
            return;
        }

        _watch = WatchUpdatesClient.Apply(_watch, evt);
        _ = InvokeAsync(StateHasChanged);

        // WatchSummaryDto omits detail-only config (threshold, CSS selector), so refresh detail on edits
        if (string.Equals(evt.Reason, "updated", StringComparison.OrdinalIgnoreCase))
        {
            _ = InvokeAsync(RefreshWatchDetailsAsync);
        }
    }

    private async Task SelectRunAndRefreshAsync(Guid runId)
    {
        StateHasChanged();
        await SelectRunAsync(runId);
        if (!_disposed)
        {
            StateHasChanged();
        }
    }

    private void MarkDeleted()
    {
        _deleted = true;
        _watch = null;
        _menuOpen = false;
    }

    private async Task RefreshWatchDetailsAsync()
    {
        if (_disposed || _deleted)
        {
            return;
        }

        var watchId = Id;
        try
        {
            var latest = await ApiClient.GetWatchAsync(watchId);
            if (!_disposed && !_deleted && Id == watchId)
            {
                _watch = latest;
                StateHasChanged();
            }
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            if (!_disposed && Id == watchId)
            {
                MarkDeleted();
                StateHasChanged();
            }
        }
        catch
        {
            // keep the merged SignalR summary state if the background detail refresh fails
        }
    }

    private Task HandleReconnectedAsync() => InvokeAsync(ResyncAfterReconnectAsync);

    private async Task ResyncAfterReconnectAsync()
    {
        if (_disposed || _deleted || _notFound || _loading)
        {
            return;
        }

        var watchId = Id;
        try
        {
            var latestWatch = await ApiClient.GetWatchAsync(watchId);
            var targetCount = Math.Max(PageSize, _runs.Count);
            var batch = await ApiClient.GetWatchRunsAsync(watchId, limit: targetCount + 1, offset: 0);

            if (_disposed || _deleted || Id != watchId)
            {
                return;
            }

            _watch = latestWatch;
            _loadError = null;
            _runs.Clear();
            _hasMoreRuns = batch.Count > targetCount;
            _runs.AddRange(batch.Take(targetCount));
            _runsLoadError = null;

            if (!_selectedRunId.HasValue && _runs.Count > 0)
            {
                await SelectRunAndRefreshAsync(_runs[0].Id);
            }
            else
            {
                StateHasChanged();
            }
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            if (!_disposed && Id == watchId)
            {
                MarkDeleted();
                StateHasChanged();
            }
        }
        catch
        {
            // keep existing UI state if reconnect resync encounters a transient error
        }
    }

    private void HandleRelativeTimeTick()
    {
        if (_disposed)
        {
            return;
        }

        _ = InvokeAsync(StateHasChanged);
    }

    public void Dispose()
    {
        _disposed = true;
        _relativeTimeTimer?.Dispose();
        _relativeTimeTimer = null;

        UpdatesClient.CheckStarted -= HandleCheckStarted;
        UpdatesClient.CheckCompleted -= HandleCheckCompleted;
        UpdatesClient.CheckFailed -= HandleCheckFailed;
        UpdatesClient.WatchUpdated -= HandleWatchUpdated;
        UpdatesClient.RemoveReconnectHandler(HandleReconnectedAsync);
    }
}
