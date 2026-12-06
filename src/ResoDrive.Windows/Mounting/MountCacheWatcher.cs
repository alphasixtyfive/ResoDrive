using System.ComponentModel;

namespace ResoDrive.Windows;

internal sealed class MountCacheWatcher : IDisposable
{
    private const string MetadataDirectory = "vfsMeta";
    private const string DataDirectory = "vfs";
    private readonly object _gate = new();
    private readonly string _cacheRoot;
    private readonly string _metadataRoot;
    private readonly string _dataRoot;
    private readonly Action<string?, string?> _invalidate;
    private FileSystemWatcher? _rootWatcher;
    private FileSystemWatcher? _metadataWatcher;
    private FileSystemWatcher? _dataWatcher;
    private long _epoch;
    private bool _disposed;

    internal MountCacheWatcher(string cacheRoot, Action<string?, string?> invalidate)
    {
        _cacheRoot = cacheRoot;
        _metadataRoot = Path.Combine(cacheRoot, MetadataDirectory);
        _dataRoot = Path.Combine(cacheRoot, DataDirectory);
        _invalidate = invalidate;
        try
        {
            ManagedDataPath.ValidateAncestors(_metadataRoot);
            Directory.CreateDirectory(_metadataRoot);
            ManagedDataPath.ValidateAncestors(_dataRoot);
            Directory.CreateDirectory(_dataRoot);
        }
        catch (Exception exception) when (WatchUnavailable(exception))
        {
            // The watcher and the next observation can retry after access is restored.
        }
        EnsureWatching();
    }

    internal bool IsWatching
    {
        get => ActiveEpoch is not null;
    }

    internal long? ActiveEpoch
    {
        get { lock (_gate) return _rootWatcher is not null && _metadataWatcher is not null && _dataWatcher is not null ? _epoch : null; }
    }

    internal bool EnsureWatching()
    {
        bool rearmed;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_rootWatcher is not null && _metadataWatcher is not null && _dataWatcher is not null) return true;
            const NotifyFilters names = NotifyFilters.DirectoryName | NotifyFilters.FileName;
            _rootWatcher ??= TryWatch(_cacheRoot, NotifyFilters.DirectoryName, includeSubdirectories: false, RootChanged);
            if (_rootWatcher is null) return false;
            _metadataWatcher ??= TryWatch(_metadataRoot, names | NotifyFilters.LastWrite | NotifyFilters.Size,
                includeSubdirectories: true, MetadataChanged);
            // Pairing is affected by creation, removal and rename, so payload
            // writes can stay out of the data watcher's event stream.
            _dataWatcher ??= TryWatch(_dataRoot, names, includeSubdirectories: true, DataChanged);
            rearmed = _metadataWatcher is not null && _dataWatcher is not null;
            if (rearmed) _epoch++;
        }
        if (rearmed) _invalidate(null, null);
        return IsWatching;
    }

    private FileSystemWatcher? TryWatch(string path, NotifyFilters filter, bool includeSubdirectories,
        FileSystemEventHandler changed)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            ManagedDataPath.ValidateAncestors(path);
            if (!Directory.Exists(path)) return null;
            watcher = new FileSystemWatcher(path)
            {
                NotifyFilter = filter,
                IncludeSubdirectories = includeSubdirectories,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Renamed += (sender, entry) => changed(sender, entry);
            watcher.Error += WatcherError;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception exception) when (WatchUnavailable(exception))
        {
            watcher?.Dispose();
            return null;
        }
    }

    private void RootChanged(object sender, FileSystemEventArgs entry)
    {
        if (IsCacheDirectory(entry.Name) || entry is RenamedEventArgs rename && IsCacheDirectory(rename.OldName))
            ResetWatcher(sender, rootLost: false);
    }

    private void MetadataChanged(object sender, FileSystemEventArgs entry)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _metadataWatcher)) return;
        }
        _invalidate(entry.FullPath, (entry as RenamedEventArgs)?.OldFullPath);
    }

    private void DataChanged(object sender, FileSystemEventArgs entry)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _dataWatcher)) return;
        }
        // Use the corresponding metadata path to invalidate only this scope.
        _invalidate(MetadataPath(entry.FullPath),
            entry is RenamedEventArgs rename ? MetadataPath(rename.OldFullPath) : null);
    }

    private string MetadataPath(string dataPath) => Path.Combine(_metadataRoot, Path.GetRelativePath(_dataRoot, dataPath));

    private void WatcherError(object sender, ErrorEventArgs entry) => ResetWatcher(sender, rootLost: true);

    private void ResetWatcher(object sender, bool rootLost)
    {
        FileSystemWatcher? root = null;
        FileSystemWatcher? metadata;
        FileSystemWatcher? data;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _rootWatcher) && !ReferenceEquals(sender, _metadataWatcher) &&
                !ReferenceEquals(sender, _dataWatcher)) return;
            if (rootLost && ReferenceEquals(sender, _rootWatcher))
            {
                root = _rootWatcher;
                _rootWatcher = null;
            }
            metadata = _metadataWatcher;
            _metadataWatcher = null;
            data = _dataWatcher;
            _dataWatcher = null;
            _epoch++;
        }
        _invalidate(null, null);
        metadata?.Dispose();
        data?.Dispose();
        root?.Dispose();
    }

    public void Dispose()
    {
        FileSystemWatcher? root;
        FileSystemWatcher? metadata;
        FileSystemWatcher? data;
        lock (_gate)
        {
            _disposed = true;
            root = _rootWatcher;
            metadata = _metadataWatcher;
            data = _dataWatcher;
            _rootWatcher = null;
            _metadataWatcher = null;
            _dataWatcher = null;
        }
        metadata?.Dispose();
        data?.Dispose();
        root?.Dispose();
    }

    private static bool IsCacheDirectory(string? name) =>
        string.Equals(name, MetadataDirectory, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, DataDirectory, StringComparison.OrdinalIgnoreCase);

    private static bool WatchUnavailable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException;
}
