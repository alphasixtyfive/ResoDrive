using System.Windows;
using ResoDrive.Windows;

namespace ResoDrive.App;

#pragma warning disable CA1001 // WPF owns this window's lifetime; Closed disposes all owned resources.
public partial class MainWindow
#pragma warning restore CA1001
{
    private const string CacheRecoveryFailureTitle = "Cache recovery could not finish";
    private readonly CacheRecoveryPromptHistory _cacheRecoveryPromptHistory = new();
    private bool _cacheRecoveryActive;

    private MountRow? UnpromptedCacheRecovery() => _model.Mounts.FirstOrDefault(row =>
        row.CanRecoverCacheAndMount && !_cacheRecoveryPromptHistory.HasOffered(row.Id));

    private async Task OfferCacheRecoveryAsync()
    {
        // Show an automatic prompt only when the user is already looking at drives.
        // The notification area provides an explicit entry point in the background.
        if (!IsStartupReady || !CanInteractWithHost || !IsVisible || !IsActive ||
            MountsPage.Visibility != Visibility.Visible || _mountUploadStatusUnavailable ||
            _cacheRecoveryActive || _activeUiActions.Count > 0 || _rcloneMutationBusy || _applicationUpdateBusy || _settingsSaveBusy)
            return;

        if (UnpromptedCacheRecovery() is { } row)
            await ExecuteUiActionAsync(CacheRecoveryFailureTitle, () => ArchiveMountCacheAsync(row));
    }

    private Task OpenCacheRecoveryFromTrayAsync(Guid mountId) => ExecuteUiActionAsync(CacheRecoveryFailureTitle, async () =>
    {
        SelectPage("Mounts");
        RestoreWindow();
        if (_model.Mounts.FirstOrDefault(row => row.Id == mountId && row.CanRecoverCacheAndMount) is { } row)
            await ArchiveMountCacheAsync(row);
    });

    private async Task ArchiveMountCacheAsync(MountRow row)
    {
        var mountAfterRecovery = row.Enabled;
        if (_cacheRecoveryActive || !(mountAfterRecovery ? row.CanRecoverCacheAndMount : row.CanArchiveOfflineCache)) return;
        if (mountAfterRecovery && _rcloneMutationBusy)
            throw new InvalidOperationException("Wait for the rclone component operation to finish before recovering and mounting a drive.");

        _cacheRecoveryActive = true;
        _cacheRecoveryPromptHistory.MarkOffered(row.Id);
        try
        {
            var dialog = CreateCacheRecoveryPrompt(row, mountAfterRecovery);
            dialog.Owner = this;
            dialog.ShowDialog();
            if (dialog.Result != MessageBoxResult.Yes || !CanInteractWithHost) return;

            var response = await HostClient.SendAsync(new HostRequest(
                mountAfterRecovery ? "recover-cache" : "archive-cache", row.Id, Confirmed: true),
                _lifetimeCancellation.Token);
            if (!CanInteractWithHost) return;
            if (!response.Succeeded)
                throw new InvalidOperationException(response.ErrorMessage ?? "ResoDrive could not recover the cache.");

            ApplyTransferStatus(response);
            UpdateTrayStatus();
            if (!mountAfterRecovery && response.Mounts?.Any(mount => mount.MountId == row.Id && mount.CacheArchiveAvailable) == true &&
                ModernMessageBox.Confirm(this, "The saved files are in the cache archive.",
                    "Cache files saved", "Open cache archive", "Close", affirmativeIsDefault: false))
                OpenMountCacheArchive(row);
        }
        finally
        {
            _cacheRecoveryActive = false;
        }
    }

    internal static MessageDialog CreateCacheRecoveryPrompt(MountRow row, bool mountAfterRecovery)
    {
        var reason = string.IsNullOrWhiteSpace(row.ErrorDetail) ? string.Empty : $"{row.ErrorDetail}\n\n";
        var action = mountAfterRecovery
            ? "ResoDrive checks the cache and any process using it. If it can verify the drive, it will retry the mount."
            : "ResoDrive will check the cache and set aside files that need review.";
        return new MessageDialog($"Recover cache for {row.Name}?",
            reason + action + " Files it sets aside stay on this PC. Pending uploads from those files will stop retrying.",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, mountAfterRecovery ? "Recover and mount" : "Set aside cache",
            "Later", affirmativeIsDefault: false);
    }
}
