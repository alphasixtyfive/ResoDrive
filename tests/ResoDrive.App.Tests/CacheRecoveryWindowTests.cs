using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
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
        var dialog = new CacheRecoveryWindow("Shared files",
            "ResoDrive checks the previous drive and its cache before mounting. Pending uploads from files set aside stop retrying.",
            "Recover and mount", (_, _) => Task.FromResult(new CacheRecoveryResult(true, null, "The drive is mounted.")));
        try
        {
            dialog.Show();
            var message = Assert.IsType<TextBlock>(dialog.FindName("GuidanceText"));
            Assert.Contains("Pending uploads", message.Text, StringComparison.Ordinal);
            var close = Assert.IsType<Button>(dialog.FindName("CloseButton"));
            var recover = Assert.IsType<Button>(dialog.FindName("RecoverButton"));
            Assert.True(close.IsDefault);
            Assert.Equal("Recover and mount", recover.Content);
            Assert.False(recover.IsDefault);

            foreach (var scale in new[] { 1d, 1.5d, 2d })
            {
                VisualTreeHelper.SetRootDpi(dialog, new DpiScale(scale, scale));
                dialog.UpdateLayout();
                var root = Assert.IsAssignableFrom<FrameworkElement>(dialog.Content);
                foreach (var button in new[] { close, recover })
                {
                    var bounds = button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize));
                    Assert.True(bounds.Left >= 0 && bounds.Right <= root.ActualWidth && bounds.Bottom <= root.ActualHeight);
                }
                MainWindowUpdateTests.Capture(root, scale, new Size(dialog.Width, root.ActualHeight), "cache-recovery-prompt");
            }
            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(dialog.IsVisible);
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
        var backup = Directory.CreateTempSubdirectory("resodrive-recovery-preview-").FullName;
        File.WriteAllText(Path.Combine(backup, "budget.xlsx"), "disposable example");
        var window = new CacheRecoveryWindow("Shared files", "ResoDrive saves a copy before comparing it with the server.",
            "Back up and recheck", async (progress, token) =>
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
            var files = Assert.IsType<TextBlock>(window.FindName("SavedFilesText"));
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
            Until(() => run.Visibility == Visibility.Collapsed && files.Visibility == Visibility.Visible && close.IsEnabled);
            Assert.True(close.IsEnabled);
            Assert.Equal("Close", close.Content);
            Assert.Equal(Visibility.Visible, open.Visibility);
            Assert.Equal("budget.xlsx", files.Text);
            Assert.Contains(cancel ? "cancelled" : "differs", text.Text, StringComparison.Ordinal);
            if (!cancel) Capture(window, "cache-recovery-review");
        }
        finally
        {
            completion.TrySetResult(new(false, backup, "Recovery stopped."));
            Until(() => !runIsActive(window));
            window.Close();
            File.Delete(Path.Combine(backup, "budget.xlsx"));
            Directory.Delete(backup);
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
