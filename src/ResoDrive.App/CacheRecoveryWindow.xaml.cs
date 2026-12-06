using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using ResoDrive.Windows;

namespace ResoDrive.App;

#pragma warning disable CA1001 // WPF owns the window; Closed disposes the source after any active operation has completed.
public partial class CacheRecoveryWindow : Window
{
    private readonly Func<IProgress<string>, CancellationToken, Task<CacheRecoveryResult>>? _recover;
    private readonly CancellationTokenSource _cancellation = new();
    private string? _backupDirectory;
    private bool _running;

    internal CacheRecoveryWindow(string driveName, string guidance, string action,
        Func<IProgress<string>, CancellationToken, Task<CacheRecoveryResult>>? recover, CacheRecoveryResult? previousResult = null)
    {
        InitializeComponent();
        WindowAppearance.PrepareDialog(this);
        Title = "Drive cache recovery";
        HeadingText.Text = $"Cache recovery for {driveName}";
        GuidanceText.Text = guidance;
        GuidanceText.Visibility = string.IsNullOrWhiteSpace(guidance) ? Visibility.Collapsed : Visibility.Visible;
        RecoverButton.Content = action;
        _recover = recover;
        Closed += (_, _) => _cancellation.Dispose();
        if (previousResult is not null) Loaded += async (_, _) => await ShowResultAsync(previousResult);
    }

    private async void Recover_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _recover is null) return;
        _running = true;
        RecoverButton.IsEnabled = false;
        ProgressText.Visibility = Visibility.Visible;
        ProgressText.Text = "Checking the drive…";
        var progress = new Progress<string>(message => ProgressText.Text = message);
        try
        {
            await ShowResultAsync(await Task.Run(() => _recover(progress, _cancellation.Token)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            await ShowResultAsync(new(false, null, "ResoDrive couldn’t confirm the recovery result. Check the drive and its saved files from drive details."));
        }
        finally
        {
            _running = false;
            CloseButton.IsEnabled = true;
        }
    }

    private async Task ShowResultAsync(CacheRecoveryResult result)
    {
        _backupDirectory = result.BackupDirectory;
        ProgressText.Text = result.Message;
        ProgressText.Visibility = Visibility.Visible;
        GuidanceText.Visibility = Visibility.Collapsed;
        RecoverButton.Visibility = Visibility.Collapsed;
        CloseButton.Content = "Close";
        if (result.BackupDirectory is not { } directory) return;
        BackupPathText.Text = directory;
        BackupPathText.Visibility = Visibility.Visible;
        BackupButton.Visibility = Visibility.Visible;
        var files = await Task.Run(() => ListSavedFiles(directory));
        if (!IsVisible || files.Length == 0) return;
        SavedFilesText.Text = string.Join(Environment.NewLine, files);
        SavedFilesText.Visibility = Visibility.Visible;
    }

    private static string[] ListSavedFiles(string directory)
    {
        try
        {
            var files = Directory.EnumerateFiles(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            }).Take(13).Select(path => Path.GetRelativePath(directory, path)).ToArray();
            return files.Length <= 12 ? files : [.. files.Take(12), "More files are in the saved folder."];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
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
        try { using var explorer = Process.Start(new ProcessStartInfo(_backupDirectory) { UseShellExecute = true }); }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException)
        {
            BackupPathText.Text = $"Couldn’t open the saved folder.\n{_backupDirectory}";
        }
    }
}
