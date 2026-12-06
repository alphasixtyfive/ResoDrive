using ResoDrive.Core.Domain;

namespace ResoDrive.Windows;

internal sealed record MountUploadObservation(VfsTransferStatus? Current, VfsTransferStatus? LastKnown, bool Checking = false)
{
    internal bool VerificationIncomplete => Current is null || Current.VerificationIncomplete || Checking;
    internal long Generation { get; init; }
    internal long? WatcherEpoch { get; init; }
    internal long? CacheScanTimestamp { get; init; }
    internal bool CacheMetadataInvalid { get; init; }
    internal bool WaitingForCacheScan { get; init; }
    internal bool OnlyWaitingForCacheScan => WaitingForCacheScan && !CacheMetadataInvalid &&
        !HasKnownWork(Current) && !HasKnownWork(LastKnown);

    private static bool HasKnownWork(VfsTransferStatus? status) =>
        status is { Queued: > 0 } or { Uploading: > 0 } or { Dirty: > 0 } or { Errors: > 0 } or { OutOfSpace: true } or { HasUnpairedCacheData: true };
    internal MountUploadObservation DuringCacheChange() => this with
    {
        Current = Current?.NeedsAttention == true ? Current : null,
        LastKnown = Current?.NeedsAttention == true ? Current : LastKnown,
        Checking = true,
        WaitingForCacheScan = false,
    };
    // Losing contact with rclone must not clear an earlier warning about local work.
    public bool BlocksStop => Checking || Current is null || Current.NeedsAttention;
    public bool HasCacheError => CacheMetadataInvalid ||
        (Current ?? LastKnown) is { Errors: > 0 } or { OutOfSpace: true } or { HasUnpairedCacheData: true };
    public string Description => CacheMetadataInvalid ? "Cache metadata needs attention. Open details to back up and recheck" : Checking ? "Checking uploads. Close open documents and wait for confirmation" : Current?.Description ?? (LastKnown?.NeedsAttention == true
        ? "Upload status unavailable. Last check: " + LastKnown.Description
        : "Upload status unavailable");
}

internal static class MountUploadSnapshot
{
    internal static MountSnapshot WithTransfers(this MountSnapshot snapshot, MountUploadObservation observation)
    {
        var status = observation.Current ?? observation.LastKnown;
        return snapshot with
        {
            UploadsQueued = status?.Queued, UploadsInProgress = status?.Uploading,
            UploadStatusStale = observation.VerificationIncomplete, UploadsDirty = status?.Dirty,
            UploadStatusChecking = observation.Checking,
            CacheMetadataInvalid = observation.CacheMetadataInvalid,
            UploadErrors = status is null ? null : Math.Max(status.Errors, status.OutOfSpace ? 1 : 0),
            UploadBytesRemaining = status?.BytesRemaining,
            UploadSpeedBytesPerSecond = observation.Checking ? null : observation.Current?.SpeedBytesPerSecond,
            UploadEtaSeconds = observation.Checking ? null : observation.Current?.EtaSeconds,
            Uploads = status?.Files ?? [], UploadDetailsTruncated = status?.DetailsTruncated ?? false,
            UploadObservedAt = status?.ObservedAt,
            UploadRecoveryRequired = snapshot.UploadRecoveryRequired && observation.VerificationIncomplete
        };
    }
}
