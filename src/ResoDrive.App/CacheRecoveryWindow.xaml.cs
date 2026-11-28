using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using ResoDrive.Windows;

namespace ResoDrive.App;

#pragma warning disable CA1001 // WPF owns the window; Closed disposes the source after any active operation has completed.
public partial class CacheRecoveryWindow : Window
{
    private readonly Func<IProgress<string>, CancellationToken, Task<CacheRecoveryResult>> _recover;
    private readonly CancellationTokenSource _cancellation = new();
    private string? _backupDirectory;
    private bool _running;

    internal CacheRecoveryWindow(string driveName, Func<IProgress<string>, CancellationToken, Task<CacheRecoveryResult>> recover)
    {
        InitializeComponent();
        WindowAppearance.PrepareDialog(this);
        Title = $"{driveName} — Recover cache";
        _recover = recover;
        Closed += (_, _) => _cancellation.Dispose();
    }

    private async void Recover_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        _running = true;
        RecoverButton.IsEnabled = false;
        ProgressText.Visibility = Visibility.Visible;
        ProgressText.Text = "Checking the drive…";
        var progress = new Progress<string>(message => ProgressText.Text = message);
        try
        {
            var result = await Task.Run(() => _recover(progress, _cancellation.Token));
            ProgressText.Text = result.Message;
            _backupDirectory = result.BackupDirectory;
            if (_backupDirectory is not null)
            {
                BackupPathText.Text = _backupDirectory;
                BackupPathText.Visibility = Visibility.Visible;
                BackupButton.Visibility = Visibility.Visible;
            }
            RecoverButton.Visibility = Visibility.Collapsed;
            CloseButton.Content = "Close";
        }
        catch (Exception exception) when (exception is System.IO.IOException or InvalidOperationException or OperationCanceledException)
        {
            ProgressText.Text = "Recovery could not finish. Your cache was left in place. Check the connection and try again.";
            RecoverButton.Visibility = Visibility.Collapsed;
            CloseButton.Content = "Close";
        }
        finally
        {
            _running = false;
            CloseButton.IsEnabled = true;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            _cancellation.Cancel();
            CloseButton.IsEnabled = false;
            ProgressText.Text = "Stopping recovery. Keeping any backup files already created…";
        }
        else Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running)
        {
            _cancellation.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            Close_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void OpenBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_backupDirectory is null) return;
        try { Process.Start(new ProcessStartInfo(_backupDirectory) { UseShellExecute = true }); }
        catch (Exception exception) when (exception is System.IO.IOException or Win32Exception or InvalidOperationException)
        { ProgressText.Text = "The backup folder could not be opened. Its location is shown above."; }
    }
}
