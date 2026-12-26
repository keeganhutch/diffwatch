using DiffWatch.Server.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DiffWatch.Server.Services.Storage;

// tracks files written before a DB commit; Dispose() deletes only newly created files unless Keep() is called
public interface ISnapshotWriteBatch : IDisposable
{
    Task<string> SaveSnapshotAsync(
        Guid watchId,
        Guid runId,
        byte[] pngBytes,
        CancellationToken cancellationToken = default);

    Task<string> SaveDiffOverlayAsync(
        Guid watchId,
        Guid runId,
        byte[] pngBytes,
        CancellationToken cancellationToken = default);

    void Keep();
}

public interface ISnapshotStore
{
    string GetSnapshotRelativePath(Guid watchId, Guid runId);
    string GetDiffOverlayRelativePath(Guid watchId, Guid runId);

    ISnapshotWriteBatch BeginWriteBatch();

    Stream? OpenRead(string relativePath);
    bool Exists(string relativePath);
    void DeleteIfExists(string relativePath);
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

    public ISnapshotWriteBatch BeginWriteBatch() => new SnapshotWriteBatch(this, _logger);

    public Stream? OpenRead(string relativePath)
    {
        var fullPath = ResolveSafeFullPath(relativePath);
        return TryOpenReadStream(fullPath);
    }

    public bool Exists(string relativePath)
    {
        var fullPath = ResolveSafeFullPath(relativePath);
        return File.Exists(fullPath);
    }

    public void DeleteIfExists(string relativePath)
    {
        var fullPath = ResolveSafeFullPath(relativePath);
        TryDeleteFile(fullPath);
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
        byte[] content,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"Could not determine parent directory for '{fullPath}'.");
        Directory.CreateDirectory(directory);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, content, cancellationToken);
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

    private sealed class SnapshotWriteBatch(
        LocalFileSnapshotStore store,
        ILogger logger) : ISnapshotWriteBatch
    {
        private readonly List<string> _newlyWrittenFiles = [];
        private bool _kept;

        public Task<string> SaveSnapshotAsync(
            Guid watchId,
            Guid runId,
            byte[] pngBytes,
            CancellationToken cancellationToken = default) =>
            SaveFileAsync(store.GetSnapshotRelativePath(watchId, runId), pngBytes, cancellationToken);

        public Task<string> SaveDiffOverlayAsync(
            Guid watchId,
            Guid runId,
            byte[] pngBytes,
            CancellationToken cancellationToken = default) =>
            SaveFileAsync(store.GetDiffOverlayRelativePath(watchId, runId), pngBytes, cancellationToken);

        public void Keep()
        {
            _kept = true;
        }

        public void Dispose()
        {
            if (_kept)
            {
                return;
            }

            foreach (var fullPath in _newlyWrittenFiles)
            {
                TryDeleteFile(fullPath, logger, "staged snapshot");
            }

            _newlyWrittenFiles.Clear();
        }

        private async Task<string> SaveFileAsync(
            string relativePath,
            byte[] pngBytes,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(pngBytes);
            if (pngBytes.Length == 0)
            {
                throw new ArgumentException("PNG content must not be empty.", nameof(pngBytes));
            }

            var fullPath = store.ResolveSafeFullPath(relativePath);
            var existedBefore = File.Exists(fullPath);

            await WriteAtomicAsync(fullPath, pngBytes, cancellationToken);

            // only track brand-new files so rollback never deletes an existing baseline
            if (!existedBefore)
            {
                _newlyWrittenFiles.Add(fullPath);
            }

            return relativePath;
        }
    }
}
