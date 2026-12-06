using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows;

internal sealed record RecoveryCacheProof(bool Clean, Func<bool> IsCurrent);

/// <summary>Retains a host's interrupted offline scan until it can complete or the cache changes.</summary>
public sealed class OfflineCacheInspection(ApplicationPaths paths) : IDisposable
{
    private static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(2);
    private readonly CacheInspection<long, (bool Clean, bool Empty)> _inspection = new();
    private readonly ConcurrentDictionary<Guid, RecoveryInspection> _recoveryInspections = new();
    private readonly object _gate = new();
    private FileSystemWatcher? _cacheWatcher;
    private FileSystemWatcher? _parentWatcher;
    private long _generation;
    private long _epoch;
    private bool _disposed;

    public async Task<OperationResult> CheckAsync(CancellationToken token)
    {
        try
        {
            if (!await RcloneMountCoordinator.OfflineOwnersAreGoneAsync(paths, token).ConfigureAwait(false))
                return RcloneMountCoordinator.OfflineCacheUnverified();

            var generation = EnsureWatching();
            if (generation is not long observed)
            {
                // An absent cache has nothing long-running to retain. If it
                // exists but cannot be watched, never reuse a prior result.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(ReplyWait);
                return await RcloneMountCoordinator.CheckOfflineRecoveryAsync(paths, deadline.Token).ConfigureAwait(false);
            }

            var scan = _inspection.GetOrStart(observed, cancellation => RcloneMountCoordinator.ReadOfflineCache(paths, cancellation));
            if (scan is null) return Checking();
            try
            {
                var completed = await scan.WaitAsync(ReplyWait, token).ConfigureAwait(false);
                var result = await RcloneMountCoordinator.ConfirmOfflineCacheAsync(paths, completed.Value, token).ConfigureAwait(false);
                lock (_gate)
                    return _cacheWatcher is not null && observed == _generation && completed.IsFresh ? result : Checking();
            }
            finally { _inspection.ReleaseFailure(scan); }
        }
        catch (TimeoutException) { return Checking(); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Checking(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or Win32Exception)
        { return RcloneMountCoordinator.OfflineCacheUnverified(); }
    }

    internal static OperationResult Checking() => Result.Failure("mount.cache_checking",
        "ResoDrive is still checking cached uploads. Try again once the check has finished.", true);

    internal async Task<RecoveryCacheProof?> CheckRecoveryAsync(MountRecoveryEntry entry, CancellationToken token)
    {
        try
        {
            if (EnsureWatching() is null)
            {
                if (Directory.Exists(paths.Cache)) return new(false, static () => true);
                var absence = RcloneMountCoordinator.RecoveryCacheIsClean(entry, paths.Cache, token);
                return new(absence, () => ManagedDataPath.Attributes(paths.Cache) is null);
            }

            var scope = entry.MetadataPath is { } path ? RcloneMountCoordinator.GetRecordedRecoveryCachePaths(path, paths.Cache)
                : ((string? Metadata, string? Data))(null, null);
            RecoveryInspection inspection;
            (long Epoch, long Generation) observation;
            Task<CacheInspectionResult<bool>>? scan;
            lock (_gate)
            {
                if (_cacheWatcher is null) return null;
                inspection = _recoveryInspections.GetOrAdd(entry.MountId, _ => new(scope.Metadata, scope.Data));
                if (inspection.MetadataPath != scope.Metadata)
                {
                    inspection.Scan.Dispose();
                    _recoveryInspections[entry.MountId] = inspection = new(scope.Metadata, scope.Data);
                }
                observation = (_epoch, inspection.Generation);
                scan = inspection.Scan.GetOrStart(observation,
                    cancellation => RcloneMountCoordinator.RecoveryCacheIsClean(entry, paths.Cache, cancellation));
            }
            if (scan is null) return null;
            try
            {
                var completed = await scan.WaitAsync(ReplyWait, token).ConfigureAwait(false);
                return IsCurrent() ? new(completed.Value, IsCurrent) : null;

                bool IsCurrent()
                {
                    lock (_gate)
                        return _cacheWatcher is not null && observation == (_epoch, inspection.Generation) && completed.IsFresh &&
                            ReferenceEquals(_recoveryInspections.GetValueOrDefault(entry.MountId), inspection);
                }
            }
            finally { inspection.Scan.ReleaseFailure(scan); }
        }
        catch (TimeoutException) { return null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or Win32Exception)
        { return new(false, static () => true); }
    }

    internal void Forget(MountId id)
    {
        lock (_gate)
        {
            if (_recoveryInspections.TryRemove(id.Value, out var inspection)) inspection.Scan.Dispose();
        }
    }

    private long? EnsureWatching()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cacheWatcher is not null && _parentWatcher is not null) return _generation;
            ManagedDataPath.ValidateAncestors(paths.Cache);
            if (!Directory.Exists(paths.Cache)) return null;
            try
            {
                _parentWatcher ??= Watch(paths.Root, Path.GetFileName(paths.Cache), includeChildren: false,
                    NotifyFilters.DirectoryName, (_, _) => WatchLost());
                _cacheWatcher ??= Watch(paths.Cache, "*", includeChildren: true,
                    NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    (_, change) => CacheChanged(change));
                _epoch++;
                return ++_generation;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
            { return null; }
        }
    }

    private void CacheChanged(FileSystemEventArgs change)
    {
        var oldPath = (change as RenamedEventArgs)?.OldFullPath;
        lock (_gate)
        {
            _generation++;
            foreach (var scope in _recoveryInspections.Values)
                if (RcloneMountCoordinator.CacheChangeAffectsMount(scope.MetadataPath, change.FullPath, oldPath) ||
                    RcloneMountCoordinator.CacheChangeAffectsMount(scope.DataPath, change.FullPath, oldPath)) scope.Generation++;
        }
    }

    private FileSystemWatcher Watch(string path, string filter, bool includeChildren, NotifyFilters notifications, FileSystemEventHandler changed)
    {
        var watcher = new FileSystemWatcher(path, filter)
        {
            IncludeSubdirectories = includeChildren,
            NotifyFilter = notifications,
            InternalBufferSize = 64 * 1024,
        };
        try
        {
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Changed += changed;
            watcher.Renamed += (sender, change) => changed(sender, change);
            watcher.Error += (_, _) => WatchLost();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private void WatchLost()
    {
        FileSystemWatcher? cache;
        FileSystemWatcher? parent;
        lock (_gate)
        {
            _generation++;
            _epoch++;
            cache = _cacheWatcher;
            parent = _parentWatcher;
            _cacheWatcher = null;
            _parentWatcher = null;
        }
        cache?.Dispose();
        parent?.Dispose();
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        WatchLost();
        _inspection.Dispose();
        foreach (var inspection in _recoveryInspections.Values) inspection.Scan.Dispose();
    }

    private sealed class RecoveryInspection(string? metadataPath, string? dataPath)
    {
        internal string? MetadataPath { get; } = metadataPath;
        internal string? DataPath { get; } = dataPath;
        internal CacheInspection<(long Epoch, long Generation), bool> Scan { get; } = new();
        internal long Generation { get; set; }
    }
}
