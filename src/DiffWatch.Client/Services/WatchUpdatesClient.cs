using DiffWatch.Shared.DTOs;
using DiffWatch.Shared.Enums;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;

namespace DiffWatch.Client.Services;

public sealed class WatchUpdatesClient : IAsyncDisposable
{
    private readonly HubConnection _hubConnection;
    private readonly List<Func<Task>> _reconnectHandlers = [];
    private Task? _startTask;
    private bool _disposed;

    public WatchUpdatesClient(NavigationManager navigationManager)
    {
        _hubConnection = new HubConnectionBuilder()
            .WithUrl(navigationManager.ToAbsoluteUri(WatchUpdateEventNames.HubPath))
            .WithAutomaticReconnect(new InfiniteReconnectPolicy())
            .Build();

        _hubConnection.On<CheckStartedEvent>(
            WatchUpdateEventNames.CheckStarted,
            payload => CheckStarted?.Invoke(payload));

        _hubConnection.On<CheckCompletedEvent>(
            WatchUpdateEventNames.CheckCompleted,
            payload => CheckCompleted?.Invoke(payload));

        _hubConnection.On<CheckFailedEvent>(
            WatchUpdateEventNames.CheckFailed,
            payload => CheckFailed?.Invoke(payload));

        _hubConnection.On<WatchUpdatedEvent>(
            WatchUpdateEventNames.WatchUpdated,
            payload => WatchUpdated?.Invoke(payload));

        _hubConnection.Reconnecting += _ =>
        {
            ConnectionStateChanged?.Invoke(HubConnectionState.Reconnecting);
            return Task.CompletedTask;
        };

        _hubConnection.Reconnected += async _ =>
        {
            ConnectionStateChanged?.Invoke(HubConnectionState.Connected);
            await NotifyReconnectedAsync();
        };

        _hubConnection.Closed += _ =>
        {
            ConnectionStateChanged?.Invoke(HubConnectionState.Disconnected);
            return Task.CompletedTask;
        };
    }

    public HubConnectionState ConnectionState => _hubConnection.State;

    public event Action<HubConnectionState>? ConnectionStateChanged;
    public event Action<CheckStartedEvent>? CheckStarted;
    public event Action<CheckCompletedEvent>? CheckCompleted;
    public event Action<CheckFailedEvent>? CheckFailed;
    public event Action<WatchUpdatedEvent>? WatchUpdated;

    public void AddReconnectHandler(Func<Task> handler)
    {
        _reconnectHandlers.Add(handler);
    }

    public void RemoveReconnectHandler(Func<Task> handler)
    {
        _reconnectHandlers.Remove(handler);
    }

    public Task EnsureStartedAsync(CancellationToken ct = default)
    {
        if (_disposed || _hubConnection.State != HubConnectionState.Disconnected)
        {
            return Task.CompletedTask;
        }

        // Blazor WASM is single-threaded, so reusing one in-flight task prevents duplicate StartAsync calls
        if (_startTask is not null)
        {
            return _startTask;
        }

        _startTask = StartCoreAsync(ct);
        return _startTask;
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        try
        {
            ConnectionStateChanged?.Invoke(HubConnectionState.Connecting);
            await _hubConnection.StartAsync(ct);
            ConnectionStateChanged?.Invoke(_hubConnection.State);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            ConnectionStateChanged?.Invoke(HubConnectionState.Disconnected);
        }
        finally
        {
            _startTask = null;
        }
    }

    private async Task NotifyReconnectedAsync()
    {
        foreach (var handler in _reconnectHandlers.ToList())
        {
            try
            {
                await handler();
            }
            catch
            {
                // keep invoking remaining reconnect resync handlers
            }
        }
    }

    public static void Apply(List<WatchSummaryDto> watches, CheckStartedEvent evt)
    {
        var index = watches.FindIndex(w => w.Id == evt.WatchId);
        if (index >= 0)
        {
            watches[index] = watches[index] with { IsRunning = true };
        }
    }

    public static void Apply(List<WatchSummaryDto> watches, CheckCompletedEvent evt)
    {
        var index = watches.FindIndex(w => w.Id == evt.WatchId);
        if (index < 0)
        {
            return;
        }

        var current = watches[index];
        var advancesBaseline = AdvancesBaseline(evt.Status);

        watches[index] = current with
        {
            IsRunning = false,
            LatestRunId = evt.CheckRunId,
            LatestRunStatus = evt.Status,
            LatestPixelDiffPercent = evt.PixelDiffPercent,
            LatestRunAt = evt.CreatedAt,
            LatestAiSummary = evt.AiSummary,
            LatestErrorMessage = null,
            ConsecutiveFailures = 0,
            BaselineRunId = advancesBaseline ? evt.CheckRunId : current.BaselineRunId
        };
    }

    public static void Apply(List<WatchSummaryDto> watches, CheckFailedEvent evt)
    {
        var index = watches.FindIndex(w => w.Id == evt.WatchId);
        if (index < 0)
        {
            return;
        }

        var current = watches[index];
        watches[index] = current with
        {
            IsRunning = false,
            LatestRunId = evt.CheckRunId ?? current.LatestRunId,
            LatestRunStatus = CheckRunStatus.Failed,
            LatestRunAt = evt.OccurredAt,
            LatestErrorMessage = evt.ErrorMessage,
            ConsecutiveFailures = evt.ConsecutiveFailures,
            Enabled = evt.AutoPaused ? false : current.Enabled,
            IsAutoPaused = evt.AutoPaused || current.IsAutoPaused
        };
    }

