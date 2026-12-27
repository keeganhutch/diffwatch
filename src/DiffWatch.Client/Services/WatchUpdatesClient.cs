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
        var advancesBaseline = evt.Status is CheckRunStatus.Baseline
            or CheckRunStatus.Changed
            or CheckRunStatus.ChangedFiltered;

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
