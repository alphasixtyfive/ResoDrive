using System.ComponentModel;

namespace ResoDrive.Windows;

internal sealed class MountCacheWatcher : IDisposable
{
    private const string MetadataDirectory = "vfsMeta";
    private readonly object _gate = new();
    private readonly string _cacheRoot;
    private readonly string _metadataRoot;
    private readonly Action<string?, string?> _invalidate;
    private FileSystemWatcher? _rootWatcher;
    private FileSystemWatcher? _metadataWatcher;
    private long _epoch;
    private bool _disposed;

    internal MountCacheWatcher(string cacheRoot, Action<string?, string?> invalidate)
    {
        _cacheRoot = cacheRoot;
        _metadataRoot = Path.Combine(cacheRoot, MetadataDirectory);
        _invalidate = invalidate;
        try
        {
            ManagedDataPath.ValidateAncestors(_metadataRoot);
            Directory.CreateDirectory(_metadataRoot);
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
        get { lock (_gate) return _rootWatcher is not null && _metadataWatcher is not null ? _epoch : null; }
    }

    internal bool EnsureWatching()
    {
        bool rearmed;
        lock (_gate)
        {
            if (_disposed) return false;
            // A non-recursive directory watcher detects replacement of vfsMeta
            // without subscribing to writes inside the sibling file data cache.
            _rootWatcher ??= TryWatch(_cacheRoot, NotifyFilters.DirectoryName, includeSubdirectories: false, RootChanged);
            rearmed = _rootWatcher is not null && _metadataWatcher is null;
            if (rearmed)
            {
                _metadataWatcher = TryWatch(_metadataRoot,
                    NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    includeSubdirectories: true, MetadataChanged);
                rearmed = _metadataWatcher is not null;
                if (rearmed) _epoch++;
            }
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
        if (IsMetadataDirectory(entry.Name) || entry is RenamedEventArgs rename && IsMetadataDirectory(rename.OldName))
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

    private void WatcherError(object sender, ErrorEventArgs entry) => ResetWatcher(sender, rootLost: true);

    private void ResetWatcher(object sender, bool rootLost)
    {
        FileSystemWatcher? root = null;
        FileSystemWatcher? metadata;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _rootWatcher) && !ReferenceEquals(sender, _metadataWatcher)) return;
            if (rootLost && ReferenceEquals(sender, _rootWatcher))
            {
                root = _rootWatcher;
                _rootWatcher = null;
            }
            metadata = _metadataWatcher;
            _metadataWatcher = null;
            _epoch++;
        }
        _invalidate(null, null);
        metadata?.Dispose();
        root?.Dispose();
    }

    public void Dispose()
    {
        FileSystemWatcher? root;
        FileSystemWatcher? metadata;
        lock (_gate)
        {
            _disposed = true;
            root = _rootWatcher;
            metadata = _metadataWatcher;
            _rootWatcher = null;
            _metadataWatcher = null;
        }
        metadata?.Dispose();
        root?.Dispose();
    }

    private static bool IsMetadataDirectory(string? name) =>
        string.Equals(name, MetadataDirectory, StringComparison.OrdinalIgnoreCase);

    private static bool WatchUnavailable(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException;
}
