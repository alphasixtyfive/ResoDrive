using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows;

public sealed partial class RcloneMountCoordinator
{
    private static readonly TimeSpan MaximumReadinessObservationGap = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecoverUnavailableDriveAfter = TimeSpan.FromMinutes(2);
    private readonly object _healthGate = new();
    private readonly Dictionary<MountId, Task> _healthChecks = [];
    internal TimeProvider MountHealthClock { get; init; } = TimeProvider.System;

    public async Task<OperationResult> CheckPendingUploadsForMountAsync(MountId id, CancellationToken token = default)
    {
        var gate = OperationGate(id);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_definitions.ContainsKey(id)) return Result.Failure("mount.not_found", "The drive no longer exists.");
            var pending = _unverifiedOwnedWork.ContainsKey(id.Value);
            var checking = false;
            if (_sessions.TryGetValue(id, out var session))
            {
                var status = await ReadTransfersAsync(session, token).ConfigureAwait(false);
                checking = status.OnlyWaitingForCacheScan;
                pending |= status.BlocksStop && !checking || TransferCheckChanged(session, status);
            }
            else if (_recovery.Find(id) is { } entry)
            {
                var proof = await _recordedCacheInspection.CheckRecoveryAsync(entry, token).ConfigureAwait(false);
                checking = proof is null || !proof.IsCurrent();
                pending |= !checking && proof?.Clean != true;
            }
            pending |= _snapshots.TryGetValue(id, out var snapshot) &&
                snapshot.Lifecycle is MountLifecycle.Starting or MountLifecycle.Stopping or MountLifecycle.WaitingToRestart;
            return pending ? Result.Failure("mount.uploads_pending", "Some files are still waiting to upload, or upload status could not be confirmed.", true)
                : checking ? OfflineCacheInspection.Checking() : Result.Success();
        }
        finally { gate.Release(); }
    }

    public OperationResult ValidateStopTarget(MountId id) =>
        !_definitions.ContainsKey(id) ? Result.Failure("mount.not_found", "The drive no longer exists.") :
        _unverifiedOwnedWork.ContainsKey(id.Value)
            ? Result.Failure("mount.unverified_process", "The surviving drive process could not be verified. Preserve its cache and reconnect with its original permissions.", true)
            : Result.Success();

    public async Task<OperationResult> CheckPendingUploadsAsync(CancellationToken cancellationToken = default)
    {
        var pendingRecovery = await InspectAndRetireCleanRecoveryAsync(cancellationToken).ConfigureAwait(false);
        var sessions = _sessions.Values.ToArray();
        var statuses = await Task.WhenAll(sessions.Select(session =>
            ReadTransfersAsync(session, cancellationToken))).ConfigureAwait(false);
        var changed = sessions.Where((session, index) => TransferCheckChanged(session, statuses[index])).Any();
        return !_unverifiedOwnedWork.IsEmpty || pendingRecovery == RecoveryStatus.Blocking || changed ||
            statuses.Any(status => status.BlocksStop && !status.OnlyWaitingForCacheScan) ||
            _snapshots.Values.Any(snapshot => snapshot.Lifecycle is MountLifecycle.Starting or MountLifecycle.Stopping or MountLifecycle.WaitingToRestart)
            ? Result.Failure("mount.uploads_pending", "Files are still uploading or the cache needs attention. Close open documents, let uploads finish, then try again.", true)
            : pendingRecovery == RecoveryStatus.Checking || statuses.Any(status => status.OnlyWaitingForCacheScan)
                ? OfflineCacheInspection.Checking() : Result.Success();
    }

    public Task RefreshHealthAsync(CancellationToken cancellationToken = default) =>
        Task.WhenAll(ScheduleHealthChecks(reportFailure: null, cancellationToken));

    public void QueueHealthChecks(Action<Exception> reportFailure) =>
        ScheduleHealthChecks(reportFailure, CancellationToken.None);

    private Task[] ScheduleHealthChecks(Action<Exception>? reportFailure, CancellationToken token)
    {
        lock (_healthGate)
        {
            if (_lifetime.IsCancellationRequested) return [];
            foreach (var id in _healthChecks.Where(check => check.Value.IsCompleted).Select(check => check.Key).ToArray())
                _healthChecks.Remove(id);

            foreach (var id in _sessions.Keys.Concat(GetRecoveryMountIds()).Distinct())
            {
                if (_healthChecks.ContainsKey(id)) continue;
                // A Windows driver can block before the first await. Dispatch each
                // drive independently and keep only one check in flight per drive.
                _healthChecks.Add(id, Task.Run(() => RefreshMountHealthAsync(id, reportFailure, token), CancellationToken.None));
            }
            return [.. _healthChecks.Values];
        }
    }

    private async Task RefreshMountHealthAsync(MountId id, Action<Exception>? reportFailure, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        try
        {
            if (_sessions.TryGetValue(id, out var session))
                await RefreshHealthAsync(session, lifetime.Token).ConfigureAwait(false);
            else
                await InspectRecoveryAsync(id, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (reportFailure is not null)
        {
            reportFailure(exception);
        }
    }

    private Task DrainHealthChecksAsync()
    {
        lock (_healthGate) return Task.WhenAll(_healthChecks.Values);
    }

    private async Task RefreshHealthAsync(Session session, CancellationToken cancellationToken)
    {
        // Idle cache trees need not be walked every second. A cache watcher event
        // immediately invalidates this shortcut; active or uncertain work still polls
        // every tick. Five seconds stays inside the host's ten-second safety horizon.
        if (_snapshots.TryGetValue(session.Definition.Id, out var recent) &&
            recent is { Lifecycle: MountLifecycle.Mounted, UploadStatusStale: false, UploadStatusChecking: false,
                UploadsQueued: 0, UploadsInProgress: 0, UploadsDirty: 0, UploadErrors: 0, UploadRecoveryRequired: false,
                UploadObservedAt: { } observed } &&
            DateTimeOffset.UtcNow >= observed && DateTimeOffset.UtcNow - observed < TimeSpan.FromSeconds(5))
            return;
        var gate = OperationGate(session.Definition.Id);
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return;
        try
        {
            if (!_sessions.TryGetValue(session.Definition.Id, out var current) || !ReferenceEquals(current, session))
                return;
            if (session.Stopping && ProcessTermination.HasExitedOrUnavailable(session.Process))
            {
                await CompleteStoppedSessionAsync(session).ConfigureAwait(false);
                if (_recovery.Find(session.Definition.Id) is { } entry &&
                    !await RecoveryCacheIsCleanAsync(entry, cancellationToken).ConfigureAwait(false))
                    PublishRecoveryPaused(session.Definition);
                return;
            }
            if (session.Stopping || ProcessTermination.HasExitedOrUnavailable(session.Process))
                return;
            var ready = await ProbeReadyAsync(session, cancellationToken).ConfigureAwait(false);
            var transfers = await ReadTransfersAsync(session, cancellationToken).ConfigureAwait(false);
            if (session.Stopping || ProcessTermination.HasExitedOrUnavailable(session.Process))
                return;
            var snapshot = Snapshot(session.Definition, ready && !transfers.HasCacheError ? MountLifecycle.Mounted : MountLifecycle.Degraded,
                ready
                    ? transfers.Description
                    : "Drive is not responding. " + transfers.Description + ". Checking again automatically");
            PublishTransfers(session, snapshot, transfers, ready);
        }
        catch (Exception exception) when (Expected(exception))
        {
            if (!session.Stopping && !ProcessTermination.HasExitedOrUnavailable(session.Process))
                PublishTransfers(session, Snapshot(session.Definition, MountLifecycle.Degraded, "Drive status unavailable. Checking again automatically"),
                    new(null, session.LastTransfers) { Generation = Volatile.Read(ref session.CacheGeneration), CacheMetadataInvalid = session.CacheMetadataInvalid });
        }
        finally { gate.Release(); }
    }

    private async Task<MountUploadObservation> ReadTransfersAsync(Session session, CancellationToken cancellationToken)
    {
        await session.TransferGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cacheWatcher.EnsureWatching();
            var watcherEpoch = _cacheWatcher.ActiveEpoch;
            var generation = Volatile.Read(ref session.CacheGeneration);
            var previousTransfers = session.LastTransfers;
            var observation = session.Control is { } control && session.ControlClient is { } client &&
                !ProcessTermination.HasExitedOrUnavailable(session.Process)
                ? await VfsStatusReader.ObserveAsync(control.Address, control.User, control.Password, _paths.Cache,
                    client, session.CacheInspection, generation, watcherEpoch, cancellationToken).ConfigureAwait(false)
                : new VfsStatusObservation(null);
            var current = observation.Status;
            if (current is not null) Volatile.Write(ref session.ObservedMetadataPath, current.MetadataPath);
            var cacheChanged = generation != Volatile.Read(ref session.CacheGeneration) || watcherEpoch != _cacheWatcher.ActiveEpoch;
            if (observation.Checking || observation.MetadataError is not null && cacheChanged)
            {
                // Preserve the last verified dirty count while the current
                // observation can report only the fresh engine counters.
                if (current is not null && previousTransfers is { Dirty: > 0 })
                    current = current with { Dirty = previousTransfers.Dirty, BytesRemaining = null };
                return new(current, previousTransfers, Checking: true)
                {
                    Generation = generation,
                    WatcherEpoch = watcherEpoch,
                    CacheMetadataInvalid = session.CacheMetadataInvalid,
                    WaitingForCacheScan = watcherEpoch is not null && !cacheChanged,
                };
            }
            if (observation.MetadataError is not null) session.CacheMetadataInvalid = true;
            else if (current is not null) session.CacheMetadataInvalid = false;
            if (current is not null)
            {
                if (_recovery.Find(session.Definition.Id) is { MetadataPath: not null } previous &&
                    !string.Equals(previous.MetadataPath, current.MetadataPath, StringComparison.OrdinalIgnoreCase) &&
                    !await RecoveryCacheIsCleanAsync(previous, cancellationToken).ConfigureAwait(false))
                    return new(null, session.LastTransfers) { Generation = generation };
                await _recovery.RecordAsync(session.Definition, current.MetadataPath, cancellationToken).ConfigureAwait(false);
                // A changing cache prevents a safe-stop verdict, but does not erase
                // the transfer counters just measured from the local control API.
                if (generation != Volatile.Read(ref session.CacheGeneration) ||
                    current.UsesDiskCache && (watcherEpoch is null || watcherEpoch != _cacheWatcher.ActiveEpoch))
                {
                    var changed = new MountUploadObservation(current, previousTransfers)
                        { Generation = generation, WatcherEpoch = watcherEpoch }.DuringCacheChange();
                    session.LastTransfers = changed.Current ?? changed.LastKnown;
                    return changed;
                }
                session.LastTransfers = current;
            }
            return new(current, current is null ? session.LastTransfers : previousTransfers)
            {
                Generation = generation,
                WatcherEpoch = watcherEpoch,
                CacheScanTimestamp = observation.CacheScanTimestamp,
                CacheMetadataInvalid = session.CacheMetadataInvalid,
            };
        }
        finally { session.TransferGate.Release(); }
    }

    private void PublishTransfers(Session session, MountSnapshot snapshot, MountUploadObservation observation, bool? ready = null)
    {
        lock (session.StatusGate)
        {
            if (snapshot.Lifecycle == MountLifecycle.Degraded && session.IsRecovered &&
                _snapshots.TryGetValue(snapshot.MountId, out var previous))
                snapshot = snapshot with { PreviousProcessIssue = previous.PreviousProcessIssue };

            if (TransferCheckChanged(session, observation))
            {
                observation = observation.DuringCacheChange();
                session.LastTransfers = observation.Current ?? observation.LastKnown;
            }
            var duration = ObserveReadiness(session, ready == true && observation.HasCacheError ? null : ready);
            if (ready == true && _restartAttempts.ContainsKey(snapshot.MountId) &&
                _definitions.TryGetValue(snapshot.MountId, out var definition) &&
                duration >= definition.Restart.MaximumDelay * 2)
            {
                _restartAttempts.TryRemove(snapshot.MountId, out _);
            }
            // A failed readiness check can mean network loss. Offer a deliberate
            // recovery only after sustained trouble and a fresh clean disk-cache
            // observation. Confirmed recovery still rechecks before sending quit.
            if (ready == false && session.Control is not null &&
                _recovery.Find(snapshot.MountId)?.MetadataPath is not null &&
                (session.IsRecovered || duration >= RecoverUnavailableDriveAfter && !observation.BlocksStop &&
                    observation.Current is { UsesDiskCache: true, MetadataPath: not null }))
                snapshot = snapshot with { CacheRecoverySuggested = true };
            Publish(snapshot.WithTransfers(observation));
        }
    }

    private bool TransferCheckChanged(Session session, MountUploadObservation observation) =>
        observation.Generation != Volatile.Read(ref session.CacheGeneration) ||
        observation.WatcherEpoch is { } watched && watched != _cacheWatcher.ActiveEpoch ||
        observation.CacheScanTimestamp is { } timestamp && !CacheInspectionResult<DirtyCacheStatus>.IsTimestampFresh(timestamp);

    private TimeSpan ObserveReadiness(Session session, bool? ready)
    {
        if (ready is not bool observed)
        {
            session.ReadinessWindow = null;
            return TimeSpan.Zero;
        }
        var now = MountHealthClock.GetTimestamp();
        // A long interruption in observations provides no evidence about the drive
        // during suspension or a blocked health check.
        var began = session.ReadinessWindow is { } previous && previous.Ready == observed &&
            MountHealthClock.GetElapsedTime(previous.Last, now) <= MaximumReadinessObservationGap
            ? previous.Began : now;
        session.ReadinessWindow = (observed, began, now);
        return MountHealthClock.GetElapsedTime(began, now);
    }

    private void InvalidateUploadStatus(string? changedPath = null, string? oldPath = null)
    {
        var changed = false;
        foreach (var session in _sessions.Values)
        {
            if (session.Stopping) continue;
            lock (session.StatusGate)
            {
                var metadata = Volatile.Read(ref session.ObservedMetadataPath) ??
                    session.LastTransfers?.MetadataPath ?? _recovery.Find(session.Definition.Id)?.MetadataPath;
                if (!CacheChangeAffectsMount(metadata, changedPath, oldPath)) continue;
                Interlocked.Increment(ref session.CacheGeneration);
                if (_snapshots.TryGetValue(session.Definition.Id, out var snapshot))
                {
                    Publish(snapshot with { UploadStatusStale = true, UploadStatusChecking = true });
                    changed = true;
                }
            }
        }
        if (changed) UploadStatusInvalidated?.Invoke(this, EventArgs.Empty);
    }

    internal static bool CacheChangeAffectsMount(string? metadata, string? changedPath, string? oldPath = null)
    {
        // Overflow, or a drive whose cache location is not yet known, requires
        // checking every session. Directory changes also affect their descendants.
        if (metadata is null || changedPath is null) return true;
        return Overlaps(metadata, changedPath) || oldPath is not null && Overlaps(metadata, oldPath);

        static bool Overlaps(string first, string second)
        {
            first = Path.TrimEndingDirectorySeparator(first);
            second = Path.TrimEndingDirectorySeparator(second);
            return first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
                first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }

}