    public static void Apply(List<WatchSummaryDto> watches, WatchUpdatedEvent evt)
    {
        var index = watches.FindIndex(w => w.Id == evt.WatchId);
        if (string.Equals(evt.Reason, "deleted", StringComparison.OrdinalIgnoreCase) || evt.Watch is null)
        {
            if (index >= 0)
            {
                watches.RemoveAt(index);
            }

            return;
        }

        if (index >= 0)
        {
            watches[index] = evt.Watch;
        }
        else
        {
            watches.Insert(0, evt.Watch);
        }
    }

    public static WatchDetailDto Apply(WatchDetailDto watch, CheckStartedEvent evt) =>
        evt.WatchId == watch.Id ? watch with { IsRunning = true } : watch;

    public static WatchDetailDto Apply(WatchDetailDto watch, List<CheckRunSummaryDto> runs, CheckCompletedEvent evt)
    {
        if (evt.WatchId != watch.Id)
        {
            return watch;
        }

        var summary = new CheckRunSummaryDto(
            Id: evt.CheckRunId,
            WatchId: evt.WatchId,
            Status: evt.Status,
            PixelDiffPercent: evt.PixelDiffPercent,
            SnapshotUrl: evt.SnapshotUrl,
            DiffImageUrl: evt.DiffImageUrl,
            AiSummary: evt.AiSummary,
            AiShouldAlert: evt.AiShouldAlert,
            ErrorMessage: null,
            DurationMs: evt.DurationMs,
            CreatedAt: evt.CreatedAt);

        UpsertRunAtTop(runs, summary);

        var advancesBaseline = AdvancesBaseline(evt.Status);
        return watch with
        {
            IsRunning = false,
            ConsecutiveFailures = 0,
            BaselineRunId = advancesBaseline ? evt.CheckRunId : watch.BaselineRunId,
            BaselineSnapshotUrl = advancesBaseline ? evt.SnapshotUrl : watch.BaselineSnapshotUrl
        };
    }

    public static WatchDetailDto Apply(WatchDetailDto watch, List<CheckRunSummaryDto> runs, CheckFailedEvent evt)
    {
        if (evt.WatchId != watch.Id)
        {
            return watch;
        }

        if (evt.CheckRunId.HasValue)
        {
            var summary = new CheckRunSummaryDto(
                Id: evt.CheckRunId.Value,
                WatchId: evt.WatchId,
                Status: CheckRunStatus.Failed,
                PixelDiffPercent: null,
                SnapshotUrl: null,
                DiffImageUrl: null,
                AiSummary: null,
                AiShouldAlert: null,
                ErrorMessage: evt.ErrorMessage,
                DurationMs: evt.DurationMs,
                CreatedAt: evt.OccurredAt);

            UpsertRunAtTop(runs, summary);
        }

        return watch with
        {
            IsRunning = false,
            ConsecutiveFailures = evt.ConsecutiveFailures,
            Enabled = evt.AutoPaused ? false : watch.Enabled,
            IsAutoPaused = evt.AutoPaused || watch.IsAutoPaused
        };
    }

    public static WatchDetailDto Apply(WatchDetailDto watch, WatchUpdatedEvent evt)
    {
        if (evt.WatchId != watch.Id || evt.Watch is null)
        {
            return watch;
        }

        return watch with
        {
            Name = evt.Watch.Name,
            Url = evt.Watch.Url,
            SelectorMode = evt.Watch.SelectorMode,
            Enabled = evt.Watch.Enabled,
            IntervalMinutes = evt.Watch.IntervalMinutes,
            NextRunAt = evt.Watch.NextRunAt,
            IsRunning = evt.Watch.IsRunning,
            ConsecutiveFailures = evt.Watch.ConsecutiveFailures,
            IsAutoPaused = evt.Watch.IsAutoPaused,
            BaselineRunId = evt.Watch.BaselineRunId,
            BaselineSnapshotUrl = evt.Watch.BaselineRunId.HasValue ? watch.BaselineSnapshotUrl : null
        };
    }

    private static bool AdvancesBaseline(CheckRunStatus status) =>
        status is CheckRunStatus.Baseline
            or CheckRunStatus.Changed
            or CheckRunStatus.ChangedFiltered;

    private static void UpsertRunAtTop(List<CheckRunSummaryDto> runs, CheckRunSummaryDto run)
    {
        var existingIndex = runs.FindIndex(r => r.Id == run.Id);
        if (existingIndex >= 0)
        {
            runs[existingIndex] = run;
        }
        else
        {
            runs.Insert(0, run);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _hubConnection.DisposeAsync();
    }

    // retries indefinitely with capped backoff so open tabs recover after container restarts
    private sealed class InfiniteReconnectPolicy : IRetryPolicy
    {
        private static readonly TimeSpan[] Delays =
        [
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(15)
        ];

        public TimeSpan? NextRetryDelay(RetryContext retryContext)
        {
            var index = (int)Math.Min(retryContext.PreviousRetryCount, Delays.Length - 1);
            return Delays[index];
        }
    }
}
