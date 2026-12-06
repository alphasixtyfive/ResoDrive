using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Globalization;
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
            var result = await RecoverPreviousProcessUnderGateAsync(id, token).ConfigureAwait(false);
            if (result.Error is { Code: "cache.recovery_process_unavailable" or "cache.recovery_close_timeout" or "cache.recovery_uploads_pending" } error &&
                _snapshots.TryGetValue(id, out var snapshot))
                Publish(snapshot with { PreviousProcessIssue = error.Message, FailureRequiresCacheRecovery = true });
            return result;
        }
        finally { gate.Release(); }
    }

    private async Task<OperationResult<bool>> RecoverPreviousProcessUnderGateAsync(MountId id, CancellationToken token)
    {
        var step = "checking the previous drive";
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

            using var preflight = CancellationTokenSource.CreateLinkedTokenSource(token);
            preflight.CancelAfter(TimeSpan.FromSeconds(18));
            step = "reading the drive ownership record";
            var owner = (await _ownership.LoadAsync(preflight.Token).ConfigureAwait(false)).SingleOrDefault(item => item.MountId == id.Value);
            if (owner is null)
                return _unverifiedOwnedWork.ContainsKey(id.Value) || session is not null
                    ? OriginalProcessUnavailable("The saved ownership record for the previous process is missing.") : Result.Success(false);

            step = "waiting for access to the account cache";
            using var working = await _cacheAccountData.AcquireAsync(preflight.Token).ConfigureAwait(false);
            var entry = _recovery.Find(id);
            step = "checking the previous Windows process identity";
            // Pin the exact process for subsequent checks, even if Windows
            // denies reopening its PID while it exits.
            using var identity = MountOwnershipStore.TryOpenVerifiedIdentity(owner, out var identityIssue);
            if (identity is null && !MountOwnershipStore.IsDefinitelyGone(owner))
                return OriginalProcessUnavailable(identityIssue!);
            if (identity is not null)
            {
                if (PreviousConfigurationIssue(owner, definition, entry) is { } settingsIssue)
                    return OriginalProcessUnavailable(settingsIssue);
                if (entry?.MetadataPath is null)
                    return OriginalProcessUnavailable("The previous drive's cache location is missing from its recovery record.");
                step = "verifying the rclone control endpoint and cache";
                var stopped = await CloseVerifiedPreviousProcessAsync(owner, identity, session, entry, preflight.Token, token).ConfigureAwait(false);
                if (!stopped.Succeeded) return stopped;
            }

            step = "retiring the previous process record";
            if (session is null) await RetirePreviousProcessAsync(id.Value, CancellationToken.None).ConfigureAwait(false);
            else
            {
                await CompleteStoppedSessionAsync(session).ConfigureAwait(false);
                _controls.Remove(id.Value);
            }

            step = "rechecking the cache after the previous process exited";
            if (entry is not null && !await RecoveryCacheIsCleanAsync(entry, token).ConfigureAwait(false))
                return PreviousCacheUnverified("The previous drive closed. Its cache still needs to be checked for uploads.");
            if (entry is not null)
            {
                await _recovery.RemoveAsync(id, CancellationToken.None).ConfigureAwait(false);
                ClearRecoverySnapshot(id);
            }
            return Result.Success(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return OriginalProcessUnavailable($"The time limit expired while {step}."); }
        catch (Win32Exception exception)
        { return OriginalProcessUnavailable(MountOwnershipStore.WindowsFailure($"finish {step}", exception.NativeErrorCode)); }
        catch (UnauthorizedAccessException)
        { return OriginalProcessUnavailable($"Windows denied access while {step}."); }
        catch (Exception exception) when (Expected(exception))
        {
            return OriginalProcessUnavailable(string.Create(CultureInfo.InvariantCulture,
                $"An error occurred while {step} ({exception.GetType().Name}, 0x{exception.HResult:X8})."));
        }
    }

    private async Task<OperationResult<bool>> CloseVerifiedPreviousProcessAsync(OwnedMount owner, SafeProcessHandle identity,
        Session? session, MountRecoveryEntry entry, CancellationToken preflight, CancellationToken token)
    {
        var (control, controlIssue) = await _controls.ReadAsync(owner, preflight).ConfigureAwait(false);
        if (control is null) return ExitOrIssue(identity, controlIssue!);
        var issue = await CheckPreviousControlAsync(owner, identity, control, preflight).ConfigureAwait(false);
        if (issue is not null) return ExitOrIssue(identity, issue);

        var generation = session is null ? 0 : Volatile.Read(ref session.CacheGeneration);
        var observation = await VfsStatusReader.ObserveAsync(control.Address, control.User, control.Password,
            _paths.Cache, preflight).ConfigureAwait(false);
        if (MountOwnershipStore.HasConfirmedExit(identity, out _)) return Result.Success(false);
        if (observation.MetadataError is not null)
            return PreviousCacheUnverified("The previous drive has unreadable cache metadata.");
        if (observation.Status is not { UsesDiskCache: true, MetadataPath: { } activeMetadata } status)
            return PreviousCacheUnverified(observation.Issue ?? "The previous drive did not return a complete disk cache status.");
        if (status.NeedsAttention)
            return PreviousCacheUnverified("The previous drive reports pending uploads or cache errors.");
        if (GetRecordedRecoveryCachePaths(activeMetadata, _paths.Cache) != GetRecordedRecoveryCachePaths(entry.MetadataPath!, _paths.Cache))
            return PreviousCacheUnverified("The previous drive reports a different cache location from its recovery record.");
        if (!await RecoveryCacheIsCleanAsync(entry, preflight).ConfigureAwait(false))
            return PreviousCacheUnverified("The previous drive's local cache could not be verified as clear of pending uploads.");

        issue = await CheckPreviousControlAsync(owner, identity, control, preflight).ConfigureAwait(false);
        if (issue is not null) return ExitOrIssue(identity, issue);
        if (session is not null && generation != Volatile.Read(ref session.CacheGeneration))
            return PreviousCacheUnverified("The cache changed during recovery. Try again when this drive is idle.");

        // Send quit once. The connection can close before a reply arrives, so
        // confirm actual Windows exit even when the request has an uncertain outcome.
        var quit = await VfsStatusReader.RequestRecoveryQuitAsync(control, token).ConfigureAwait(false);
        if (quit.Issue is not null && !quit.MayHaveReachedProcess)
            return ExitOrIssue(identity, "The rclone shutdown request failed. " + quit.Issue);

        var mountId = new MountId(owner.MountId);
        if (_snapshots.TryGetValue(mountId, out var snapshot))
            _snapshots.TryUpdate(mountId, snapshot with { StatusText = "Waiting for the previous drive to close" }, snapshot);
        var quitDeadline = Environment.TickCount64 + (long)OriginalProcessExitTimeout.TotalMilliseconds;
        while (!MountOwnershipStore.HasConfirmedExit(identity, out var exitError))
        {
            if (Environment.TickCount64 >= quitDeadline)
            {
                var detail = exitError != 0
                    ? MountOwnershipStore.WindowsFailure("confirm that the previous drive exited", exitError)
                    : "The previous drive did not finish closing in time.";
                if (quit.Issue is not null) detail += " " + quit.Issue;
                return Result.Failure<bool>("cache.recovery_close_timeout", detail, true);
            }
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        return Result.Success(false);
    }

    private static async Task<string?> CheckPreviousControlAsync(OwnedMount owner, SafeProcessHandle identity,
        PersistedMountControl control, CancellationToken token) =>
        await VfsStatusReader.VerifyControlProcessAsync(control, token).ConfigureAwait(false) ??
        MountOwnershipStore.CheckVerifiedIdentity(owner, identity);

    private static OperationResult<bool> ExitOrIssue(SafeProcessHandle identity, string issue) =>
        MountOwnershipStore.HasConfirmedExit(identity, out _) ? Result.Success(false) : OriginalProcessUnavailable(issue);

    private static OperationResult<bool> OriginalProcessUnavailable(string issue) =>
        Result.Failure<bool>("cache.recovery_process_unavailable", issue, true);

    private static OperationResult<bool> PreviousCacheUnverified(string issue) =>
        Result.Failure<bool>("cache.recovery_uploads_pending", issue, true);
}
