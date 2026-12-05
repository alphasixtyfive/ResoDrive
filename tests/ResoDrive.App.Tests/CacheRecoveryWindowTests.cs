using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ResoDrive.Core.Settings;
using ResoDrive.Windows;

namespace ResoDrive.App.Tests;

internal static class CacheRecoveryWindowTests
{
    internal static void VerifyWithApplicationResources()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            Verify(cancel: false);
            Verify(cancel: true);
            VerifyMountPrompt();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void VerifyMountPrompt()
    {
        var driveId = Guid.NewGuid();
        var settings = new MountSettings { Id = driveId, DisplayName = "Shared files", RemoteName = "test" };
        var status = new HostMountStatus(driveId, "Failed", "The earlier cache needs review.")
        {
            UploadRecoveryRequired = true,
            CacheRecoverySuggested = true
        };
        var dialog = MainWindow.CreateCacheRecoveryPrompt(new MountRow(settings, status), mountAfterRecovery: true);
        try
        {
            dialog.Show();
            var message = Assert.IsType<TextBlock>(dialog.FindName("MessageText"));
            Assert.Contains("If it can verify the drive, it will retry the mount.", message.Text, StringComparison.Ordinal);
            Assert.Contains("Pending uploads", message.Text, StringComparison.Ordinal);
            var panel = Assert.IsAssignableFrom<Panel>(dialog.FindName("ButtonsPanel"));
            var buttons = panel.Children.OfType<Button>().ToArray();
            Assert.Collection(buttons, later =>
            {
                Assert.Equal("Later", later.Content);
                Assert.True(later.IsDefault);
            }, recover =>
            {
                Assert.Equal("Recover and mount", recover.Content);
                Assert.False(recover.IsDefault);
            });

            foreach (var scale in new[] { 1d, 1.5d, 2d })
            {
                VisualTreeHelper.SetRootDpi(dialog, new DpiScale(scale, scale));
                dialog.UpdateLayout();
                var root = Assert.IsAssignableFrom<FrameworkElement>(dialog.Content);
                foreach (var button in buttons)
                {
                    var bounds = button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize));
                    Assert.True(bounds.Left >= 0 && bounds.Right <= root.ActualWidth && bounds.Bottom <= root.ActualHeight);
                }
                MainWindowUpdateTests.Capture(root, scale, new Size(dialog.Width, root.ActualHeight), "cache-recovery-prompt");
            }
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(MessageBoxResult.No, dialog.Result);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    private static void Verify(bool cancel)
    {
        var completion = new TaskCompletionSource<CacheRecoveryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        var cancelled = false;
        var backup = Path.Combine(Path.GetTempPath(), "ResoDrive-Recovery", "disposable-preview");
        var window = new CacheRecoveryWindow("Shared files", async (progress, token) =>
        {
            progress.Report("Comparing the cached file with the server…");
            using var registration = token.Register(() =>
            {
                cancelled = true;
                completion.TrySetResult(new(false, backup, "Recovery was cancelled. Your backup was kept."));
            });
            started = true;
            return await completion.Task;
        });
        try
        {
            window.Show();
            var run = Assert.IsType<Button>(window.FindName("RecoverButton"));
            var close = Assert.IsType<Button>(window.FindName("CloseButton"));
            var open = Assert.IsType<Button>(window.FindName("BackupButton"));
            var text = Assert.IsType<TextBlock>(window.FindName("ProgressText"));
            if (!cancel) Capture(window, "cache-recovery-ready");
            run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(() => started);
            Assert.False(run.IsEnabled);
            Assert.Equal(Visibility.Collapsed, open.Visibility);
            if (cancel)
            {
                close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Until(() => cancelled);
            }
            else
            {
                completion.SetResult(new(false, backup,
                    "The cached file differs from the server. Both copies were saved for review; the cache was left unchanged."));
            }
            Until(() => run.Visibility == Visibility.Collapsed);
            Assert.True(close.IsEnabled);
            Assert.Equal("Close", close.Content);
            Assert.Equal(Visibility.Visible, open.Visibility);
            Assert.Contains(cancel ? "cancelled" : "differs", text.Text, StringComparison.Ordinal);
            if (!cancel) Capture(window, "cache-recovery-review");
        }
        finally
        {
            completion.TrySetResult(new(false, backup, "Recovery stopped."));
            Until(() => !runIsActive(window));
            window.Close();
        }
    }

    private static bool runIsActive(CacheRecoveryWindow window) =>
        Assert.IsType<Button>(window.FindName("RecoverButton")) is { IsEnabled: false, Visibility: Visibility.Visible };

    private static void Capture(CacheRecoveryWindow window, string prefix)
    {
        foreach (var scale in new[] { 1d, 1.5d, 2d })
        {
            VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
            window.UpdateLayout();
            var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
            foreach (var name in new[] { "RecoverButton", "CloseButton", "BackupButton" })
            {
                var button = Assert.IsType<Button>(window.FindName(name));
                if (button.Visibility != Visibility.Visible) continue;
                var bounds = button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize));
                Assert.True(bounds.Left >= 0 && bounds.Right <= root.ActualWidth && bounds.Bottom <= root.ActualHeight);
            }
            MainWindowUpdateTests.Capture(root, scale, new Size(window.Width, root.ActualHeight), prefix);
        }
    }

    private static void Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < deadline)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        Assert.True(done());
    }
}
