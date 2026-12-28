using System.Collections.Concurrent;
using DiffWatch.Server.Configuration;
using DiffWatch.Server.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DiffWatch.Server.Services.Workers;

// periodically claims due watches via SKIP LOCKED and dispatches them up to MaxConcurrentChecks
public sealed class CheckSchedulerWorker(
    IWorkerLeaseStore leaseStore,
    ICheckExecutionService checkExecutionService,
    IOptions<RuntimeOptions> runtimeOptions,
    TimeProvider timeProvider,
    ILogger<CheckSchedulerWorker> logger,
    TimeSpan? pollInterval = null,
    TimeSpan? leaseDuration = null,
    string? workerId = null) : BackgroundService
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromMinutes(4);

    private readonly TimeSpan _pollInterval = pollInterval ?? DefaultPollInterval;
    private readonly TimeSpan _leaseDuration = leaseDuration ?? DefaultLeaseDuration;
    private readonly string _workerId = string.IsNullOrWhiteSpace(workerId) ? $"scheduler-{Guid.NewGuid():N}" : workerId.Trim();
    private readonly SemaphoreSlim _slots = new(runtimeOptions.Value.MaxConcurrentChecks, runtimeOptions.Value.MaxConcurrentChecks);
    private readonly ConcurrentDictionary<Guid, Task> _inFlight = new();

    // claims and starts as many due watches as free concurrency slots allow
    public async Task<int> DispatchDueWatchesAsync(CancellationToken cancellationToken)
    {
        var dispatched = 0;

        while (!cancellationToken.IsCancellationRequested && _slots.Wait(0))
        {
            Guid? watchId;
            try
            {
                watchId = await leaseStore.ClaimNextDueWatchAsync(
                    _workerId, _leaseDuration, timeProvider.GetUtcNow(), cancellationToken);
            }
            catch
            {
                _slots.Release();
                throw;
            }

            if (!watchId.HasValue)
            {
                _slots.Release();
                break;
            }

            var executionKey = Guid.NewGuid();
            _inFlight[executionKey] = RunClaimedWatchAsync(watchId.Value, executionKey, cancellationToken);
            dispatched++;
        }

        return dispatched;
    }

    public Task WaitForInFlightChecksAsync() => Task.WhenAll(_inFlight.Values.ToArray());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("CheckSchedulerWorker {WorkerId} started (poll={PollMs}ms).", _workerId, (int)_pollInterval.TotalMilliseconds);

        try
        {
            await TryDispatchTickAsync(stoppingToken);

            using var timer = new PeriodicTimer(_pollInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await TryDispatchTickAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
        finally
        {
            await WaitForInFlightChecksAsync();
            logger.LogInformation("CheckSchedulerWorker {WorkerId} stopped.", _workerId);
        }
    }

    private async Task TryDispatchTickAsync(CancellationToken stoppingToken)
    {
        try
        {
            await DispatchDueWatchesAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // keep the scheduler loop alive across transient DB errors
            logger.LogError(ex, "CheckSchedulerWorker {WorkerId} failed during dispatch tick.", _workerId);
        }
    }

    private async Task RunClaimedWatchAsync(Guid watchId, Guid executionKey, CancellationToken cancellationToken)
    {
        try
        {
            await checkExecutionService.ExecuteCheckAsync(watchId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Check execution for watch {WatchId} cancelled due to shutdown.", watchId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled error while executing check for watch {WatchId}.", watchId);
        }
        finally
        {
            _inFlight.TryRemove(executionKey, out _);
            _slots.Release();
        }
    }

    public override void Dispose()
    {
        _slots.Dispose();
        base.Dispose();
    }
}
