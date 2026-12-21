using System.Collections.Concurrent;
using DiffWatch.Server.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DiffWatch.Server.Services.Storage;

public interface IPreviewCache
{
    Task<Guid> StoreAsync(
        ReadOnlyMemory<byte> pngBytes,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default);

    Task<Stream?> TryOpenReadAsync(Guid previewId, CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}

// stores short-lived setup preview PNGs on disk with TTL expiry and restart-safe pruning
public sealed class DiskPreviewCache : IPreviewCache
{
    private readonly string _previewDirectory;
    private readonly TimeSpan _defaultTtl;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DiskPreviewCache> _logger;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _expirations = new();

    public DiskPreviewCache(
        IOptions<RuntimeOptions> runtimeOptions,
        TimeProvider timeProvider,
        ILogger<DiskPreviewCache> logger)
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        var options = runtimeOptions.Value;
        _previewDirectory = Path.GetFullPath(options.EffectivePreviewStoragePath);
        _defaultTtl = TimeSpan.FromMinutes(options.PreviewTtlMinutes);
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<Guid> StoreAsync(
        ReadOnlyMemory<byte> pngBytes,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        if (pngBytes.IsEmpty)
        {
            throw new ArgumentException("Preview PNG content must not be empty.", nameof(pngBytes));
        }

        if (ttl.HasValue && ttl.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "TTL must be greater than zero.");
        }

        var previewId = Guid.NewGuid();
        var effectiveTtl = ttl ?? _defaultTtl;
        var fullPath = GetPreviewPath(previewId);

        await LocalFileSnapshotStore.WriteAtomicAsync(fullPath, pngBytes, cancellationToken);
        _expirations[previewId] = _timeProvider.GetUtcNow() + effectiveTtl;
        return previewId;
    }

    public Task<Stream?> TryOpenReadAsync(Guid previewId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (previewId == Guid.Empty)
        {
            return Task.FromResult<Stream?>(null);
        }

        var now = _timeProvider.GetUtcNow();
        var fullPath = GetPreviewPath(previewId);

        if (_expirations.TryGetValue(previewId, out var expiresAt))
        {
            if (expiresAt <= now)
            {
                _expirations.TryRemove(previewId, out _);
                LocalFileSnapshotStore.TryDeleteFile(fullPath, _logger, "expired preview");
                return Task.FromResult<Stream?>(null);
            }
        }
        else
        {
            if (!File.Exists(fullPath))
            {
                return Task.FromResult<Stream?>(null);
            }

            // fallback for files left on disk from before an app restart
            if (File.GetLastWriteTimeUtc(fullPath) + _defaultTtl <= now.UtcDateTime)
            {
                LocalFileSnapshotStore.TryDeleteFile(fullPath, _logger, "expired preview");
                return Task.FromResult<Stream?>(null);
            }
        }

        return Task.FromResult(LocalFileSnapshotStore.TryOpenReadStream(fullPath));
    }

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        var deleted = 0;

        foreach (var (previewId, expiresAt) in _expirations)
        {
            if (expiresAt <= now && _expirations.TryRemove(previewId, out _))
            {
                if (LocalFileSnapshotStore.TryDeleteFile(GetPreviewPath(previewId), _logger, "expired preview"))
                {
                    deleted++;
                }
            }
        }

        if (!Directory.Exists(_previewDirectory))
        {
            return Task.FromResult(deleted);
        }

        var cutoffUtc = now.UtcDateTime - _defaultTtl;

        // sweep untracked .png files (from prior restarts) and any leftover .tmp files
        foreach (var file in Directory.EnumerateFiles(_previewDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isPng = file.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            var isTmp = file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
            if (!isPng && !isTmp)
            {
                continue;
            }

            var fileName = Path.GetFileNameWithoutExtension(file);
            if (isPng
                && Guid.TryParseExact(fileName, "N", out var id)
                && _expirations.TryGetValue(id, out var trackedExpiry)
                && trackedExpiry > now)
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(file) <= cutoffUtc
                && LocalFileSnapshotStore.TryDeleteFile(file, _logger, "expired preview"))
            {
                deleted++;
            }
        }

        return Task.FromResult(deleted);
    }

    private string GetPreviewPath(Guid previewId) =>
        Path.Combine(_previewDirectory, $"{previewId:N}.png");
}

public static class StorageServiceCollectionExtensions
{
    public static IServiceCollection AddDiffWatchStorage(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ISnapshotStore, LocalFileSnapshotStore>();
        services.AddSingleton<IPreviewCache, DiskPreviewCache>();
        return services;
    }
}
