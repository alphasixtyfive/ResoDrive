using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using ResoDrive.Windows;

namespace ResoDrive.App;

internal sealed record ApplicationUpdateCompletionRequest(
    string Version,
    string InstallerPath,
    string SourceExecutablePath,
    string InstalledExecutablePath,
    string OutcomePath,
    string ExpectedSha256,
    int ParentProcessId);

internal sealed record ApplicationUpdateOutcome(
    string Version,
    string Status,
    int? InstallerExitCode,
    string Message,
    bool RelaunchAcknowledged,
    bool Finalized,
    DateTimeOffset RecordedAtUtc);

internal interface IApplicationUpdateRuntime
{
    Task WaitForParentExitAsync(int processId, CancellationToken cancellationToken);
    Task PrepareForInstallerAsync(string installationDirectory, CancellationToken cancellationToken);
    Task<int> RunInstallerAsync(
        string installerPath,
        string expectedSha256,
        CancellationToken cancellationToken);
    bool StartApplication(string executablePath);
    bool RequestReady(string activationScope, TimeSpan timeout);
    string? ResolveInstalledApplication(string version) => null;
}

internal static class ApplicationUpdateHandoff
{
    internal const string CompleteArgument = "--complete-update";
    internal const string OutcomeFileName = "application-update-result.json";
    internal const string InstallationInProgressMessage = "ResoDrive is being updated. Open it after Windows Installer finishes.";
    private const string HandoffDirectoryEnvironmentVariable = "RDRIVE_UPDATE_HANDOFF_DIR";
    private const string InstallationLockFileName = "application-update.lock";
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int ErrorEaListInconsistent = 255;
    private const int ErrorCancelled = 1223;
    private const string InstallerElevationFailureMessage =
        "Windows reported an error starting the installer with administrator rights (error 255, 0x800700FF). " +
        "Ask a Windows administrator to retry the installation and check Windows elevation if the error returns. " +
        "ResoDrive was not updated.";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static bool IsInstallationInProgress(string updatesDirectory)
    {
        try
        {
            using var probe = File.Open(Path.Combine(updatesDirectory, InstallationLockFileName), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException exception)
        {
            return exception.HResult == SharingViolation;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static Process? OpenHostForShutdown(HostResponse uploads)
    {
        if (!uploads.Succeeded) return null;
        if (uploads.HostProcessId is not int processId || processId <= 0)
            throw new InvalidOperationException("The background host could not be identified.");
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
            _ = process.SafeHandle; // Retain the host before requesting shutdown; do not reopen a recycled PID.
            return process;
        }
        catch (ArgumentException) { process?.Dispose(); return null; }
        catch { process?.Dispose(); throw; }
    }

    internal static async Task WaitForHostShutdownAsync(Process? host, HostResponse shutdown, CancellationToken cancellationToken)
    {
        // Keep the UI and its stopping progress visible until the authenticated
        // host exits. Otherwise the copied helper can find its mutex while its
        // pipe is already closed and spend 15 seconds trying another shutdown.
        if (!shutdown.Succeeded || host is null || shutdown.HostProcessId != host.Id)
            throw new InvalidOperationException("The background host did not acknowledge a verifiable shutdown.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await host.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("ResoDrive is still stopping background work. Let it finish and try the update again.");
        }
    }

    internal static async Task StartAsync(
        string version,
        string installerPath,
        string updatesDirectory,
        string sourceExecutablePath,
        string installedExecutablePath,
        string expectedSha256,
        Func<ProcessStartInfo, string, IDisposable?>? startHelper = null,
        TimeSpan? readinessTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(installerPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(updatesDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceExecutablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(installedExecutablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256);

        var sourceExecutable = Path.GetFullPath(sourceExecutablePath);
        var installedExecutable = Path.GetFullPath(installedExecutablePath);
        var installer = Path.GetFullPath(installerPath);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesDirectory));
        var expectedExecutableName = typeof(Program).Assembly.GetName().Name + ".exe";
        if (!Version.TryParse(version, out var parsedVersion) || parsedVersion.Build < 0 ||
            parsedVersion.Revision >= 0 || parsedVersion.ToString(3) != version ||
            !IsExpectedInstallerPath(installer, directory, version) ||
            !Path.GetFileName(sourceExecutable).Equals(
                expectedExecutableName,
                StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(installedExecutable).Equals(
                expectedExecutableName,
                StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(sourceExecutable)!.Equals(
                directory,
                StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(installedExecutable)!.Equals(
                directory,
                StringComparison.OrdinalIgnoreCase) ||
            !IsSha256(expectedSha256))
        {
            throw new InvalidOperationException("The update handoff paths are invalid.");
        }
        if (!File.Exists(sourceExecutable) || !File.Exists(installer))
            throw new FileNotFoundException("The update handoff files are no longer available.");
        if (IsInstallationInProgress(directory))
            throw new InvalidOperationException(InstallationInProgressMessage);

        Directory.CreateDirectory(directory);
        var helperPath = Path.Combine(directory, "resodrive-update-helper.exe");
        var outcomePath = Path.Combine(directory, OutcomeFileName);
        File.Copy(sourceExecutable, helperPath, overwrite: true);
        WriteOutcome(outcomePath, new ApplicationUpdateOutcome(
            version,
            "pending",
            null,
            "Waiting for Windows Installer.",
            false,
            false,
            DateTimeOffset.UtcNow));

        var startInfo = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = directory,
        };
        startInfo.ArgumentList.Add(CompleteArgument);
        startInfo.ArgumentList.Add(version);
        startInfo.ArgumentList.Add(installer);
        startInfo.ArgumentList.Add(sourceExecutable);
        startInfo.ArgumentList.Add(installedExecutable);
        startInfo.ArgumentList.Add(outcomePath);
        startInfo.ArgumentList.Add(expectedSha256.ToUpperInvariant());
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.Environment[HandoffDirectoryEnvironmentVariable] = directory;
        var readinessName = "ResoDrive.UpdateReady." + Guid.NewGuid().ToString("N");
        using var readiness = CurrentUserPipe.CreateServer(readinessName);
        startInfo.Environment[UpdateHelperReadiness.EnvironmentVariable] = readinessName;
        try
        {
            using var helper = (startHelper ?? CetCompatibility.StartInstalledHelper)(startInfo, sourceExecutable);
            if (helper is null)
                throw new InvalidOperationException("The update handoff process could not be started.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(readinessTimeout ?? UpdateHelperReadiness.Timeout);
            try { await UpdateHelperReadiness.AcceptAsync(readiness, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The update helper did not become ready. ResoDrive remains open. Check Windows Security for a blocked file, or retry the update.");
            }
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            // The original window is still alive. A refused process launch must
            // not leave a pending receipt that suggests an installer is running.
            TryWriteOutcome(outcomePath, new ApplicationUpdateOutcome(version, "failed", null,
                "The update helper could not start. " + DescribeLaunchFailure(exception),
                false, true, DateTimeOffset.UtcNow));
            throw;
        }
    }

    internal static bool TryParseCompletionRequest(
        IReadOnlyList<string> arguments,
        out ApplicationUpdateCompletionRequest request) =>
        TryParseCompletionRequest(
            arguments,
            Environment.ProcessPath,
            Environment.GetEnvironmentVariable(HandoffDirectoryEnvironmentVariable) ??
                new ApplicationPaths().Updates,
            out request);

    internal static bool TryParseCompletionRequest(
        IReadOnlyList<string> arguments,
        string? helperExecutablePath,
        string trustedUpdatesDirectory,
        out ApplicationUpdateCompletionRequest request)
    {
        request = null!;
        if (arguments.Count != 8 ||
            !arguments[0].Equals(CompleteArgument, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(arguments[1]) ||
            !IsSha256(arguments[6]) ||
            !int.TryParse(arguments[7], NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
            processId <= 0)
        {
            return false;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(helperExecutablePath))
                return false;
            var helperPath = Path.GetFullPath(helperExecutablePath);
            var updatesDirectory = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(trustedUpdatesDirectory));
            if (!Path.GetFileName(helperPath).Equals(
                    "resodrive-update-helper.exe",
                    StringComparison.OrdinalIgnoreCase) ||
                !Path.GetDirectoryName(helperPath)!.Equals(
                    updatesDirectory,
                    StringComparison.OrdinalIgnoreCase) ||
                !Version.TryParse(arguments[1], out var version) ||
                version.Build < 0 || version.Revision >= 0 ||
                version.ToString(3) != arguments[1])
            {
                return false;
            }

            var installerPath = Path.GetFullPath(arguments[2]);
            var sourceExecutablePath = Path.GetFullPath(arguments[3]);
            var installedExecutablePath = Path.GetFullPath(arguments[4]);
            var outcomePath = Path.GetFullPath(arguments[5]);
            var expectedOutcomePath = Path.Combine(updatesDirectory, OutcomeFileName);
            var expectedExecutableName = typeof(Program).Assembly.GetName().Name + ".exe";
            if (!IsExpectedInstallerPath(installerPath, updatesDirectory, arguments[1]) ||
                !outcomePath.Equals(expectedOutcomePath, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(sourceExecutablePath).Equals(
                    expectedExecutableName,
                    StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(installedExecutablePath).Equals(
                    expectedExecutableName,
                    StringComparison.OrdinalIgnoreCase) ||
                Path.GetDirectoryName(sourceExecutablePath)!.Equals(
                    updatesDirectory,
                    StringComparison.OrdinalIgnoreCase) ||
                Path.GetDirectoryName(installedExecutablePath)!.Equals(
                    updatesDirectory,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            request = new ApplicationUpdateCompletionRequest(
                arguments[1],
                installerPath,
                sourceExecutablePath,
                installedExecutablePath,
                outcomePath,
                arguments[6].ToUpperInvariant(),
                processId);
            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static async Task<int> CompleteAsync(
        ApplicationUpdateCompletionRequest request,
        IApplicationUpdateRuntime? runtime = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        FileStream updateLock;
        try
        {
            // Hold the lease before acknowledging readiness so a manual startup
            // cannot reopen drives while the installer waits for approval.
            var directory = Path.GetDirectoryName(request.OutcomePath)!;
            updateLock = File.Open(Path.Combine(directory, InstallationLockFileName), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 1;
        }
        using var installationLock = updateLock;

        if (runtime is null && Environment.GetEnvironmentVariable(UpdateHelperReadiness.EnvironmentVariable) is { Length: > 0 } pipeName)
        {
            Environment.SetEnvironmentVariable(UpdateHelperReadiness.EnvironmentVariable, null);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(UpdateHelperReadiness.Timeout);
                await UpdateHelperReadiness.SignalAsync(pipeName, request.ParentProcessId, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException or Win32Exception)
            {
                // The parent owns the failure receipt. A late helper must not
                // overwrite it, prepare an installation, or wait for a later exit.
                return 1;
            }
        }
        runtime ??= new ApplicationUpdateRuntime();
        await runtime.WaitForParentExitAsync(request.ParentProcessId, cancellationToken)
            .ConfigureAwait(false);

        var status = "failed";
        var installStartedAtUtc = DateTimeOffset.UtcNow;
        int? installerExitCode = null;
        var message = "Windows Installer did not complete the ResoDrive update.";
        var prepared = false;
        try
        {
            // The helper still runs as the original Windows user. Finish the authenticated
            // shutdown here before UAC can run MSI under a different administrator account.
            // A portable source may have its host outside the MSI installation directory.
            var sourceDirectory = Path.GetDirectoryName(request.SourceExecutablePath)
                ?? throw new InvalidOperationException("The application path is invalid.");
            var installedDirectory = Path.GetDirectoryName(request.InstalledExecutablePath)
                ?? throw new InvalidOperationException("The installed application path is invalid.");
            await runtime.PrepareForInstallerAsync(sourceDirectory, cancellationToken)
                .ConfigureAwait(false);
            if (!sourceDirectory.Equals(installedDirectory, StringComparison.OrdinalIgnoreCase))
                await runtime.PrepareForInstallerAsync(installedDirectory, cancellationToken)
                    .ConfigureAwait(false);
            prepared = true;
            installStartedAtUtc = DateTimeOffset.UtcNow;
            installerExitCode = await runtime.RunInstallerAsync(
                    request.InstallerPath,
                    request.ExpectedSha256,
                    cancellationToken)
                .ConfigureAwait(false);
            (status, message) = ClassifyInstallerExitCode(installerExitCode.Value);
            if (status == "failed")
            {
                var preparation = ReadPreparationFailure(Path.GetDirectoryName(request.InstallerPath)!, installStartedAtUtc);
                if (preparation is not null)
                    message += " " + preparation;
                message += " See the installer log at " +
                    InstallerLogPath(request.InstallerPath) + ".";
            }
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == ErrorCancelled)
        {
            status = "canceled";
            message = "Windows permission was canceled. ResoDrive was not updated.";
        }
        catch (Win32Exception exception) when (prepared &&
            NormalizeInstallerExitCode(exception.NativeErrorCode) == ErrorEaListInconsistent)
        {
            message = InstallerElevationFailureMessage;
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or IOException or InvalidDataException or
                UnauthorizedAccessException or TimeoutException)
        {
            message = prepared
                ? "Windows Installer could not complete the update: " + DescribeLaunchFailure(exception)
                : "ResoDrive could not safely stop background work before installation: " + exception.Message;
        }

        var outcome = new ApplicationUpdateOutcome(
            request.Version,
            status,
            installerExitCode,
            message,
            false,
            false,
            DateTimeOffset.UtcNow);
        TryWriteOutcome(request.OutcomePath, outcome);

        // The helper's own relaunch must enter normal startup.
        installationLock.Dispose();
        var acknowledged = false;
        Exception? relaunchException = null;
        string[] relaunchPaths;
        try
        {
            var resolved = status == "succeeded" ? runtime.ResolveInstalledApplication(request.Version) : null;
            relaunchPaths = status == "succeeded"
                ? resolved is not null ? [resolved] : [request.InstalledExecutablePath, request.SourceExecutablePath]
                : [request.SourceExecutablePath];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or Win32Exception)
        {
            relaunchException = exception;
            relaunchPaths = [];
        }
        foreach (var relaunchPath in relaunchPaths)
        {
            try
            {
                if (!runtime.StartApplication(relaunchPath))
                    continue;
                var directory = Path.GetDirectoryName(relaunchPath)
                    ?? throw new InvalidOperationException("The application path is invalid.");
                acknowledged = runtime.RequestReady(App.CreateInstanceScope(directory), TimeSpan.FromMinutes(2));
                if (acknowledged)
                    break;
            }
            catch (Exception exception) when (
                exception is Win32Exception or InvalidOperationException or IOException or
                    UnauthorizedAccessException)
            {
                relaunchException = exception;
            }
        }
        if (!acknowledged && relaunchException is not null)
            message += " ResoDrive could not be reopened: " + DescribeLaunchFailure(relaunchException);

        outcome = outcome with
        {
            Message = acknowledged
                ? message
                : message + " ResoDrive did not confirm that its window was ready.",
            RelaunchAcknowledged = acknowledged,
            Finalized = true,
            RecordedAtUtc = DateTimeOffset.UtcNow,
        };
        TryWriteOutcome(request.OutcomePath, outcome);
        return status == "succeeded" && acknowledged ? 0 : status == "canceled" ? 2 : 1;
    }

    internal static ApplicationUpdateOutcome? ReadOutcome(string updatesDirectory)
    {
        try
        {
            var path = Path.Combine(Path.GetFullPath(updatesDirectory), OutcomeFileName);
            var outcome = ReadOutcomeFile(path, out var primaryMissing);
            if (outcome?.Finalized == true) return outcome;

            // Earlier helpers can leave the final receipt staged if Windows
            // denies replacement while the relaunched UI reads the first one.
            var staged = ReadOutcomeFile(path + ".tmp", out _);
            return staged is { Finalized: true } &&
                (primaryMissing || outcome is not null && staged.Version == outcome.Version &&
                    staged.RecordedAtUtc >= outcome.RecordedAtUtc)
                ? staged : outcome;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static ApplicationUpdateOutcome? ReadOutcomeFile(string path, out bool missing)
    {
        missing = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            if (stream.Length > 64 * 1024) return null;
            var outcome = JsonSerializer.Deserialize<ApplicationUpdateOutcome>(stream, JsonOptions);
            return outcome is not null &&
                Version.TryParse(outcome.Version, out var version) && version.Build >= 0 && version.Revision < 0 &&
                version.ToString(3) == outcome.Version && outcome.Status is "pending" or "succeeded" or "failed" or "canceled" &&
                outcome.Message is not null && outcome.RecordedAtUtc != default
                ? outcome : null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            missing = true;
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static string? ReadPreparationFailure(string updatesDirectory, DateTimeOffset startedAtUtc)
    {
        try
        {
            var path = Path.Combine(updatesDirectory, InstallerPreparation.ResultFileName);
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024)
                return null;
            var result = JsonSerializer.Deserialize<InstallerPreparationResult>(File.ReadAllText(path));
            return result is { Succeeded: false } && result.RecordedAtUtc >= startedAtUtc
                ? result.Message : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static void DeleteOutcome(string updatesDirectory)
    {
        try
        {
            var path = Path.Combine(Path.GetFullPath(updatesDirectory), OutcomeFileName);
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A stale diagnostic result can be retried on the next launch.
        }
    }

    internal static (string Status, string Message) ClassifyInstallerExitCode(int exitCode) =>
        NormalizeInstallerExitCode(exitCode) switch
        {
            var code when SecurityBlockMessage(code) is { } blocked => ("failed", blocked + " ResoDrive was not updated."),
            0 => ("succeeded", "The ResoDrive update was installed."),
            ErrorEaListInconsistent => ("failed", InstallerElevationFailureMessage),
            1641 => ("succeeded", "The ResoDrive update was installed and Windows initiated a restart."),
            3010 => ("succeeded", "The ResoDrive update was installed. Windows should be restarted."),
            1602 => ("canceled", "Windows Installer was canceled. ResoDrive was not updated."),
            1601 => ("failed", "Windows Installer is unavailable. Contact your IT administrator, then retry the update. ResoDrive was not updated."),
            1618 => ("failed", "Another Windows installation is in progress. Let it finish, then retry the ResoDrive update. ResoDrive was not updated."),
            1625 => ("failed", "Windows policy blocked this installation. Contact your IT administrator. ResoDrive was not updated."),
            1632 => ("failed", "Windows cannot write to its temporary folder. Check free disk space and folder permissions, then retry. ResoDrive was not updated."),
            _ => ("failed", $"Windows Installer stopped with code {exitCode}. ResoDrive was not updated."),
        };

    internal static string DescribeLaunchFailure(Exception exception) =>
        exception is Win32Exception native
            ? SecurityBlockMessage(NormalizeInstallerExitCode(native.NativeErrorCode)) ??
                $"{native.Message} (Windows error {native.NativeErrorCode}.)"
            : exception.Message;

    private static string? SecurityBlockMessage(int code) => code switch
    {
        577 => "Windows could not verify this file's digital signature (error 577). Obtain a trusted signed release from the publisher, or ask your IT administrator to review the blocked file.",
        1260 or 4551 or 4556 or 4557 or 4558 or 4580 or 4582 =>
            $"Windows application control blocked this file (error {code}). Check the block details in Windows Security and contact the publisher or your IT administrator for an approved release.",
        4559 or 4581 =>
            $"Windows application control could not check this file's reputation (error {code}). Check your internet connection and try again later. If it remains blocked, contact the publisher or your IT administrator.",
        _ => null,
    };

    // Burn can return HRESULT_FROM_WIN32; MSI returns the underlying Win32 code.
    private static int NormalizeInstallerExitCode(int code) =>
        ((uint)code & 0xFFFF0000u) == 0x80070000u ? code & 0xFFFF : code;

    private static void WriteOutcome(string path, ApplicationUpdateOutcome outcome)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporaryPath = fullPath + ".tmp";
        var content = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(outcome, JsonOptions));
        using (var stream = new FileStream(
            temporaryPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            4096,
            FileOptions.WriteThrough))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporaryPath, fullPath, overwrite: true);
    }

    private static void TryWriteOutcome(string path, ApplicationUpdateOutcome outcome)
    {
        try
        {
            WriteOutcome(path, outcome);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Failure to update the diagnostic record must not prevent the application relaunch.
        }
    }

    internal static ProcessStartInfo CreateInstallerStartInfo(string installerPath)
    {
        var setup = Path.GetExtension(installerPath).Equals(".exe", StringComparison.OrdinalIgnoreCase);
        var logPath = InstallerLogPath(installerPath);
        var dataRoot = new ApplicationPaths().Root;
        return new ProcessStartInfo
        {
            FileName = setup ? installerPath : Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
            Arguments = setup
                ? $"/passive /norestart /log \"{logPath}\" ResoDriveDataRoot=\"{Path.TrimEndingDirectorySeparator(dataRoot)}\\.\""
                : $"/i \"{installerPath}\" /passive /norestart /l*v \"{logPath}\" RDRIVE_DATA_ROOT=\"{Path.TrimEndingDirectorySeparator(dataRoot)}\\.\"",
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(installerPath),
        };
    }

    private static string InstallerLogPath(string installerPath) => Path.ChangeExtension(installerPath,
        Path.GetExtension(installerPath).Equals(".exe", StringComparison.OrdinalIgnoreCase) ? ".setup.log" : ".msi.log");

    private static bool IsExpectedInstallerPath(string path, string directory, string version) =>
        path.Equals(Path.Combine(directory, $"resodrive-win-x64-{version}-setup.exe"), StringComparison.OrdinalIgnoreCase) ||
        // Retain the completion protocol for an older updater's MSI handoff.
        path.Equals(Path.Combine(directory, $"resodrive-win-x64-{version}.msi"), StringComparison.OrdinalIgnoreCase);

    internal static async Task<FileStream?> OpenVerifiedInstallerAsync(
        string installerPath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        if (!IsSha256(expectedSha256))
            return null;
        var stream = new FileStream(
            installerPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            var actual = Convert.ToHexString(
                await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            stream.Position = 0;
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private sealed class ApplicationUpdateRuntime : IApplicationUpdateRuntime
    {
        public string ResolveInstalledApplication(string version) =>
            InstalledApplicationLocator.ResolveExecutablePath(version)
            ?? throw new IOException("Windows did not register the updated ResoDrive application.");
        public async Task WaitForParentExitAsync(int processId, CancellationToken cancellationToken)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                // The process exited before the helper opened it.
            }
            catch (InvalidOperationException)
            {
                // The process exited while its wait handle was being opened.
            }
            catch (Win32Exception)
            {
                // The installer can still perform the coordinated shutdown itself.
            }
        }

        public Task PrepareForInstallerAsync(string installationDirectory, CancellationToken cancellationToken) =>
            new InstallationPreparationService().PrepareAsync(installationDirectory,
                cancellationToken: cancellationToken);

        public async Task<int> RunInstallerAsync(
            string installerPath,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            await using var verifiedInstaller = await OpenVerifiedInstallerAsync(
                    installerPath,
                    expectedSha256,
                    cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidDataException(
                    "The installer changed after download verification.");
            var startInfo = CreateInstallerStartInfo(installerPath);
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows Installer could not be started.");
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }

        public bool StartApplication(string executablePath)
        {
            using var process = CetCompatibility.StartInstalledHelper(new ProcessStartInfo(executablePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(executablePath),
            }, executablePath);
            return process is not null;
        }

        public bool RequestReady(string activationScope, TimeSpan timeout) =>
            SingleInstanceActivation.RequestShow(activationScope, timeout);
    }
}
