using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ResoDrive.Core.Contracts;
using ResoDrive.Core.Results;
using ResoDrive.Core.Setup;
using ResoDrive.Windows;

namespace ResoDrive.App.Tests;

internal static class SetupWindowInitializationTests
{
    internal static void VerifyWithApplicationResources()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            VerifyDelayedInitialization(closeBeforeCompletion: false);
            VerifyDelayedInitialization(closeBeforeCompletion: true);
            VerifyProfileDrivePreference();
            VerifyProfileSelectionBoundary();
            VerifyManualProfileChoice();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void VerifyManualProfileChoice()
    {
        var paths = new ApplicationPaths(Directory.CreateTempSubdirectory("resodrive-manual-setup-").FullName);
        File.WriteAllText(paths.ProfilesFile, """
            {
              "schemaVersion": 2,
              "profiles": [{
                "id": "default",
                "displayName": "Default",
                "description": "Test profile",
                "defaultRemoteName": "Files",
                "connection": {
                  "type": "webdav",
                  "baseUrl": "https://nextcloud.example.test/",
                  "pathTemplate": "/remote.php/dav/files/{username}",
                  "vendor": "nextcloud"
                }
              }, {
                "id": "vessel",
                "displayName": "Vessel",
                "description": "Secondary test profile",
                "defaultRemoteName": "Vessel",
                "connection": {
                  "type": "webdav",
                  "baseUrl": "https://vessel.example.test/",
                  "pathTemplate": "/remote.php/dav/files/{username}",
                  "vendor": "nextcloud"
                }
              }]
            }
            """);
        var refresh = new WinFspStatusRefresh(_ => Task.FromResult(Result.Success(new PrerequisiteStatus(true, "2.1"))));
        var window = new SetupWindow(paths, false, null, null, refresh);
        var previousRenderMode = RenderOptions.ProcessRenderMode;
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            window.Show();
            var profiles = Control<ComboBox>(window, "ProfileCombo");
            Until(() => profiles.IsEnabled && profiles.Items.Count == 3);
            window.UpdateLayout();
            var type = Control<ComboBox>(window, "ConnectionTypeBox");
            Assert.Equal(0, profiles.SelectedIndex);
            Assert.False(type.IsEnabled);

            ChooseDropdownItem(profiles, 1);
            Assert.False(type.IsEnabled);
            ChooseDropdownItem(profiles, 2);
            Assert.True(type.IsEnabled);

            var server = Control<TextBox>(window, "ServerBox");
            var serverLabel = Control<TextBlock>(window, "ServerLabel");
            Assert.False(server.IsReadOnly);
            Assert.Equal(["Nextcloud", "WebDAV", "SFTP"], type.Items.Cast<string>());
            ChooseDropdownItem(type, 2);
            Assert.Equal("Server address", serverLabel.Text);
            Assert.True(Control<TextBox>(window, "PortBox").IsVisible);
            ChooseDropdownItem(type, 0);
            Assert.Equal("App password", Control<TextBlock>(window, "PasswordLabel").Text);
            ChooseDropdownItem(type, 1);
            Assert.Equal("WebDAV URL", serverLabel.Text);
            Assert.False(Control<TextBox>(window, "PortBox").IsVisible);
            var drives = Control<ComboBox>(window, "DriveBox");
            drives.SelectedIndex = 0;
            Assert.False(window.TryPrepareSetup(out _, out _));
            Assert.Contains("HTTPS server address", Control<TextBlock>(window, "StatusText").Text, StringComparison.Ordinal);
            server.Text = "https://webdav.example.test/dav/";
            Control<TextBox>(window, "UsernameBox").Text = "fixture-user";
            Control<PasswordBox>(window, "PasswordBox").Password = "fixture-password";
            Control<TextBox>(window, "DisplayNameBox").Text = "Manual Files";
            Assert.True(window.TryPrepareSetup(out var catalog, out var request));
            Assert.Equal("manual", request.ProfileId);
            var connection = Assert.IsType<WebDavConnectionDefinition>(Assert.Single(catalog.Profiles).Connection);
            Assert.Equal(WebDavVendor.Other, connection.Vendor);
            Assert.Equal("https://webdav.example.test/", connection.BaseUrl.AbsoluteUri);
            Assert.Equal("/dav/", connection.PathTemplate);
            Assert.Null(window.Result);
            Assert.False(File.Exists(paths.SettingsFile));
        }
        finally
        {
            window.Close();
            RenderOptions.ProcessRenderMode = previousRenderMode;
            File.Delete(paths.ProfilesFile);
            Directory.Delete(paths.Root);
        }
    }

    private static void ChooseDropdownItem(ComboBox combo, int index)
    {
        combo.ApplyTemplate();
        var peer = Assert.IsType<ComboBoxAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(combo));
        var expand = Assert.IsAssignableFrom<IExpandCollapseProvider>(peer.GetPattern(PatternInterface.ExpandCollapse));
        expand.Expand();
        try
        {
            var popup = Assert.IsType<Popup>(combo.Template.FindName("PART_Popup", combo));
            var content = Assert.IsAssignableFrom<FrameworkElement>(popup.Child);
            Until(() => PresentationSource.FromVisual(content) is HwndSource && content.ActualHeight > 0);
            Assert.False(popup.AllowsTransparency);
            Assert.True(content.IsVisible);
            var item = Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromIndex(index));
            Assert.True(item.IsVisible && item.IsEnabled);
            var center = item.TranslatePoint(new Point(item.ActualWidth / 2, item.ActualHeight / 2), content);
            var hit = Assert.IsAssignableFrom<DependencyObject>(content.InputHitTest(center));
            Assert.True(item == hit || item.IsAncestorOf(hit));
            var choices = peer.GetChildren()!
                .Select(child => child.GetPattern(PatternInterface.SelectionItem))
                .OfType<ISelectionItemProvider>().ToArray();
            Assert.Equal(combo.Items.Count, choices.Length);
            choices[index].Select();
            Assert.Equal(index, combo.SelectedIndex);
        }
        finally { expand.Collapse(); }
    }

    private static void VerifyProfileDrivePreference()
    {
        var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), "setup-profile-choice-" + Guid.NewGuid().ToString("N")));
        var window = new SetupWindow(paths, reservedDriveLetters: ['V']);
        try
        {
            var drive = Control<ComboBox>(window, "DriveBox");
            drive.Items.Add('S');
            drive.Items.Add('U');
            ApplyProfile(window, 'U');
            Assert.Equal('U', drive.SelectedItem);
            ApplyProfile(window, 'S');
            Assert.Equal('U', drive.SelectedItem); // Keep an existing available user choice.

            drive.SelectedItem = null;
            drive.Items.Remove('U');
            ApplyProfile(window, 'U');
            Assert.Null(drive.SelectedItem); // Never substitute another letter for an unavailable preference.

            drive.Items.Add('?');
            drive.SelectedItem = '?';
            ApplyProfile(window, 'S');
            Assert.Equal('S', drive.SelectedItem);

            drive.Items.Add('V'); // A stale/injected item must not bypass the reserved catalog.
            drive.SelectedItem = null;
            ApplyProfile(window, 'V');
            Assert.Null(drive.SelectedItem);
            Assert.False(Directory.Exists(paths.Root));
        }
        finally { window.Close(); }
    }

    private static void VerifyProfileSelectionBoundary()
    {
        var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), "setup-profile-boundary-" + Guid.NewGuid().ToString("N")));
        var window = new SetupWindow(paths, reservedDriveLetters: ['V']);
        try
        {
            var drive = Control<ComboBox>(window, "DriveBox");
            drive.Items.Add('S');
            var (profile, choice) = ApplyProfile(window, 'S');
            var profiles = Control<ComboBox>(window, "ProfileCombo");
            profiles.Items.Add(choice);
            profiles.SelectedItem = choice;
            SetField(window, "_catalog", new SetupProfileCatalog([profile], ProfileCatalogSource.UserFile));
            Control<TextBox>(window, "UsernameBox").Text = "fixture-user";
            Control<PasswordBox>(window, "PasswordBox").Password = "fixture-password";
            Control<TextBox>(window, "DisplayNameBox").Text = "Files";
            Assert.False(window.TryPrepareSetup(out _, out _));
            Assert.Contains("finish loading", Control<TextBlock>(window, "StatusText").Text, StringComparison.Ordinal);
            Method(window, "Connect_Click").Invoke(window, [Control<Button>(window, "ConnectButton"), new RoutedEventArgs()]);
            Assert.Null(window.Result);
            Assert.False(Directory.Exists(paths.Root));

            SetField(window, "_prerequisitesReady", true);
            Assert.True(window.TryPrepareSetup(out _, out _));
            profiles.SelectedItem = null;
            Assert.False(window.TryPrepareSetup(out var catalog, out var request));
            Assert.Null(catalog);
            Assert.Null(request);
            Assert.Contains("Choose a connection profile", Control<TextBlock>(window, "StatusText").Text, StringComparison.Ordinal);
            Method(window, "Connect_Click").Invoke(window, [Control<Button>(window, "ConnectButton"), new RoutedEventArgs()]);
            Assert.Null(window.Result);
            Assert.False(Directory.Exists(paths.Root));

            var (_, unrelatedChoice) = ApplyProfile(window, 'S', "Other files");
            profiles.Items.Add(unrelatedChoice);
            profiles.SelectedItem = unrelatedChoice;
            Assert.False(window.TryPrepareSetup(out _, out _));
            Assert.Contains("Choose a connection profile", Control<TextBlock>(window, "StatusText").Text, StringComparison.Ordinal);
            profiles.SelectedItem = choice;
            drive.Items.Add('V');
            drive.SelectedItem = 'V';
            Assert.False(window.TryPrepareSetup(out _, out _));
            Assert.Contains("Choose a free drive letter", Control<TextBlock>(window, "StatusText").Text, StringComparison.Ordinal);
            Method(window, "Connect_Click").Invoke(window, [Control<Button>(window, "ConnectButton"), new RoutedEventArgs()]);
            Assert.Null(window.Result);
            Assert.False(Directory.Exists(paths.Root));
        }
        finally { window.Close(); }
    }

    private static (SetupProfile Profile, object Choice) ApplyProfile(SetupWindow window, char preferred, string displayName = "Files")
    {
        var profile = new SetupProfile
        {
            Id = "files", DisplayName = displayName, Description = "Fixture profile", RemoteName = "Files",
            Connection = new WebDavConnectionDefinition
            {
                BaseUrl = new Uri("https://example.test/"), PathTemplate = "/dav/{username}", Vendor = WebDavVendor.Other,
            },
            DefaultDriveLetter = preferred,
        };
        var choiceType = typeof(SetupWindow).GetNestedType("SetupChoice", BindingFlags.NonPublic)!;
        var choice = choiceType.GetConstructor([typeof(string), typeof(string), typeof(SetupProfile)])!
            .Invoke([profile.DisplayName, profile.Description, profile]);
        Method(window, "ApplyChoice").Invoke(window, [choice]);
        return (profile, choice);
    }

    private static void VerifyDelayedInitialization(bool closeBeforeCompletion)
    {
        var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), "setup-initialization-" + Guid.NewGuid().ToString("N")));
        var inspection = new TaskCompletionSource<OperationResult<PrerequisiteStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspecting = false;
        var refresh = new WinFspStatusRefresh(_ => { inspecting = true; return inspection.Task; });
        var window = new SetupWindow(paths, false, null, null, refresh);
        window.Loaded -= Method(window, "SetupWindow_Loaded").CreateDelegate<RoutedEventHandler>(window);
        try
        {
            var form = Control<ScrollViewer>(window, "SetupScrollViewer");
            var cancel = Control<Button>(window, "CancelButton");
            var submit = Control<Button>(window, "ConnectButton");
            Assert.False(form.IsEnabled);
            Assert.False(submit.IsEnabled);
            Assert.True(cancel.IsEnabled);
            window.Show();
            var lifetime = (CancellationTokenSource)typeof(SetupWindow)
                .GetField("_lifetimeCancellation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var initialize = (Task)Method(window, "InitializeAsync").Invoke(window, [lifetime.Token])!;
            Until(() => inspecting);
            Assert.False(initialize.IsCompleted);
            Assert.False(form.IsEnabled);
            Assert.False(Control<TextBox>(window, "UsernameBox").IsEnabled);
            Assert.False(submit.IsEnabled);
            Assert.True(cancel.IsEnabled);

            if (!closeBeforeCompletion)
                MainWindowUpdateTests.VerifyEditorLayout(window, "SetupScrollViewer", "ConnectButton", "setup-loading");
            if (closeBeforeCompletion) window.Close();
            inspection.SetResult(Result.Success(new PrerequisiteStatus(true, "2.1")));
            Until(() => initialize.IsCompleted);
            initialize.GetAwaiter().GetResult();
            if (closeBeforeCompletion)
            {
                Assert.False(window.IsLoaded);
                Assert.False(form.IsEnabled);
                Assert.False(submit.IsEnabled);
                Assert.False((bool)typeof(SetupWindow)
                    .GetField("_prerequisitesReady", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!);
            }
            else
            {
                Assert.True(form.IsEnabled);
                Assert.True(Control<TextBox>(window, "UsernameBox").IsEnabled);
                Assert.Equal(Control<ComboBox>(window, "DriveBox").Items.Count > 0, submit.IsEnabled);
                Assert.Contains("2.1 is installed", Control<TextBlock>(window, "WinFspText").Text, StringComparison.Ordinal);
                MainWindowUpdateTests.VerifyEditorLayout(window, "SetupScrollViewer", "ConnectButton", "setup-ready");
            }
            Assert.False(Directory.Exists(paths.Root));
        }
        finally
        {
            inspection.TrySetResult(Result.Success(new PrerequisiteStatus(true, "2.1")));
            window.Close();
        }
    }

    private static void Until(Func<bool> completed)
    {
        var deadline = DateTime.UtcNow.AddSeconds(7);
        while (!completed() && DateTime.UtcNow < deadline)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(5);
        }
        Assert.True(completed());
    }

    private static MethodInfo Method(object target, string name) => target.GetType()
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void SetField(SetupWindow window, string name, object value) => typeof(SetupWindow)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
    private static T Control<T>(Window window, string name) where T : class => Assert.IsType<T>(window.FindName(name));
}
