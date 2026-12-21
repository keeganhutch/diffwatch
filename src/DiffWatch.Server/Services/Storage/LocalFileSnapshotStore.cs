using DiffWatch.Server.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DiffWatch.Server.Services.Storage;

// tracks files written inside one write-before-commit scope so failures clean up only new files
public interface ISnapshotTransaction
{
    Task<string> SaveSnapshotAsync(
        Guid watchId,
        Guid runId,
        ReadOnlyMemory<byte> pngBytes,
        CancellationToken cancellationToken = default);

    Task<string> SaveDiffOverlayAsync(
        Guid watchId,
        Guid runId,
        ReadOnlyMemory<byte> pngBytes,
        CancellationToken cancellationToken = default);
}

public interface ISnapshotStore
{
    string GetSnapshotRelativePath(Guid watchId, Guid runId);
    string GetDiffOverlayRelativePath(Guid watchId, Guid runId);

    Task<T> ExecuteWithSnapshotSafetyAsync<T>(
        Func<ISnapshotTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default);

    Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default);
    bool Exists(string relativePath);
    Task DeleteIfExistsAsync(string relativePath, CancellationToken cancellationToken = default);
}

public sealed class LocalFileSnapshotStore : ISnapshotStore
{
    private readonly string _rootPath;
    private readonly string _rootWithSeparator;
    private readonly ILogger<LocalFileSnapshotStore> _logger;

    public LocalFileSnapshotStore(
        IOptions<RuntimeOptions> runtimeOptions,
        ILogger<LocalFileSnapshotStore> logger)
    {
        ArgumentNullException.ThrowIfNull(runtimeOptions);
        ArgumentNullException.ThrowIfNull(logger);

        var configuredPath = runtimeOptions.Value.SnapshotStoragePath;
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            throw new ArgumentException("SnapshotStoragePath must not be empty.", nameof(runtimeOptions));
        }

        _rootPath = Path.GetFullPath(configuredPath);
        _rootWithSeparator = _rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootPath
            : _rootPath + Path.DirectorySeparatorChar;
        _logger = logger;
    }

    public string GetSnapshotRelativePath(Guid watchId, Guid runId)
    {
        ValidateIds(watchId, runId);
        return $"{watchId:D}/{runId:D}.png";
    }

    public string GetDiffOverlayRelativePath(Guid watchId, Guid runId)
    {
        ValidateIds(watchId, runId);
        return $"{watchId:D}/{runId:D}.diff.png";
    }

    // writes PNGs before the DB commit runs; deletes only newly created files if the action throws
    public async Task<T> ExecuteWithSnapshotSafetyAsync<T>(
        Func<ISnapshotTransaction, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        var transaction = new SnapshotTransaction(this);
        try
        {
            return await action(transaction, cancellationToken);
        }
        catch
        {
            foreach (var fullPath in transaction.NewlyWrittenFiles)
            {
                TryDeleteFile(fullPath, _logger, "staged snapshot");
            }

            throw;
        }
    }

    public Task<Stream?> OpenReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = ResolveSafeFullPath(relativePath);
        return Task.FromResult(TryOpenReadStream(fullPath));
    }

    public bool Exists(string relativePath)
    {
        var fullPath = ResolveSafeFullPath(relativePath);
        return File.Exists(fullPath);
    }

    public Task DeleteIfExistsAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = ResolveSafeFullPath(relativePath);
        TryDeleteFile(fullPath);
        return Task.CompletedTask;
    }

    // blocks rooted paths, traversal segments, backslashes, and anything escaping SnapshotStoragePath
    internal string ResolveSafeFullPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || relativePath.Contains('\0')
            || relativePath.Contains('\\')
            || relativePath.Contains(':')
            || Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException($"Invalid snapshot relative path '{relativePath}'.", nameof(relativePath));
        }

        var segments = relativePath.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new ArgumentException($"Invalid snapshot relative path '{relativePath}'.", nameof(relativePath));
            }
        }

        var combined = Path.Combine([_rootPath, .. segments]);
        var fullPath = Path.GetFullPath(combined);

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(_rootWithSeparator, comparison))
        {
            throw new ArgumentException($"Snapshot path '{relativePath}' escapes storage root.", nameof(relativePath));
        }

        return fullPath;
    }

    // writes to a temp file and moves it into place so readers never see a half-written PNG
    internal static async Task WriteAtomicAsync(
        string fullPath,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"Could not determine parent directory for '{fullPath}'.");
        Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await stream.WriteAsync(content, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    internal static Stream? TryOpenReadStream(string fullPath)
    {
        try
        {
            return new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static bool TryDeleteFile(string fullPath, ILogger? logger = null, string? context = null)
    {
        try
        {
            if (!File.Exists(fullPath))
            {
                return false;
            }

            File.Delete(fullPath);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (logger is not null)
        {
            logger.LogWarning(ex, "Failed to delete {Context} file '{FilePath}'.", context ?? "storage", fullPath);
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void ValidateIds(Guid watchId, Guid runId)
    {
        if (watchId == Guid.Empty)
        {
            throw new ArgumentException("Watch ID must not be empty.", nameof(watchId));
        }

        if (runId == Guid.Empty)
        {
            throw new ArgumentException("Run ID must not be empty.", nameof(runId));
        }
    }

    private sealed class SnapshotTransaction(LocalFileSnapshotStore store) : ISnapshotTransaction
    {
        public List<string> NewlyWrittenFiles { get; } = [];

        public Task<string> SaveSnapshotAsync(
            Guid watchId,
            Guid runId,
            ReadOnlyMemory<byte> pngBytes,
            CancellationToken cancellationToken = default) =>
            SaveFileAsync(store.GetSnapshotRelativePath(watchId, runId), pngBytes, cancellationToken);

        public Task<string> SaveDiffOverlayAsync(
            Guid watchId,
            Guid runId,
            ReadOnlyMemory<byte> pngBytes,
            CancellationToken cancellationToken = default) =>
            SaveFileAsync(store.GetDiffOverlayRelativePath(watchId, runId), pngBytes, cancellationToken);

        private async Task<string> SaveFileAsync(
            string relativePath,
            ReadOnlyMemory<byte> pngBytes,
            CancellationToken cancellationToken)
        {
            if (pngBytes.IsEmpty)
            {
                throw new ArgumentException("PNG content must not be empty.", nameof(pngBytes));
            }

            var fullPath = store.ResolveSafeFullPath(relativePath);
            var existedBefore = File.Exists(fullPath);

            await WriteAtomicAsync(fullPath, pngBytes, cancellationToken);

            // only track brand-new files so rollback never deletes an existing baseline
            if (!existedBefore)
            {
                NewlyWrittenFiles.Add(fullPath);
            }

            return relativePath;
        }
    }
}
