using Microsoft.Win32.SafeHandles;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows;

public sealed partial class RcloneMountCoordinator
{
    // rclone acknowledges before running its shutdown callbacks. The Windows
    // unmount and HTTP server shutdown can each wait up to ten seconds.
    private static readonly TimeSpan OriginalProcessExitTimeout = TimeSpan.FromSeconds(25);

    // True means a monitored session is already providing the drive. False means
    // there is no prior process left to check before launching a replacement.
    private async Task<OperationResult<bool>> RecoverOriginalCacheProcessAsync(MountId id, CancellationToken token)
    {
        var gate = OperationGate(id);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_definitions.TryGetValue(id, out var definition))
                return Result.Failure<bool>("mount.not_found", "The drive no longer exists.");
            if (!definition.Enabled)
                return Result.Failure<bool>("mount.disabled", "Enable this drive before recovering and mounting it.");

            var session = _sessions.GetValueOrDefault(id);
            if (session is not null && !ProcessTermination.HasExitedOrUnavailable(session.Process) &&
                (!session.IsRecovered || await ProbeReadyAsync(session, token).ConfigureAwait(false)))
                return Result.Success(true);

            var owner = (await _ownership.LoadAsync(token).ConfigureAwait(false)).SingleOrDefault(item => item.MountId == id.Value);
            if (owner is null)
                return _unverifiedOwnedWork.ContainsKey(id.Value) || session is not null
                    ? OriginalProcessUnavailable() : Result.Success(false);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(18));
            using var working = await _cacheAccountData.AcquireAsync(deadline.Token).ConfigureAwait(false);
            var entry = _recovery.Find(id);
            if (!MountOwnershipStore.IsDefinitelyGone(owner))
            {
                if (!MountOwnershipStore.IsSameExecutablePath(owner.ExecutablePath, _rclonePath) ||
                    !owner.Target.Equals(Target(definition.Target), StringComparison.OrdinalIgnoreCase) ||
                    owner.Source != Source(definition) || entry?.MetadataPath is not { } metadata ||
                    !MountRecoveryStore.Matches(entry, definition))
                    return OriginalProcessUnavailable();

                // Keep the verified Windows process object open. An exited PID
                // may become inaccessible or be reused before a new query.
                using var identity = MountOwnershipStore.TryOpenVerifiedIdentity(owner);
                if (identity is null) return OriginalProcessUnavailable();
                var control = await _controls.LoadAsync(owner, deadline.Token).ConfigureAwait(false);
                if (control is null || !await ControlBelongsToOriginalProcessAsync(owner, identity, control, deadline.Token).ConfigureAwait(false))
                    return OriginalProcessUnavailable();

                var scope = GetRecordedRecoveryCachePaths(metadata, _paths.Cache);
                var generation = session is null ? 0 : Volatile.Read(ref session.CacheGeneration);
                var status = await VfsStatusReader.ReadAsync(control.Address, control.User, control.Password,
                    _paths.Cache, deadline.Token).ConfigureAwait(false);
                if (status is not { NeedsAttention: false, UsesDiskCache: true, MetadataPath: { } activeMetadata } ||
                    GetRecordedRecoveryCachePaths(activeMetadata, _paths.Cache) != scope ||
                    !await RecoveryCacheIsCleanAsync(entry, deadline.Token).ConfigureAwait(false))
                    return Result.Failure<bool>("cache.recovery_uploads_pending", "The previous drive may still have uploads. Its cache was left in place.", true);

                if (!await ControlBelongsToOriginalProcessAsync(owner, identity, control, deadline.Token).ConfigureAwait(false))
                    return OriginalProcessUnavailable();
                if (session is not null && generation != Volatile.Read(ref session.CacheGeneration))
                    return Result.Failure<bool>("cache.recovery_uploads_pending", "The cache changed during recovery. Try again when this drive is idle.", true);

                if (!await VfsStatusReader.RequestQuitAsync(control.Address, control.User, control.Password, deadline.Token).ConfigureAwait(false) &&
                    !MountOwnershipStore.HasConfirmedExit(identity)) return OriginalProcessUnavailable();

                // This process may grant only limited query access. Wait for its
                // natural exit using verified process identity, without escalation.
                deadline.CancelAfter(OriginalProcessExitTimeout + CacheArchiveTimeout);
                if (_snapshots.TryGetValue(id, out var snapshot))
                    _snapshots.TryUpdate(id, snapshot with { StatusText = "Waiting for the previous drive to close" }, snapshot);
                var quitDeadline = Environment.TickCount64 + (long)OriginalProcessExitTimeout.TotalMilliseconds;
                while (!MountOwnershipStore.HasConfirmedExit(identity))
                {
                    if (Environment.TickCount64 >= quitDeadline)
                        return Result.Failure<bool>("cache.recovery_close_timeout", "The previous drive has not finished closing. Try recovery again shortly.", true);
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                }
            }

            if (session is not null) await CompleteStoppedSessionAsync(session).ConfigureAwait(false);
            else await _ownership.RemoveAsync(id.Value, CancellationToken.None).ConfigureAwait(false);
            _unverifiedOwnedWork.TryRemove(id.Value, out _);
            _controls.Remove(id.Value);

            deadline.CancelAfter(CacheArchiveTimeout);
            if (entry is not null && await RecoveryCacheIsCleanAsync(entry, deadline.Token).ConfigureAwait(false))
            {
                await _recovery.RemoveAsync(id, CancellationToken.None).ConfigureAwait(false);
                ClearRecoverySnapshot(id, entry);
            }
            else if (entry is not null)
                return Result.Failure<bool>("cache.recovery_uploads_pending", "The previous drive closed. Its cache still needs to be checked for uploads.", true);
            return Result.Success(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return OriginalProcessUnavailable(); }
        catch (Exception exception) when (Expected(exception)) { return OriginalProcessUnavailable(); }
        finally { gate.Release(); }
    }

    private static async Task<bool> ControlBelongsToOriginalProcessAsync(OwnedMount owner, SafeProcessHandle identity,
        PersistedMountControl control, CancellationToken token) =>
        await VfsStatusReader.ReadProcessIdAsync(control.Address, control.User, control.Password, token).ConfigureAwait(false) == owner.ProcessId &&
        MountOwnershipStore.IsVerifiedRunning(owner, identity);

    private static OperationResult<bool> OriginalProcessUnavailable() =>
        Result.Failure<bool>("cache.recovery_process_unavailable", "ResoDrive could not verify or close the previous drive safely. Its cached files remain in place.", true);
}
