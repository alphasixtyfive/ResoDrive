using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows;

public sealed partial class RcloneMountCoordinator
{
    private const string EarlierDriveRecoveryStatus = "A surviving drive belongs to an earlier configuration. Restore that configuration and preserve its cache.";
    private const string UnverifiedDriveRecoveryStatus = "A previous drive session could not be verified. Open Log for details.";
    private const string CacheIdentityChangedStatus = "Pending cache belongs to an earlier drive configuration. Restore that configuration before reconnecting.";

    public static async Task<OperationResult> CheckOfflineRecoveryAsync(ApplicationPaths paths, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try
        {
            if (!await OfflineOwnersAreGoneAsync(paths, token).ConfigureAwait(false)) return OfflineCacheUnverified();
            var cache = await Task.Run(() => ReadOfflineCache(paths, token), token).ConfigureAwait(false);
            return await ConfirmOfflineCacheAsync(paths, cache, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            return Result.Failure("mount.upload_status_unknown", "Cached uploads could not be checked.", true);
        }
    }

    internal static OperationResult OfflineCacheUnverified() => Result.Failure("mount.upload_status_unknown",
        "Cached files may still need recovery. Restore the drive configuration before updating.", true);

    internal static (bool Clean, bool Empty) ReadOfflineCache(ApplicationPaths paths, CancellationToken token)
    {
        var metadata = Path.Combine(paths.Cache, "vfsMeta");
        var data = Path.Combine(paths.Cache, "vfs");
        ManagedDataPath.ValidateAncestors(metadata);
        ManagedDataPath.ValidateAncestors(data);
        var sawMetadata = false;
        if (ManagedDataPath.Attributes(metadata) is not null)
        {
            foreach (var (directory, attributes) in DirtyCacheReader.Entries(metadata))
            {
                token.ThrowIfCancellationRequested();
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return (false, false);
                var status = DirtyCacheReader.Read(directory, paths.Cache, token, stopAtFirstDirty: true);
                if (status.Files.Count != 0) return (false, false);
                sawMetadata |= status.SawMetadata;
            }
        }
        return (!HasUnverifiedCacheFiles(data, metadata, token), !sawMetadata);
    }

    internal static async Task<OperationResult> ConfirmOfflineCacheAsync(ApplicationPaths paths,
        (bool Clean, bool Empty) cache, CancellationToken token)
    {
        if (!cache.Clean || !await OfflineOwnersAreGoneAsync(paths, token).ConfigureAwait(false))
            return OfflineCacheUnverified();
        // An earlier full inspection covered every metadata and data file. Only
        // the recovery records and their scope safety need a second verification.
        using var recovery = new MountRecoveryStore(paths);
        foreach (var entry in recovery.GetEntries())
        {
            token.ThrowIfCancellationRequested();
            if (entry.MetadataPath is { } path) _ = GetRecordedRecoveryCachePaths(path, paths.Cache);
            else if (!cache.Empty) return OfflineCacheUnverified();
        }
        return Result.Success();
    }

    internal static async Task<bool> OfflineOwnersAreGoneAsync(ApplicationPaths paths, CancellationToken token)
    {
        using var ownership = new MountOwnershipStore(paths);
        var owned = await ownership.LoadAsync(token).ConfigureAwait(false);
        return owned.All(MountOwnershipStore.IsDefinitelyGone);
    }

    private IEnumerable<MountId> GetRecoveryMountIds() =>
        _unverifiedOwnedWork.Keys.Concat(_recovery.GetEntries().Select(entry => entry.MountId)).Distinct()
            .Select(id => new MountId(id));

    private enum RecoveryStatus { Clear, Checking, Blocking }

    private async Task<RecoveryStatus> InspectAndRetireCleanRecoveryAsync(CancellationToken token)
    {
        var ids = GetRecoveryMountIds().Where(id => !_sessions.ContainsKey(id) || _unverifiedOwnedWork.ContainsKey(id.Value));
        var pending = await Task.WhenAll(ids.Select(id => InspectRecoveryAsync(id, token))).ConfigureAwait(false);
        return pending.DefaultIfEmpty(RecoveryStatus.Clear).Max();
    }

    private async Task<RecoveryStatus> InspectRecoveryAsync(MountId id, CancellationToken token)
    {
        var gate = OperationGate(id);
        if (!await gate.WaitAsync(0, token).ConfigureAwait(false)) return RecoveryStatus.Blocking;
        try
        {
            if (_unverifiedOwnedWork.TryGetValue(id.Value, out var owner))
            {
                if (!MountOwnershipStore.IsDefinitelyGone(owner)) return RecoveryStatus.Blocking;
                await RetirePreviousProcessAsync(id.Value, token).ConfigureAwait(false);
                if (_recovery.Find(id) is null) ClearRecoverySnapshot(id);
            }
            if (_sessions.ContainsKey(id) || _recovery.Find(id) is not { } entry) return RecoveryStatus.Clear;
            var proof = await _recordedCacheInspection.CheckRecoveryAsync(entry, token).ConfigureAwait(false);
            if (proof is null || !proof.IsCurrent()) return RecoveryStatus.Checking;
            if (!proof.Clean) return RecoveryStatus.Blocking;
            await _recovery.RemoveAsync(id, token).ConfigureAwait(false);
            ClearRecoverySnapshot(id);
            return RecoveryStatus.Clear;
        }
        finally { gate.Release(); }
    }

    private async Task RecoverOwnedProcessesAsync(Dictionary<MountId, MountDefinition> definitions, CancellationToken cancellationToken)
    {
        foreach (var owned in await _ownership.LoadAsync(cancellationToken).ConfigureAwait(false))
        {
            var mountId = new MountId(owned.MountId);
            var operationGate = OperationGate(mountId);
            await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_sessions.ContainsKey(mountId)) continue;
                definitions.TryGetValue(mountId, out var definition);
                var settingsIssue = PreviousConfigurationIssue(owned, definition, _recovery.Find(mountId));
                if (definition is null || settingsIssue is not null)
                {
                    if (MountOwnershipStore.IsDefinitelyGone(owned))
                        await RetirePreviousProcessAsync(owned.MountId, cancellationToken).ConfigureAwait(false);
                    else
                    {
                        await _recovery.RecordOrphanAsync(owned, cancellationToken).ConfigureAwait(false);
                        _unverifiedOwnedWork[owned.MountId] = owned;
                        PublishPreviousProcessBlock(owned, new MountSnapshot { MountId = mountId, Lifecycle = MountLifecycle.Failed,
                            UploadStatusStale = true, UploadRecoveryRequired = true,
                            StatusText = EarlierDriveRecoveryStatus }, settingsIssue!);
                    }
                    continue;
                }
                var process = MountOwnershipStore.TryOpenVerified(owned, out var identityIssue);
                if (process is null)
                {
                    if (!MountOwnershipStore.IsDefinitelyGone(owned))
                    {
                        await _recovery.RecordOrphanAsync(owned, cancellationToken).ConfigureAwait(false);
                        _unverifiedOwnedWork[owned.MountId] = owned;
                        PublishPreviousProcessBlock(owned, Snapshot(definition, MountLifecycle.Failed, UnverifiedDriveRecoveryStatus) with
                            {
                                UploadRecoveryRequired = true,
                                UploadStatusStale = true,
                                CacheRecoverySuggested = definition.Enabled && _recovery.Find(mountId)?.MetadataPath is not null
                            }, identityIssue!);
                        continue;
                    }
                    // Migrate a pre-journal launch record after a crash as well, so a
                    // manually mounted Never drive can restore its dirty cache.
                    if (_recovery.Find(mountId) is null)
                        await _recovery.RecordAsync(definition, null, cancellationToken).ConfigureAwait(false);
                    await RetirePreviousProcessAsync(owned.MountId, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var (storedControl, _) = await _controls.ReadAsync(owned, cancellationToken).ConfigureAwait(false);
                var control = storedControl is null ? null : new RcloneControl(storedControl.Address, storedControl.User, storedControl.Password);
                var session = new Session(process, definition, control) { IsRecovered = true };
                _sessions[mountId] = session;
                _unverifiedOwnedWork.TryRemove(owned.MountId, out _);
                Publish(Snapshot(definition, MountLifecycle.Degraded, "Recovered drive. Checking readiness") with
                    { UploadRecoveryRequired = true, UploadStatusStale = true });
                TrackExitObserver(ObserveExitAsync(session));
            }
            finally { operationGate.Release(); }
        }
    }

    private string? PreviousConfigurationIssue(OwnedMount owned, MountDefinition? definition, MountRecoveryEntry? entry)
    {
        if (definition is null) return "The drive in the ownership record is missing from the current settings.";
        if (owned.Source != Source(definition)) return "The configured remote differs from the previous drive's remote.";
        if (!owned.Target.Equals(Target(definition.Target), StringComparison.OrdinalIgnoreCase))
            return "The configured mount target differs from the previous drive's target.";
        if (!MountOwnershipStore.IsSameExecutablePath(owned.ExecutablePath, _rclonePath))
            return "The configured rclone executable differs from the executable in the ownership record.";
        return entry is not null && !MountRecoveryStore.Matches(entry, definition)
            ? "The cache recovery record belongs to an earlier drive configuration." : null;
    }

    private void PublishPreviousProcessBlock(OwnedMount owned, MountSnapshot snapshot, string issue)
    {
        var log = !_snapshots.TryGetValue(snapshot.MountId, out var current) || current.PreviousProcessIssue != issue;
        Publish(snapshot with { PreviousProcessIssue = issue, FailureRequiresCacheRecovery = true });
        if (log)
            _diagnostics.Write("WARN", "mount.previous_process_blocked",
                $"mountId={owned.MountId:D} previousPid={owned.ProcessId} {issue}");
    }

    private async Task RetirePreviousProcessAsync(Guid mountId, CancellationToken token)
    {
        await _ownership.RemoveAsync(mountId, token).ConfigureAwait(false);
        _unverifiedOwnedWork.TryRemove(mountId, out _);
        _controls.Remove(mountId);
        _recordedCacheInspection.Forget(new MountId(mountId));
    }

    private async Task ResumePendingCacheRecoveryAsync(
        Action<MountId, Func<CancellationToken, Task<OperationResult>>>? queueRecovery, bool queueStartupCacheChecks, CancellationToken token)
    {
        foreach (var entry in _recovery.GetEntries())
        {
            var id = new MountId(entry.MountId);
            if (queueStartupCacheChecks && queueRecovery is not null)
            {
                if (!_sessions.ContainsKey(id) && !_unverifiedOwnedWork.ContainsKey(id.Value))
                {
                    queueRecovery(id, async cancellation =>
                    {
                        var startup = await InspectPendingRecoveryAsync(id, startCleanAutomaticMount: true,
                            waitForOperation: true, cancellation).ConfigureAwait(false);
                        return startup is { } intent
                            ? await StartInternalAsync(id, intent, cancellation).ConfigureAwait(false)
                            : Result.Success();
                    });
                }
                continue;
            }
            var reconnect = await InspectPendingRecoveryAsync(id, startCleanAutomaticMount: false,
                waitForOperation: queueRecovery is null, token).ConfigureAwait(false);
            if (reconnect is not { } start) continue;
            if (queueRecovery is null)
                await StartInternalAsync(id, start, token).ConfigureAwait(false);
            else
                queueRecovery(id, cancellation => StartInternalAsync(id, start, cancellation));
        }
    }

    private async Task<StartIntent?> InspectPendingRecoveryAsync(MountId id, bool startCleanAutomaticMount,
        bool waitForOperation, CancellationToken token)
    {
        var gate = OperationGate(id);
        if (waitForOperation) await gate.WaitAsync(token).ConfigureAwait(false);
        else if (!await gate.WaitAsync(0, token).ConfigureAwait(false)) return null;
        try
        {
            if (_sessions.ContainsKey(id) || _unverifiedOwnedWork.ContainsKey(id.Value)) return null;
            // Delayed reconnect and network retry already own this drive.
            if (_snapshots.TryGetValue(id, out var pending) && pending.Lifecycle is MountLifecycle.WaitingToRestart or MountLifecycle.WaitingForConnection)
                return null;
            var definition = _definitions.GetValueOrDefault(id);
            var automatic = startCleanAutomaticMount && definition?.IsAutomaticStartEligible(MountLifecycle.Stopped) == true;
            if (_recovery.Find(id) is not { } entry) return automatic ? StartIntent.Manual : null;
            if (await RecoveryCacheIsCleanAsync(entry, token).ConfigureAwait(false))
            {
                await _recovery.RemoveAsync(id, token).ConfigureAwait(false);
                ClearRecoverySnapshot(id);
                return automatic ? StartIntent.Manual : null;
            }
            if (_pausedRecovery.ContainsKey(id)) return null;
            if (definition is { Enabled: true } && MountRecoveryStore.MayReplay(entry, definition)) return StartIntent.CacheRecovery;
            Publish(new MountSnapshot
            {
                MountId = id, Lifecycle = MountLifecycle.Failed,
                UploadRecoveryRequired = true, UploadStatusStale = true,
                CacheRecoverySuggested = definition?.Enabled == true,
                FailureRequiresCacheRecovery = true,
                StatusText = PendingCacheStatus(entry)
            });
            return null;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> RecoveryCacheIsCleanAsync(MountRecoveryEntry entry, CancellationToken token) =>
        await _recordedCacheInspection.CheckRecoveryAsync(entry, token).ConfigureAwait(false) is { Clean: true } proof && proof.IsCurrent();

    internal static bool RecoveryCacheIsClean(MountRecoveryEntry entry, string cacheRoot, CancellationToken token)
    {
        if (entry.MetadataPath is null)
        {
            // Without rclone's recorded path we cannot attribute existing cache files to a drive.
            // An entirely empty active cache still proves the interrupted launch left no files.
            return !HasUnverifiedCacheFiles(Path.Combine(cacheRoot, "vfsMeta"), null, token) &&
                !HasUnverifiedCacheFiles(Path.Combine(cacheRoot, "vfs"), null, token);
        }
        var (metadata, data) = GetRecordedRecoveryCachePaths(entry.MetadataPath, cacheRoot);
        return (ManagedDataPath.Attributes(metadata) is null || DirtyCacheReader.Read(metadata, cacheRoot, token, stopAtFirstDirty: true).Files.Count == 0) &&
            !HasUnverifiedCacheFiles(data, metadata, token);
    }

    internal static (string Metadata, string Data) GetRecordedRecoveryCachePaths(string metadataPath, string cacheRoot)
    {
        var metadata = DirtyCacheReader.ValidatePath(metadataPath, cacheRoot);
        var relative = Path.GetRelativePath(Path.Combine(cacheRoot, "vfsMeta"), metadata);
        var data = Path.Combine(cacheRoot, "vfs", relative);
        ManagedDataPath.ValidateAncestors(metadata);
        ManagedDataPath.ValidateAncestors(data);
        return (metadata, data);
    }

    private static bool HasUnverifiedCacheFiles(string data, string? metadata, CancellationToken token,
        HashSet<string>? independentlyOwnedDirectories = null)
    {
        token.ThrowIfCancellationRequested();
        ManagedDataPath.ValidateAncestors(data);
        if (ManagedDataPath.Attributes(data) is null) return false;
        var directories = new Stack<(string Data, string? Metadata)>();
        directories.Push((data, metadata));
        while (directories.TryPop(out var scope))
        {
            token.ThrowIfCancellationRequested();
            ManagedDataPath.ValidateAncestors(scope.Data);
            using var entries = DirtyCacheReader.Entries(scope.Data).GetEnumerator();
            if (!entries.MoveNext()) continue;
            // File attributes are available from directory enumeration. Build only
            // this directory's set when data exists, avoiding a second disk lookup
            // for each normally matching data file.
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (scope.Metadata is not null) ManagedDataPath.ValidateAncestors(scope.Metadata);
            if (scope.Metadata is { } counterpart && ManagedDataPath.Attributes(counterpart) is { } attributes &&
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            {
                foreach (var (path, flags) in DirtyCacheReader.Entries(counterpart))
                {
                    token.ThrowIfCancellationRequested();
                    if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0) names.Add(Path.GetFileName(path));
                }
            }
            do
            {
                token.ThrowIfCancellationRequested();
                var (entry, flags) = entries.Current;
                if ((flags & FileAttributes.ReparsePoint) != 0) throw new IOException("Cache data contains a linked path.");
                var name = Path.GetFileName(entry);
                var metadataEntry = scope.Metadata is null ? null : Path.Combine(scope.Metadata, name);
                if ((flags & FileAttributes.Directory) != 0)
                {
                    if (independentlyOwnedDirectories?.Contains(entry) != true) directories.Push((entry, metadataEntry));
                }
                else if (!names.Contains(name) && (metadataEntry is null || ManagedDataPath.Attributes(metadataEntry) is not { } matching ||
                    (matching & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)) return true;
            } while (entries.MoveNext());
        }
        return false;
    }

    private static string PendingCacheStatus(MountRecoveryEntry entry) =>
        $"Pending cache for {entry.DisplayName}. Restore and enable the original drive configuration to finish its uploads.";

    private void ClearRecoverySnapshot(MountId id)
    {
        _recordedCacheInspection.Forget(id);
        if (_unverifiedOwnedWork.ContainsKey(id.Value) || _sessions.ContainsKey(id)) return;
        if (_definitions.TryGetValue(id, out var definition))
        {
            var waiting = _waitingConnections.TryGetValue(id, out var wait) && ConnectionRequestIsCurrent(id, wait.Generation);
            var failure = _snapshots.TryGetValue(id, out var previous) &&
                previous is { Lifecycle: MountLifecycle.Failed, FailureRequiresCacheRecovery: false } ? previous.StatusText : null;
            var lifecycle = failure is not null ? MountLifecycle.Failed : waiting ? MountLifecycle.WaitingForConnection : MountLifecycle.Stopped;
            Publish(Snapshot(definition, lifecycle, failure ?? (waiting ? "Waiting for connection" : "Not mounted")) with
                { UploadsQueued = 0, UploadsInProgress = 0, UploadsDirty = 0, UploadErrors = 0, UploadObservedAt = DateTimeOffset.UtcNow });
        }
        else _snapshots.TryRemove(id, out _);
    }

}
