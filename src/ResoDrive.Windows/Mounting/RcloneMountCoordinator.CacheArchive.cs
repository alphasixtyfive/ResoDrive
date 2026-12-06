using System.Collections.Concurrent;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows;

public sealed partial class RcloneMountCoordinator
{
    private static readonly TimeSpan CacheArchiveTimeout = TimeSpan.FromSeconds(4);
    private readonly ConcurrentDictionary<MountId, string> _latestCacheArchives = new();
    private readonly AccountDataGuard _cacheAccountData;

    public string? GetLatestCacheArchive(MountId id)
    {
        try
        {
            var directory = CacheArchiveDirectory(_paths, id.Value);
            if (!Directory.Exists(directory))
            {
                _latestCacheArchives.TryRemove(id, out _);
                return null;
            }
            ManagedDataPath.ValidateAncestors(directory);
            if (_latestCacheArchives.TryGetValue(id, out var latest) && HasSavedFiles(latest)) return latest;
            var existing = Directory.EnumerateDirectories(directory)
                .Where(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _) && HasSavedFiles(path))
                .MaxBy(Directory.GetCreationTimeUtc);
            if (existing is not null) return _latestCacheArchives[id] = existing;
            _latestCacheArchives.TryRemove(id, out _);
        }
        catch (Exception exception) when (Expected(exception)) { }
        return null;
    }

    private static bool HasSavedFiles(string path)
    {
        if (ManagedDataPath.Attributes(path) is not { } attributes ||
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return false;
        return HasContents(Path.Combine(path, "files")) || HasContents(Path.Combine(path, "metadata"));

        static bool HasContents(string folder) =>
            ManagedDataPath.Attributes(folder) is { } flags &&
            (flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory &&
            Directory.EnumerateFileSystemEntries(folder).Any();
    }

    public static string GetCacheArchiveDirectory(ApplicationPaths paths, Guid mountId)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var destination = CacheArchiveDirectory(paths, mountId);
        ManagedDataPath.ValidateAncestors(destination);
        return destination;
    }

    private static string CacheArchiveDirectory(ApplicationPaths paths, Guid mountId) =>
        Path.Combine(paths.Cache, "recovery", mountId.ToString("N"));

    public async Task<OperationResult> RecoverCacheAndMountAsync(MountId id, CancellationToken token = default)
    {
        var original = await RecoverOriginalCacheProcessAsync(id, token).ConfigureAwait(false);
        if (!original.Succeeded)
            return Result.Failure(original.Error!.Code, original.Error.Message, original.Error.IsTransient);
        if (original.Value == true) return Result.Success();
        // A legacy record is retired inside the launch transaction. The proof
        // may rely on scopes of other live drives and the current configuration.
        if (_recovery.Find(id) is { MetadataPath: not null })
        {
            if (await CanReplayChangedOfflineCacheAsync(id, token).ConfigureAwait(false))
                return await StartInternalAsync(id, StartIntent.UserRecovery, token).ConfigureAwait(false);
            var archive = await ArchiveOfflineCacheAsync(id, token).ConfigureAwait(false);
            if (!archive.Succeeded) return archive;
        }
        return await StartInternalAsync(id, StartIntent.UserRecovery, token).ConfigureAwait(false);
    }

    private async Task<bool> CanReplayChangedOfflineCacheAsync(MountId id, CancellationToken token)
    {
        var gate = OperationGate(id);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_definitions.TryGetValue(id, out var definition) ||
                _recovery.Find(id) is not { MetadataPath: not null } entry ||
                !MountRecoveryStore.MayReplay(entry, definition))
                return false;

            var configuration = await ReadMountConfigurationAsync(definition, token).ConfigureAwait(false);
            // Start rechecks the scope and physical cache before launching. The
            // explicit archive remains available when compatibility is unknown.
            return !MountRecoveryStore.MatchesRecordedConfiguration(entry, definition, configuration) &&
                MountRecoveryStore.CanReplayWithChanges(entry, definition, configuration);
        }
        catch (Exception exception) when (Expected(exception)) { return false; }
        finally { gate.Release(); }
    }

    public async Task<OperationResult> ArchiveOfflineCacheAsync(MountId id, CancellationToken token = default)
    {
        var operationGate = OperationGate(id);
        if (!await operationGate.WaitAsync(0, token).ConfigureAwait(false))
            return Result.Failure("mount.operation_in_progress", "Wait for this drive's current operation to finish.", true);
        try
        {
            if (!_definitions.TryGetValue(id, out var definition))
                return Result.Failure("mount.not_found", "The drive no longer exists.");
            if (_recovery.Find(id) is not { } entry)
                return Result.Success();
            // The directory walk is cancellable and holds only this drive's
            // operation gate. Other drives may launch while we inspect it.
            var plan = PlanCacheArchive(definition, entry, wholeCache: true, token, confirmed: true);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(CacheArchiveTimeout);
            using var lease = await _cacheAccountData.AcquireAsync(deadline.Token).ConfigureAwait(false);
            await _launchGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                if (entry.MetadataPath is null)
                {
                    await ValidateCacheArchiveOwnershipAsync(definition, entry, deadline.Token).ConfigureAwait(false);
                    if (!await RecoveryCacheIsCleanAsync(entry, deadline.Token).ConfigureAwait(false))
                        return Result.Failure("cache.archive_unknown", "ResoDrive could not identify this drive's earlier cache. Choose Recover and mount to check whether the drive can reconnect safely.", true);
                    await _recovery.RemoveAsync(id, deadline.Token).ConfigureAwait(false);
                }
                else
                {
                    await ArchivePlanAsync(definition, plan!, deadline.Token).ConfigureAwait(false);
                }
                _restartAttempts.TryRemove(id, out _);
                _pausedRecovery.TryRemove(id, out _);
                RetireConnectionWait(id);
                ClearRecoverySnapshot(id);
                return Result.Success();
            }
            finally { _launchGate.Release(); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Result.Failure("cache.archive_timeout", "The cache could not be checked in time. Try again when this drive is idle.", true);
        }
        catch (Exception exception) when (Expected(exception))
        {
            return Result.Failure("cache.archive_failed", RcloneErrorMessage.Clean(exception.Message,
                "The cache could not be set aside. Check that the drive is disconnected and try again."), true);
        }
        finally { operationGate.Release(); }
    }

    private CacheArchivePlan? PlanCacheArchive(MountDefinition definition, MountRecoveryEntry entry,
        bool wholeCache, CancellationToken token, bool confirmed = false)
    {
        if (entry.MetadataPath is not { } metadataPath) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!wholeCache) deadline.CancelAfter(CacheArchiveTimeout);
        var issues = new List<CacheMetadataException>();
        try
        {
            var (metadata, data) = GetArchiveSourcePaths(entry, metadataPath);
            var destination = CreateCacheArchivePath(definition.Id);
            var moves = new List<CacheMove>();
            if (wholeCache)
            {
                var current = _recordedCacheInspection.WatchRecoveryScope(entry)
                    ?? throw new IOException("ResoDrive could not monitor this cache safely.");
                if (!confirmed && HasVerifiedDirtyMetadata(metadata, deadline.Token)) return null;
                AddCacheMove(moves, data, Path.Combine(destination, "files"), directory: true, deadline.Token);
                AddCacheMove(moves, metadata, Path.Combine(destination, "metadata"), directory: true, deadline.Token);
                EnsureArchiveIsCurrent(current);
                return new(entry, destination, moves, WholeCache: true, IsCurrent: current);
            }

            if (!Directory.Exists(metadata)) return null;
            DirtyCacheReader.Read(metadata, _paths.Cache, deadline.Token, issues.Add);
            foreach (var issue in issues)
            {
                var metadataFile = DirtyCacheReader.ValidatePath(issue.MetadataFile, _paths.Cache);
                var relative = Path.GetRelativePath(metadata, metadataFile);
                AddCacheMove(moves, Path.Combine(data, relative), Path.Combine(destination, "files", relative), directory: false, deadline.Token);
                AddCacheMove(moves, metadataFile, Path.Combine(destination, "metadata", relative), directory: false, deadline.Token);
            }
            return moves.Count == 0 ? null : new(entry, destination, moves, WholeCache: false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (!wholeCache && issues.Count == 0) return null;
            throw new IOException("The cache could not be checked in time. Open drive details for recovery options.");
        }
        catch (Exception exception) when (!wholeCache && issues.Count == 0 && Expected(exception))
        {
            return null;
        }
    }

    private bool HasVerifiedDirtyMetadata(string metadata, CancellationToken token) =>
        Directory.Exists(metadata) && DirtyCacheReader.Read(metadata, _paths.Cache, token, IgnoreMalformed, stopAtFirstDirty: true).Files.Count != 0;

    // Malformed entries cannot confirm an upload. Only known dirty entries
    // require explicit permission before setting aside an incompatible cache.
    private static void IgnoreMalformed(CacheMetadataException _) { }

    private (string Metadata, string Data) GetArchiveSourcePaths(MountRecoveryEntry entry, string metadataPath)
    {
        var (metadata, data) = GetRecordedRecoveryCachePaths(metadataPath, _paths.Cache);
        var separator = entry.Source.IndexOf(':');
        if (separator <= 0) throw new IOException("ResoDrive could not identify the cached drive safely.");
        var remote = entry.Source[..separator];
        var subfolder = RemotePathUtility.Normalize(entry.Source[(separator + 1)..]).Trim('/');
        var relative = Path.GetRelativePath(Path.Combine(_paths.Cache, "vfsMeta"), metadata)
            .Replace(Path.DirectorySeparatorChar, '/');
        // Compare the journal's source with the recorded physical cache scope.
        // Unusual engine path encodings must be handled with the original mount.
        var expected = entry.StorageScope?.CachePath ?? (subfolder.Length == 0 ? remote : $"{remote}/{subfolder}");
        if (!relative.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("ResoDrive could not verify which drive owns this cache folder. Reconnect the original drive configuration.");
        return (metadata, data);
    }

    private async Task ArchivePlanAsync(MountDefinition definition, CacheArchivePlan plan, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CacheArchiveTimeout);
        try
        {
            await ValidateCacheArchiveOwnershipAsync(definition, plan.Entry, deadline.Token).ConfigureAwait(false);
            await ArchiveCacheMovesAsync(definition.Id, plan.Entry, plan.Destination, plan.Moves,
                () => plan.WholeCache ? _recovery.RemoveAsync(definition.Id, CancellationToken.None) : Task.CompletedTask,
                plan.IsCurrent, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("The cache could not be set aside in time. Retry the drive when the cache is idle.");
        }
    }

    private static void EnsureArchiveIsCurrent(Func<bool>? isCurrent)
    {
        if (isCurrent?.Invoke() == false)
            throw new IOException("Cached files changed during recovery. Close files using this drive and try again.");
    }

    // The caller holds this drive's operation gate and the launch gate. A stopped
    // row alone cannot authorize moving files if a related process can still use them.
    private async Task ValidateCacheArchiveOwnershipAsync(MountDefinition definition, MountRecoveryEntry entry,
        CancellationToken token)
    {
        var separator = entry.Source.IndexOf(':');
        if (separator <= 0) throw new IOException("ResoDrive could not identify the cached drive safely.");
        var historical = definition with { RemoteName = entry.Source[..separator], RemotePath = entry.Source[(separator + 1)..] };
        if (_sessions.ContainsKey(definition.Id) || HasUnverifiedMountConflict(historical, entry.StorageScope) ||
            _sessions.Values.Any(session => LiveCacheMayOverlap(session.Definition.Id, Source(session.Definition), historical, entry)))
            throw new IOException("A drive is still using this cache. Disconnect it and try again.");
        var owned = await _ownership.LoadAsync(token).ConfigureAwait(false);
        if (owned.Any(item => (item.MountId == definition.Id.Value ||
                LiveCacheMayOverlap(new MountId(item.MountId), item.Source, historical, entry)) &&
                !MountOwnershipStore.IsDefinitelyGone(item)))
            throw new IOException("ResoDrive could not confirm that all processes using this cache have stopped.");
        if (_recovery.GetEntries().Any(other => other.MountId != entry.MountId &&
                (CacheSourceMayOverlap(other.Source, historical) ||
                    entry.StorageScope?.CacheOverlaps(other.StorageScope) == true ||
                    CachePathsMayOverlap(entry.MetadataPath, other.MetadataPath))))
            throw new IOException("This cache overlaps another drive's recovery files. Keep both caches and reconnect the original drives.");
    }

    private bool LiveCacheMayOverlap(MountId id, string source, MountDefinition historical, MountRecoveryEntry entry)
    {
        if (CacheSourceMayOverlap(source, historical) || OwnedStorageMayOverlap(id, source, entry.StorageScope)) return true;
        if (_recovery.Find(id)?.MetadataPath is { } metadata)
            return entry.MetadataPath is null || CachePathsMayOverlap(entry.MetadataPath, metadata);
        if (entry.StorageScope is not null && _recovery.Find(id)?.StorageScope is not null) return false;
        // A fresh WebDAV/SFTP session with a directly parsed configuration has
        // a known remote namespace. An adopted or alias process without a
        // recorded physical cache scope cannot prove disjointness this way.
        return !_sessions.ContainsKey(id) || !_connectionEndpoints.ContainsKey(id);
    }

    private bool CachePathsMayOverlap(string? first, string? second)
    {
        if (first is null || second is null) return false;
        var left = DirtyCacheReader.ValidatePath(first, _paths.Cache);
        var right = DirtyCacheReader.ValidatePath(second, _paths.Cache);
        return CacheEntryRecovery.Within(left, right) || CacheEntryRecovery.Within(right, left);
    }

    private string CreateCacheArchivePath(MountId id) =>
        Path.Combine(GetCacheArchiveDirectory(_paths, id.Value), Guid.NewGuid().ToString("N"));

    private static void AddCacheMove(List<CacheMove> moves, string source, string destination, bool directory,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ManagedDataPath.Attributes(source) is not { } attributes) return;
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("Cache recovery requires ordinary files and folders.");
        if (directory)
        {
            if (!Directory.EnumerateFileSystemEntries(source).Any()) return;
            ManagedDataPath.ValidateTree(source, token);
            moves.Add(new(source, destination, IsDirectory: true));
        }
        else
        {
            var file = new FileInfo(source);
            moves.Add(new(source, destination, IsDirectory: false, file.Length, file.LastWriteTimeUtc));
        }
    }

    private async Task ArchiveCacheMovesAsync(MountId id, MountRecoveryEntry entry, string destination,
        List<CacheMove> moves, Func<Task> commit, Func<bool>? isCurrent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (moves.Count == 0)
        {
            EnsureArchiveIsCurrent(isCurrent);
            await commit().ConfigureAwait(false);
            return;
        }
        ManagedDataPath.ValidateAncestors(destination);
        Directory.CreateDirectory(destination);
        await CacheRecoveryManifest.WriteAsync(Path.Combine(destination, "manifest.json"), new
        {
            drive = entry.DisplayName, source = entry.Source, createdUtc = DateTimeOffset.UtcNow, wholeCache = isCurrent is not null
        }, token).ConfigureAwait(false);
        var applied = new Stack<CacheMove>();
        try
        {
            EnsureArchiveIsCurrent(isCurrent);
            foreach (var move in moves)
            {
                token.ThrowIfCancellationRequested();
                ManagedDataPath.ValidateAncestors(Path.GetDirectoryName(move.Destination)!);
                Directory.CreateDirectory(Path.GetDirectoryName(move.Destination)!);
                move.Apply();
                applied.Push(move);
            }
            await commit().ConfigureAwait(false);
            _latestCacheArchives[id] = destination;
        }
        catch (Exception exception) when (Expected(exception) || exception is OperationCanceledException)
        {
            List<Exception> rollbackFailures = [];
            foreach (var move in applied)
            {
                try { move.Restore(); }
                catch (Exception rollback) when (Expected(rollback)) { rollbackFailures.Add(rollback); }
            }
            if (rollbackFailures.Count == 0) throw;
            _latestCacheArchives[id] = destination;
            rollbackFailures.Add(exception);
            throw new IOException("Recovery stopped partway through. Some files were saved in the cache archive. Open drive details to review them.",
                new AggregateException(rollbackFailures));
        }
    }

    private readonly record struct CacheMove(string Source, string Destination, bool IsDirectory,
        long Length = 0, DateTime LastWriteTimeUtc = default)
    {
        internal void Apply()
        {
            if (!IsDirectory)
            {
                var file = new FileInfo(Source);
                if (!file.Exists || file.Length != Length || file.LastWriteTimeUtc != LastWriteTimeUtc)
                    throw new IOException("A cached file changed during recovery.");
            }
            Move(Source, Destination);
        }
        internal void Restore() => Move(Destination, Source);

        private void Move(string source, string destination)
        {
            ManagedDataPath.ValidateAncestors(Path.GetDirectoryName(source)!);
            ManagedDataPath.ValidateAncestors(Path.GetDirectoryName(destination)!);
            if (ManagedDataPath.Attributes(source) is not { } attributes ||
                attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != IsDirectory)
                throw new IOException("A cache path changed during recovery.");
            if (IsDirectory) Directory.Move(source, destination);
            else File.Move(source, destination);
        }
    }

    private sealed record CacheArchivePlan(MountRecoveryEntry Entry, string Destination, List<CacheMove> Moves,
        bool WholeCache, Func<bool>? IsCurrent = null);
}
