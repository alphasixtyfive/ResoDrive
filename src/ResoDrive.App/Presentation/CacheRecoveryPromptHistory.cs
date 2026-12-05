using ResoDrive.Core.Domain;
using ResoDrive.Windows;

namespace ResoDrive.App;

internal sealed class CacheRecoveryPromptHistory
{
    private readonly HashSet<Guid> _offered = [];
    private readonly HashSet<Guid> _notified = [];

    internal bool HasOffered(Guid mountId) => _offered.Contains(mountId);

    internal void MarkOffered(Guid mountId) => _offered.Add(mountId);

    internal bool TryMarkNotification(Guid mountId) => !_offered.Contains(mountId) && _notified.Add(mountId);

    internal void Observe(HostResponse response)
    {
        if (!response.Succeeded || response.MountStatusTruncated || response.Mounts is null ||
            (_offered.Count == 0 && _notified.Count == 0)) return;

        // An incomplete observation or a retry in flight cannot prove the same incident ended.
        var statuses = response.Mounts.ToDictionary(status => status.MountId);
        bool Resolved(Guid id) => !statuses.TryGetValue(id, out var status) ||
            (!status.CacheRecoverySuggested && !status.UploadRecoveryRequired && !status.UploadStatusStale &&
             !status.UploadStatusChecking && status.Lifecycle is nameof(MountLifecycle.Mounted) or
                 nameof(MountLifecycle.Stopped) or nameof(MountLifecycle.Failed));
        _offered.RemoveWhere(Resolved);
        _notified.RemoveWhere(Resolved);
    }
}
