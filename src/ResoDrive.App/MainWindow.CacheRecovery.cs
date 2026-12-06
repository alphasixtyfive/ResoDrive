using System.IO;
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
            await ExecuteUiActionAsync(CacheRecoveryFailureTitle, () => OpenCacheRecoveryAsync(row));
    }

    private Task OpenCacheRecoveryFromTrayAsync(Guid mountId) => ExecuteUiActionAsync(CacheRecoveryFailureTitle, async () =>
    {
        SelectPage("Mounts");
        RestoreWindow();
        if (_model.Mounts.FirstOrDefault(row => row.Id == mountId && row.CanRecoverCacheAndMount) is { } row)
            await OpenCacheRecoveryAsync(row);
    });

    private Task OpenCacheRecoveryAsync(MountRow row, bool repairMetadata = false)
    {
        if (_cacheRecoveryActive) return Task.CompletedTask;
        CacheRecoveryWindow dialog;
        if (repairMetadata)
        {
            if (!CanInteractWithHost) return Task.CompletedTask;
            var service = new CacheMetadataRecoveryService(_paths, _accountData);
            dialog = CreateCacheRecoveryWindow(row, "Back up and recheck",
                "ResoDrive saves the cached file and its metadata, then compares the file with the server. If they match, rclone refreshes the cache. Close applications using this drive before starting.",
                (progress, token) => service.RecoverAsync(row.Id, progress, token));
        }
        else if (row.CanRecoverCacheAndMount || (!row.Enabled && row.CanArchiveOfflineCache))
        {
            var mountAfterRecovery = row.CanRecoverCacheAndMount;
            if (mountAfterRecovery && _rcloneMutationBusy)
                throw new InvalidOperationException("Wait for the rclone component operation to finish before recovering and mounting a drive.");
            var action = mountAfterRecovery ? "Recover and mount" : "Set aside cache";
            var guidance = mountAfterRecovery
                ? "ResoDrive checks the previous drive session and its cache before retrying the mount."
                : "ResoDrive checks the drive’s cache and saves files that need review.";
            dialog = CreateCacheRecoveryWindow(row, action,
                guidance + " Files set aside stay on this PC. Their pending uploads stop retrying.",
                (progress, token) => RecoverThroughHostAsync(row.Id, mountAfterRecovery, progress, token));
        }
        else if (row.CacheArchiveAvailable)
        {
            var folder = RcloneMountCoordinator.GetCacheArchiveDirectory(_paths, row.Id);
            var savedFolder = Directory.Exists(folder) ? folder : null;
            dialog = new CacheRecoveryWindow(row.Name, string.Empty, string.Empty, null,
                new CacheRecoveryResult(savedFolder is not null, savedFolder,
                    savedFolder is not null ? "These files were saved during cache recovery." : "The saved folder is no longer available."));
        }
        else return Task.CompletedTask;

        _cacheRecoveryActive = true;
        _cacheRecoveryPromptHistory.MarkOffered(row.Id);
        dialog.Owner = this;
        dialog.Closed += (_, _) => _cacheRecoveryActive = false;
        try
        {
            dialog.Show();
        }
        catch
        {
            _cacheRecoveryActive = false;
            throw;
        }
        return Task.CompletedTask;
    }

    private static CacheRecoveryWindow CreateCacheRecoveryWindow(MountRow row, string action, string guidance,
        Func<IProgress<string>, CancellationToken, Task<CacheRecoveryResult>> recover)
    {
        var reason = string.IsNullOrWhiteSpace(row.ErrorDetail) ? string.Empty : $"{row.ErrorDetail}\n\n";
        return new CacheRecoveryWindow(row.Name, reason + guidance, action, recover);
    }

    private async Task<CacheRecoveryResult> RecoverThroughHostAsync(Guid driveId, bool mountAfterRecovery,
        IProgress<string> progress, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var request = new HostRequest(mountAfterRecovery ? "recover-cache" : "archive-cache", driveId, Confirmed: true)
        {
            CacheRecoveryId = Guid.NewGuid(),
        };
        var cancellationSent = false;
        try
        {
            var response = await SendRecoveryRequestAsync(request, deadline.Token).ConfigureAwait(false);
            while (response.CacheRecovery is { } recovery)
            {
                if (recovery.Completed)
                    return new CacheRecoveryResult(recovery.Succeeded, recovery.SavedDirectory, recovery.Message);
                var sendCancellation = cancel.IsCancellationRequested && !cancellationSent;
                cancellationSent |= sendCancellation;
                if (!cancellationSent) progress.Report(recovery.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(350), deadline.Token).ConfigureAwait(false);
                response = await SendRecoveryRequestAsync(request with
                {
                    Command = sendCancellation ? "cancel-cache-recovery" : "cache-recovery-status",
                }, deadline.Token).ConfigureAwait(false);
            }
            return new CacheRecoveryResult(false, null,
                response.ErrorMessage ?? "The background host didn’t return a recovery result. Check the drive and its saved files from drive details.");
        }
        catch (OperationCanceledException) when (!_lifetimeCancellation.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return new CacheRecoveryResult(false, null,
                "ResoDrive is still waiting for the recovery result. Check the drive and its saved files from drive details.");
        }
    }

    private static async Task<HostResponse> SendRecoveryRequestAsync(HostRequest request, CancellationToken token)
    {
        var response = await HostClient.SendAsync(request, token).ConfigureAwait(false);
        if (response.ErrorCode is not ("host.unavailable" or "host.connection_lost" or "host.response_timeout"))
            return response;
        await Task.Delay(TimeSpan.FromMilliseconds(400), token).ConfigureAwait(false);
        // The recovery ID makes a retried confirmation safe if the acknowledgement was lost.
        return await HostClient.SendAsync(request, token).ConfigureAwait(false);
    }
}
