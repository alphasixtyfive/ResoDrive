using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;
using ResoDrive.Windows;

namespace ResoDrive.Host;

internal readonly record struct HostOperationKey(Guid Id, bool IsSync = false)
{
    public override string ToString() => $"{(IsSync ? "sync" : "mount")}:{Id:N}";
}

internal readonly record struct HostOperation(CancellationTokenSource Cancellation, bool IsConnectionRetry = false);

public sealed partial class Worker
{
    private void QueueConnectionRetries(CancellationToken token)
    {
        var coordinator = _mounts;
        if (coordinator is null || _shutdownRequested) return;
        foreach (var candidate in coordinator.GetConnectionRetryCandidates())
        {
            Queue(MountKey(candidate.MountId), cancellation => coordinator.RetryConnectionAsync(candidate, cancellation),
                token, isConnectionRetry: true);
        }
    }

    private bool QueueSync(MountId mountId, SyncJobId syncId, CancellationToken token)
    {
        var coordinator = _syncs;
        return coordinator is not null && Queue(SyncKey(syncId), async operationToken =>
        {
            var result = await coordinator.RunAsync(mountId, syncId, operationToken).ConfigureAwait(false);
            // Every dequeued scheduled attempt consumes its interval. Retrying launch,
            // configuration, or access failures on every 30-second scheduler tick can
            // otherwise create an unbounded error loop on unattended machines.
            _scheduleAnchors[syncId] = DateTimeOffset.UtcNow;
            await SaveScheduleStateAsync(CancellationToken.None).ConfigureAwait(false);
            return result;
        }, token, () => coordinator.MarkQueued(mountId, syncId));
    }

    private bool Queue(
        HostOperationKey key,
        Func<CancellationToken, Task<OperationResult>> action,
        CancellationToken token,
        Action? onQueued = null,
        Func<OperationResult, Task>? onCompleted = null,
        bool isConnectionRetry = false)
    {
        if (_shutdownRequested)
            return false;
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        var operation = new HostOperation(source, isConnectionRetry);
        if (!_operations.TryAdd(key, operation))
        {
            source.Dispose();
            return false;
        }
        try
        {
            onQueued?.Invoke();
            UpdateSessionProtection();
        }
        catch
        {
            _operations.TryRemove(new KeyValuePair<HostOperationKey, HostOperation>(key, operation));
            source.Dispose();
            throw;
        }
        // Preflight can enter synchronous filesystem code before its first await.
        // Keep it off the command thread so the handler can release the reload gate promptly.
        Track(Task.Run(() => RunAsync(key, operation, action, onCompleted), CancellationToken.None));
        return true;
    }

    private async Task RunAsync(HostOperationKey key, HostOperation operation,
        Func<CancellationToken, Task<OperationResult>> action, Func<OperationResult, Task>? onCompleted)
    {
        var source = operation.Cancellation;
        OperationResult? result = null;
        try
        {
            source.Token.ThrowIfCancellationRequested();
            if (key.IsSync) await _syncSlots.WaitAsync(source.Token).ConfigureAwait(false);
            try
            {
                result = await action(source.Token).ConfigureAwait(false);
                if (!result.Succeeded && result.Error?.Code != "sync.cancelled")
                {
                    ReportMountOperationFailure(key, result.Error?.Message ?? "The drive operation could not finish. Retry the drive.");
                    LogOperationFailure(_logger, key.ToString(), result.Error?.Code, result.Error?.Message);
                }
            }
            finally
            {
                if (key.IsSync) _syncSlots.Release();
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            result = Result.Failure("host.operation_cancelled", "The drive operation was cancelled. Retry the drive when ready.", true);
            ReportMountOperationFailure(key, result.Error!.Message);
        }
        catch (Exception exception)
        {
            result = Result.Failure("host.operation_failed", "The drive operation could not finish. Retry the drive.", true);
            ReportMountOperationFailure(key, result.Error!.Message);
            LogOperationException(_logger, key.ToString(), exception);
        }
        finally
        {
            try
            {
                if (result is not null && onCompleted is not null)
                    await onCompleted(result).ConfigureAwait(false);
            }
            finally
            {
                _operations.TryRemove(new KeyValuePair<HostOperationKey, HostOperation>(key, operation));
                source.Dispose();
                UpdateSessionProtection();
            }
        }
    }

    private void CancelOperation(HostOperationKey key)
    {
        if (_operations.TryGetValue(key, out var operation)) CancelOperation(operation.Cancellation);
    }

    private static void CancelOperation(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException)
        {
            // A completing operation can remove and dispose its source concurrently.
        }
    }

    private void ReportMountOperationFailure(HostOperationKey key, string message)
    {
        if (!key.IsSync) _mounts?.ReportOperationFailure(new MountId(key.Id), message);
    }

    private bool HasBlockingOperations(IReadOnlyList<MountSnapshot> mounts)
    {
        foreach (var key in _operations.Keys)
        {
            if (key.IsSync || !mounts.Any(snapshot => snapshot.MountId.Value == key.Id && IsIdleConnectionWait(snapshot)))
                return true;
        }
        return false;
    }

    private static bool IsIdleConnectionWait(MountSnapshot snapshot) => snapshot is
    {
        Lifecycle: MountLifecycle.WaitingForConnection, UploadRecoveryRequired: false,
        UploadStatusStale: false, UploadStatusChecking: false, UploadObservedAt: not null,
        UploadsQueued: 0, UploadsInProgress: 0, UploadsDirty: 0, UploadErrors: 0,
        Uploads: { Count: 0 }, UploadDetailsTruncated: false,
    };

    private static HostOperationKey MountKey(MountId id) => new(id.Value);
    private static HostOperationKey SyncKey(SyncJobId id) => new(id.Value, IsSync: true);
}
