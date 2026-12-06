using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;
using ResoDrive.Windows;

namespace ResoDrive.Host;

public sealed partial class Worker
{
    // HandleAsync owns the reload gate. These command helpers run under that
    // same gate, keeping validation, state changes and queue acceptance ordered.
    private async Task<HostResponse> HandleReloadCommandAsync(string command, HostRequest request, CancellationToken token)
    {
        if (command == "activate-runtime")
        {
            var refreshed = await RefreshRuntimeUserAgentAsync(token).ConfigureAwait(false);
            if (!refreshed.Succeeded) return Response(refreshed);
        }

        var reloaded = await ReloadCoreAsync(token, request.Confirmed).ConfigureAwait(false);
        if (!reloaded.Succeeded && Volatile.Read(ref _settings) is null)
            Volatile.Write(ref _initializationFailure, reloaded.Error);
        if (!reloaded.Succeeded || command == "reload") return Response(reloaded);

        // Only bootstrap/repair opt into startup activation. A normal runtime
        // refresh preserves drives the user deliberately disconnected.
        if (request.Confirmed) QueueEligibleAutoMounts(token);
        return Status();
    }

    private async Task<HostResponse> HandleDriveCommandAsync(string command, HostRequest request, CancellationToken token)
    {
        if (_mounts is null)
            return new(false, "host.not_ready", "The background host is not ready.");
        if (request.MountId is not Guid mountGuid || mountGuid == Guid.Empty)
            return new(false, "host.mount_id", "A valid mount ID is required.");

        var mountId = new MountId(mountGuid);
        if (command is "run-sync" or "cancel-sync")
            return await HandleSyncCommandAsync(command, request, mountId, token).ConfigureAwait(false);
        if (command is "archive-cache" or "recover-cache")
        {
            if (!request.Confirmed)
                return new(false, "cache.archive_confirmation", "Confirm that cached files should be set aside before continuing.");
            if (command == "recover-cache" || request.CacheRecoveryId is not null)
                return QueueCacheRecovery(request, mountId, command == "recover-cache", _mounts, token);
            if (_operations.ContainsKey(MountKey(mountId)))
                return new(false, "host.operation_in_progress", "Wait for the drive's current operation to finish.");
            var archived = await _mounts.ArchiveOfflineCacheAsync(mountId, token).ConfigureAwait(false);
            return archived.Succeeded ? Status() : Response(archived);
        }

        return QueueMountCommand(command, request, mountId, _mounts, token);
    }

    private HostResponse CacheRecoveryStatus(HostRequest request) =>
        request.MountId is Guid mount && request.CacheRecoveryId is Guid recovery &&
        _cacheRecoveries.TryGetValue(new MountId(mount), out var current) && current.Id == recovery
            ? RecoveryResponse(current)
            : new(false, "cache.recovery_result_unavailable", "The background host no longer has this recovery result. Open drive details to check the drive and its saved files.");

    private static HostResponse RecoveryResponse(HostCacheRecovery recovery) =>
        new(true, HostBaseDirectory: AppContext.BaseDirectory) { CacheRecovery = recovery };

    private HostResponse QueueCacheRecovery(HostRequest request, MountId id, bool mountAfterRecovery,
        RcloneMountCoordinator coordinator, CancellationToken token)
    {
        var definition = _definitions.SingleOrDefault(item => item.Id == id);
        if (definition is null) return new(false, "mount.not_found", "The drive no longer exists.");
        if (mountAfterRecovery && !definition.Enabled)
            return new(false, "mount.disabled", "Enable this drive before recovering and mounting it.");

        if (request.CacheRecoveryId is Guid recoveryId &&
            _cacheRecoveries.TryGetValue(id, out var current) && current.Id == recoveryId)
            return RecoveryResponse(current);

        var pending = new HostCacheRecovery(request.CacheRecoveryId ?? Guid.NewGuid(), false, false, "Checking the drive and its cache…");
        var previousArchive = coordinator.GetLatestCacheArchive(id);
        var accepted = Queue(MountKey(id),
            cancellation => mountAfterRecovery ? coordinator.RecoverCacheAndMountAsync(id, cancellation) :
                coordinator.ArchiveOfflineCacheAsync(id, cancellation), token,
            () =>
            {
                _cacheRecoveries[id] = pending;
                if (mountAfterRecovery) coordinator.MarkPending(id, stopping: false);
            },
            result =>
            {
                var archive = coordinator.GetLatestCacheArchive(id);
                if (archive == previousArchive) archive = null;
                var lifecycle = coordinator.GetSnapshots().FirstOrDefault(snapshot => snapshot.MountId == id)?.Lifecycle;
                var message = result.Error?.Message ?? (mountAfterRecovery
                    ? lifecycle switch
                    {
                        MountLifecycle.Mounted => "Cache recovery finished and the drive is mounted.",
                        MountLifecycle.WaitingForConnection => "Cache recovery finished. The drive will retry when the server is reachable.",
                        _ => "Cache recovery finished. Check the drive status for its current connection.",
                    }
                    : archive is null ? "Cache recovery finished. There were no files to set aside." : "Cache recovery finished. Your files were saved for review.");
                _cacheRecoveries[id] = pending with
                {
                    Completed = true, Succeeded = result.Succeeded, Message = message, SavedDirectory = archive,
                };
            });
        return !accepted ? new(false, "host.operation_in_progress", "Wait for the drive's current operation to finish.") :
            request.CacheRecoveryId is null ? Status() : RecoveryResponse(pending);
    }

