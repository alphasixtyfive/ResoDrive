using ResoDrive.Host;
using ResoDrive.Windows;
using System.Diagnostics;
using System.IO;
using System.Windows.Interop;
using System.Windows.Media;

namespace ResoDrive.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var profileImport = args.Length > 0 && args[0].Equals("--install-profiles", StringComparison.OrdinalIgnoreCase);
        if (profileImport && args.Length != 2) return 2;
        if (args.Length == 2 && args[0] == DirectoryMigrationStartup.CleanupArgument)
            return int.TryParse(args[1], out var migrationParent)
                ? DirectoryMigrationStartup.CleanupHelperAsync(migrationParent).GetAwaiter().GetResult() : 2;
        if (args.Length == 1 && args[0] == "--inspect-installation")
        {
            Console.Out.WriteLine(System.Text.Json.JsonSerializer.Serialize(InstalledApplicationLocator.GetInstallationDirectories()));
            return 0;
        }
        if (args.Length is 1 or 2 && args[0].EndsWith("install-migration", StringComparison.Ordinal))
        {
            try
            {
                switch (args[0])
                {
                    case "--stage-install-migration" when args.Length == 2: InstallerDirectoryMigration.Stage(args[1]); return 0;
                    case "--apply-install-migration": InstallerDirectoryMigration.Apply(); return 0;
                    case "--rollback-install-migration": InstallerDirectoryMigration.Rollback(); return 0;
                    case "--commit-install-migration": InstallerDirectoryMigration.Commit(); return 0;
                    case "--cleanup-install-migration": InstallerDirectoryMigration.CleanupAsync(CancellationToken.None).GetAwaiter().GetResult(); return 0;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
                System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or System.Text.Json.JsonException)
            {
                // Diagnostic output belongs to the installation journal, never a
                // default user-data folder that could recreate a migrated root.
                InstallerDirectoryMigration.RecordFailure(args[0], exception);
                return 1;
            }
        }
        if (args.Length == 1 && args[0] == DirectoryMigrationStartup.CompletionArgument)
            return DirectoryMigrationStartup.CompleteAsync().GetAwaiter().GetResult();
        if (args.Length == 1 && args[0] == "--migrate-user-data")
            return DirectoryMigrationStartup.MigrateWithoutLaunchingAsync().GetAwaiter().GetResult();

        if (args.Length is 3 or 4 && (args[0].Equals("--prepare-install", StringComparison.OrdinalIgnoreCase) ||
            args[0].Equals("--prepare-registered-install", StringComparison.OrdinalIgnoreCase)))
        {
            if (args.Length == 4)
            {
                if (!Path.IsPathFullyQualified(args[3]))
                    return 2;
                Environment.SetEnvironmentVariable("RDRIVE_DATA_DIR", InstallationDirectories.PreparationDataRoot(Path.GetFullPath(args[3])));
            }
            return InstallerPreparation.Run(args[1], int.TryParse(args[2], out var uiLevel) && uiLevel >= 3,
                includeRegisteredInstallation: args[0].Equals("--prepare-registered-install", StringComparison.OrdinalIgnoreCase));
        }

        if (ApplicationUpdateHandoff.TryParseCompletionRequest(args, out var completionRequest))
        {
            return ApplicationUpdateHandoff.CompleteAsync(completionRequest)
                .GetAwaiter().GetResult();
        }
        if (args.Length > 0 &&
            args[0].Equals(ApplicationUpdateHandoff.CompleteArgument, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (args.Length == 1 &&
            args[0].Equals("--prepare-update", StringComparison.OrdinalIgnoreCase))
        {
            return PrepareForUpdateAsync().GetAwaiter().GetResult();
        }

        if (args.Length == 1 &&
            args[0].Equals("--unregister-autostart", StringComparison.OrdinalIgnoreCase))
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath))
                return 1;
            var result = new ScheduledTaskAutostartService(executablePath)
                .SetEnabledAsync(false)
                .GetAwaiter().GetResult();
            return result.Succeeded ? 0 : 1;
        }

        var configuredDataRoot = Environment.GetEnvironmentVariable("RDRIVE_DATA_DIR");
        if (ReportUpdateInProgress(args, profileImport)) return 1;

        try
        {
            if (Environment.ProcessPath is { } current && InstallationDirectories.SamePath(current, InstallationDirectories.LegacyExecutable))
                return LegacyInstallationBridge.Run(args);
            DirectoryMigrationStartup.EnsureReady();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or TimeoutException or System.Text.Json.JsonException)
        {
            // No normal app/host startup, diagnostics or folder creation until the
            // migration succeeds. Preserve the original root on any preflight error.
            DirectoryMigrationStartup.RecordHandoffFailure(exception);
            if (!profileImport && !args.Contains("--host", StringComparer.OrdinalIgnoreCase))
                System.Windows.MessageBox.Show(exception.Message, "ResoDrive migration needs attention", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return 1;
        }

        if (!string.Equals(configuredDataRoot, Environment.GetEnvironmentVariable("RDRIVE_DATA_DIR"), StringComparison.OrdinalIgnoreCase) &&
            ReportUpdateInProgress(args, profileImport)) return 1;

        if (profileImport)
        {
            if (DirectoryMigrationStartup.PendingHandoff) return 1;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                var imported = new ProfileCatalogInstaller(new ApplicationPaths()).InstallAsync(args[1], deadline.Token)
                    .GetAwaiter().GetResult();
                return imported.Succeeded ? imported.Value ? 10 : 0 : 1;
            }
            catch (OperationCanceledException) { return 1; }
        }

        if (args.Any(argument => argument.Equals("--host", StringComparison.OrdinalIgnoreCase)))
        {
            if (DirectoryMigrationStartup.PendingHandoff) return 1;
            HostApplication.RunAsync(args).GetAwaiter().GetResult();
            return 0;
        }

        if (args.Length == 1 && args[0].Equals("password", StringComparison.OrdinalIgnoreCase))
        {
            var password = new DpapiSecretStore(new ApplicationPaths())
                .LoadAsync()
                .GetAwaiter()
                .GetResult();
            Console.Out.WriteLine(password);
            return 0;
        }

        if (args.Length == 2 && args[0].Equals("password-file", StringComparison.OrdinalIgnoreCase))
        {
            var paths = new ApplicationPaths();
            var candidate = Path.GetFullPath(args[1]);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root));
            if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !candidate.EndsWith(".setup-secret", StringComparison.Ordinal) ||
                !File.Exists(candidate) ||
                File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                return 2;
            var password = new DpapiSecretStore(paths)
                .LoadProtectedFileAsync(candidate)
                .GetAwaiter()
                .GetResult();
            Console.Out.WriteLine(password);
            return 0;
        }

        try
        {
            UiDiagnosticLog.Current.StartSession();
            // Keep the desktop UI off the hardware rendering path. A display
            // reset can invalidate WPF's render thread while the host is healthy.
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            var application = new App();
            application.InitializeComponent();
            return application.Run();
        }
        catch (Exception exception)
        {
            var errorId = UiDiagnosticLog.ReportException("startup.fatal", exception);
            try
            {
                System.Windows.MessageBox.Show(
                    $"{ProductInfo.Name} could not start.\n\n{exception.Message}\n\nError ID: {errorId}",
                    $"{ProductInfo.Name} startup error",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
            catch (Exception dialogException)
            {
                UiDiagnosticLog.ReportException("startup.error_dialog_failed", dialogException);
            }
            return 1;
        }
    }

    internal static void TryStartHostEarly()
    {
        if (DirectoryMigrationStartup.PendingHandoff) return;
        try
        {
            var paths = new ApplicationPaths();
            var executablePath = Environment.ProcessPath;
            if ((!File.Exists(paths.SettingsFile) && !File.Exists(paths.RemoteWipeStateFile)) || string.IsNullOrWhiteSpace(executablePath))
                return;

            using var process = Process.Start(new ProcessStartInfo(executablePath, "--host")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            });
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException or
                System.ComponentModel.Win32Exception)
        {
            // MainWindow.EnsureHostAsync performs the observable retry and reports failure.
        }
    }

    private static bool ReportUpdateInProgress(string[] args, bool profileImport)
    {
        if (!ApplicationUpdateHandoff.IsInstallationInProgress(new ApplicationPaths().Updates)) return false;
        if (!profileImport && !args.Contains("--host", StringComparer.OrdinalIgnoreCase) &&
            !args.Any(AutostartCommand.IsBackgroundArgument))
        {
            System.Windows.MessageBox.Show(ApplicationUpdateHandoff.InstallationInProgressMessage,
                "ResoDrive update", System.Windows.MessageBoxButton.OK);
        }
        return true;
    }

    private static async Task<int> PrepareForUpdateAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await HostClient.SendAsync(
                new HostRequest("shutdown", Confirmed: true),
                timeout.Token).ConfigureAwait(false);
            if (response.ErrorCode is "host.unavailable" or "host.different_installation")
                return 0;
            if (!response.Succeeded)
                return 1;

            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token).ConfigureAwait(false);
                var status = await HostClient.SendAsync(
                    new HostRequest("status"),
                    TimeSpan.FromSeconds(1),
                    timeout.Token).ConfigureAwait(false);
                if (status.ErrorCode == "host.unavailable")
                    return 0;
                if (!status.Succeeded && status.ErrorCode != "host.response_timeout")
                    return 1;
            }
        }
        catch (OperationCanceledException)
        {
            return 1;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return 1;
        }
    }
}
