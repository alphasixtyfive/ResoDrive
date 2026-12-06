using System.Diagnostics;
using System.IO;
using System.Windows;
using ResoDrive.Windows;

namespace ResoDrive.App;

public partial class MainWindow
{
    private Task<HostResponse> EnsureHostAsync()
    {
        return _hostConnection.EnsureAsync(
            (timeout, token) => HostClient.SendAsync(new HostRequest("status"), timeout, token),
            LaunchHost);
    }

    private static HostResponse? LaunchHost()
    {
        var hostPath = CurrentExecutablePath;
        if (!File.Exists(hostPath))
            return new HostResponse(
                false,
                "host.not_found",
                $"{ProductInfo.Name} was not found at '{hostPath}'."
            );
        using var hostProcess = Process.Start(new ProcessStartInfo(hostPath, "--host")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        }) ?? throw new InvalidOperationException("The background host could not be started.");
        return null;
    }

    private bool CanInteractWithHost => !IsClosing && !_settingsClosing &&
        !_exitRequested && !_exitChecking && !_hostConnection.IsSuspended;

    private async Task RefreshStatusAsync()
    {
        if (CloseForRemoteWipe()) return;
        if (_refreshing || !CanInteractWithHost)
            return;
        _refreshing = true;
        try
        {
            var response = await HostClient.SendAsync(new HostRequest("status"), _lifetimeCancellation.Token);
            if (!CanInteractWithHost) return;
            if (HostStatusPresentation.HasUsableMountStatus(response))
            {
                if (_hostUnavailableReported)
                {
                    _model.AddLogEntry("Background host connected", "Status updates resumed", LogSeverity.Success);
                    _hostUnavailableReported = false;
                }
                ShowHostConnected();
                ApplyTransferStatus(response);
                UpdateTrayStatus();
            }
            else
            {
                _model.ApplyHostUnavailable();
                MarkTransfersUnavailable();
                UpdateTrayStatus();
                var detail = response.InitializationErrorMessage ?? response.ErrorMessage;
                if (!_hostUnavailableReported)
                {
                    _model.AddLogEntry(
                        "Status delayed",
                        detail ?? "Host unavailable",
                        LogSeverity.Error
                    );
                    _hostUnavailableReported = true;
                }
                var automaticRetry = CanRetryHost(response);
                ShowHostInterrupted(detail, automaticRetry);
                if (automaticRetry)
                    await TryRecoverHostAsync();
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task TryRecoverHostAsync(bool userInitiated = false)
    {
        if (_hostRecoveryBusy || !CanInteractWithHost)
            return;
        if (userInitiated) _hostConnection.ResetRecoveryBackoff();
        if (!_hostConnection.ShouldAttemptRecovery) return;

        _hostRecoveryBusy = true;
        var recoveryToken = _hostConnection.Token;
        try
        {
            var response = await EnsureHostAsync();
            if (!CanInteractWithHost) return;
            if (response.InitializationErrorCode is not null)
            {
                // The pipe is alive, but its first settings load failed. Retry that
                // load instead of launching a second host or sending a mount request.
                var reload = await HostClient.SendAsync(
                    new HostRequest("reload"), recoveryToken);
                response = reload.Succeeded
                    ? await HostClient.SendAsync(
                        new HostRequest("status"), recoveryToken)
                    : reload;
            }
            if (!CanInteractWithHost) return;
            if (HostStatusPresentation.HasUsableMountStatus(response))
            {
                ApplyTransferStatus(response);
                UpdateTrayStatus();
                if (_hostUnavailableReported)
                    _model.AddLogEntry("Background host connected", "Status updates resumed", LogSeverity.Success);
                _hostUnavailableReported = false;
                ShowHostConnected();
                return;
            }

            _hostConnection.RecordRecoveryFailure();
            ShowHostInterrupted(response.InitializationErrorMessage ?? response.ErrorMessage, CanRetryHost(response));
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _hostConnection.RecordRecoveryFailure();
            ShowHostInterrupted(exception.Message, automaticRetry: true);
        }
        finally
        {
            _hostRecoveryBusy = false;
        }
    }

    private void ShowHostConnected()
    {
        _hostConnection.ResetRecoveryBackoff();
        HostRecoveryBanner.Visibility = Visibility.Collapsed;
        HostRetryButton.Visibility = Visibility.Collapsed;
    }

    private static bool CanRetryHost(HostResponse response) =>
        response.InitializationErrorCode is not null ||
        response.ErrorCode is "host.unavailable" or "host.connection_lost" or "host.response_timeout";

    private void ShowHostInterrupted(string? detail, bool automaticRetry)
    {
        HostRecoveryBanner.Visibility = Visibility.Visible;
        HostRetryButton.Visibility = Visibility.Visible;
        SetLiveText(HostRecoveryText, automaticRetry
            ? $"Connection interrupted. ResoDrive will keep trying.{FormatHostDetail(detail)}"
            : $"Connection interrupted.{FormatHostDetail(detail)}");
    }

    private static string FormatHostDetail(string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? string.Empty : $"  {DisplayFormatting.StatusText(detail.Trim())}";

    private async void RetryHost_Click(object sender, RoutedEventArgs e) =>
        await ExecuteUiActionAsync(
            "Host recovery failed",
            () => TryRecoverHostAsync(userInitiated: true));
}