    private async Task<HostResponse> HandleSyncCommandAsync(string command, HostRequest request, MountId mountId, CancellationToken token)
    {
        if (_syncs is null || request.SyncJobId is not Guid syncGuid || syncGuid == Guid.Empty)
            return new(false, "host.sync_job_id", "A valid sync job ID is required.");
        var syncId = new SyncJobId(syncGuid);
        if (!_definitions.Any(definition => definition.Id == mountId && definition.SyncJobs.Any(job => job.Id == syncId)))
            return new(false, "sync.not_found", "The sync job no longer exists on this drive.");

        if (command == "run-sync")
            return QueueSync(mountId, syncId, token) ? Status()
                : new(false, "host.operation_in_progress", "This sync job is already queued or running.");

        CancelOperation(SyncKey(syncId));
        var cancelled = await _syncs.CancelAsync(mountId, syncId, token).ConfigureAwait(false);
        if (cancelled.Error?.Code == "sync.not_running")
            await _syncs.MarkCancelledAsync(mountId, syncId).ConfigureAwait(false);
        return cancelled.Succeeded || cancelled.Error?.Code == "sync.not_running" ? Status() : Response(cancelled);
    }

    private async Task<HostResponse> HandleStopCommandAsync(HostRequest request, MountId mountId,
        RcloneMountCoordinator coordinator, CancellationToken token)
    {
        var key = MountKey(mountId);
        var stoppingConnectionWait = _connectionRetryOperations.ContainsKey(key) ||
            coordinator.GetSnapshots().Any(snapshot => snapshot.MountId == mountId &&
                snapshot.Lifecycle == MountLifecycle.WaitingForConnection);

        // A retry may be queued, probing, or entering mount readiness. Cancel it
        // before the upload-check gate, while retaining every normal stop guard.
        if (stoppingConnectionWait) CancelOperation(key);
        var target = coordinator.ValidateStopTarget(mountId);
        if (!target.Succeeded) return Response(target);
        if (!request.AllowPendingUploads)
        {
            var uploads = await coordinator.CheckPendingUploadsForMountAsync(mountId, token).ConfigureAwait(false);
            if (!uploads.Succeeded) return Response(uploads);
        }

        await _reloadGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_shutdownRequested)
                return new(false, "host.stopping", "ResoDrive is stopping. Try again after it restarts.");
            if (!stoppingConnectionWait) return QueueMountCommand("stop", request, mountId, coordinator, token);
        }
        finally { _reloadGate.Release(); }

        // Do not put Stop behind the queued retry's own operation key.
        var stopped = await coordinator.StopAsync(mountId, request.AllowPendingUploads, token).ConfigureAwait(false);
        return stopped.Succeeded ? Status() : Response(stopped);
    }

    private HostResponse QueueMountCommand(string command, HostRequest request, MountId mountId,
        RcloneMountCoordinator coordinator, CancellationToken token)
    {
        Func<CancellationToken, Task<OperationResult>>? action = command switch
        {
            "start" => cancellation => coordinator.StartAsync(mountId, cancellation),
            "stop" => cancellation => coordinator.StopAsync(mountId, request.AllowPendingUploads, cancellation),
            "restart" => cancellation => coordinator.RestartAsync(mountId, cancellation),
            _ => null,
        };
        if (action is null) return new(false, "host.command", $"Unknown host command '{request.Command}'.");

        return Queue(MountKey(mountId), action, token,
            () => coordinator.MarkPending(mountId, command is "stop" or "restart"))
            ? Status()
            : new(false, "host.operation_in_progress", "A mount operation is already queued or running.");
    }
}
