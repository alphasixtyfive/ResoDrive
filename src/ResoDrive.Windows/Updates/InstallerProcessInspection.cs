using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ResoDrive.Windows;

/// <summary>Fails closed when an installer cannot distinguish a UI from a host or an active rclone child.</summary>
internal static partial class InstallerProcessInspection
{
    private sealed record Candidate(Process Process, SafeProcessHandle Handle, DateTime StartTimeUtc) : IDisposable
    {
        public void Dispose()
        {
            Handle.Dispose();
            Process.Dispose();
        }
    }
    private const string BusyMessage = "ResoDrive background work is still running or cannot be verified. Close ResoDrive from its tray menu, let uploads finish, and retry. Your settings and cache have been preserved.";
    private const string OtherAccountMessage = "ResoDrive is running under a different Windows account. Exit it from that account's tray menu after uploads finish, then retry setup. If Windows asked for a different administrator account, exit ResoDrive before approving that prompt. Your settings and cache have been preserved.";
    private const string AccountUnknownMessage = "Setup could not verify which Windows account owns a running ResoDrive process. Exit ResoDrive from its tray menu, let uploads finish, and retry. If it is running in another account, sign in there to exit it. Your settings and cache have been preserved.";
    private sealed class OtherAccountException() : IOException(OtherAccountMessage);

    internal static Task WaitForOtherAccountProcessesExitAsync(string directory, CancellationToken token, bool currentUserOnly = false) =>
        Task.Run(() => WaitForOtherAccountProcessesExit(directory, currentUserOnly, token), token);

    internal static Task StopOrphanedUiAsync(string directory, CancellationToken token, bool currentUserOnly = false) =>
        Task.Run(() => WithNoHostMutex(() =>
        {
            EnsureInstalledProcessAccounts(directory, currentUserOnly, token);
            EnsureNoRcloneWork(directory, includeOtherManagedRuntimes: true, currentUserOnly, token);
            StopVerifiedUi(directory, hostProcessId: null, currentUserOnly, token);
            EnsureNoRcloneWork(directory, includeOtherManagedRuntimes: true, currentUserOnly, token);
            EnsureNoInstalledProcesses(directory, currentUserOnly, token);
        }), token);

    internal static Task StopVerifiedUiAsync(string directory, int? hostProcessId, CancellationToken token, bool currentUserOnly = false) =>
        Task.Run(() => StopVerifiedUi(directory, hostProcessId, currentUserOnly, token), token);

    internal static Task VerifyStoppedAsync(string directory, CancellationToken token, bool currentUserOnly = false) =>
        Task.Run(() => WithNoHostMutex(() =>
        {
            EnsureNoRcloneWork(directory, includeOtherManagedRuntimes: false, currentUserOnly, token);
            EnsureNoInstalledProcesses(directory, currentUserOnly, token);
        }), token);

    private static void WithNoHostMutex(Action action)
    {
        var paths = new ApplicationPaths();
        using var mutex = new Mutex(initiallyOwned: true,
            $"Local\\{HostProtocol.GetPipeName(paths)}", out var createdNew);
        if (!createdNew)
            throw new IOException(BusyMessage);
        try
        {
            action();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal static bool IsHostMutexPresent()
    {
        var paths = new ApplicationPaths();
        try
        {
            if (!Mutex.TryOpenExisting($"Local\\{HostProtocol.GetPipeName(paths)}", out var mutex))
                return false;
            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void WaitForOtherAccountProcessesExit(string directory, bool currentUserOnly, CancellationToken token)
    {
        var candidates = GetInstalledProcesses(directory, token, currentUserOnly: currentUserOnly);
        try
        {
            var deadline = Stopwatch.GetTimestamp() + TimeSpan.FromSeconds(42).Ticks *
                Stopwatch.Frequency / TimeSpan.TicksPerSecond;
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (HasConfirmedExit(candidate.Handle))
                    continue;
                try
                {
                    if (!VerifyAccountOrExited(candidate.Process, candidate.Handle, token)) continue;
                }
                catch (IOException) when (HasConfirmedExit(candidate.Handle))
                {
                    // The process closed between enumeration and token inspection.
                    continue;
                }
                catch (OtherAccountException)
                {
                    // A prior-version updater may already be closing its UI while
                    // setup starts under a second administrator account.
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (HasConfirmedExit(candidate.Handle)) break;
                        if (Stopwatch.GetTimestamp() >= deadline)
                            throw new OtherAccountException();
                        // Read-only account inspection requires no SYNCHRONIZE.
                        // Poll the pinned process, retaining the existing deadline.
                        if (token.WaitHandle.WaitOne(200)) token.ThrowIfCancellationRequested();
                    }
                }
            }
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static void EnsureInstalledProcessAccounts(string directory, bool currentUserOnly, CancellationToken token)
    {
        var candidates = GetInstalledProcesses(directory, token, currentUserOnly: currentUserOnly);
        try
        {
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                _ = VerifyAccountOrExited(candidate.Process, candidate.Handle, token);
            }
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static void StopVerifiedUi(string directory, int? hostProcessId, bool currentUserOnly, CancellationToken token)
    {
        var candidates = GetInstalledProcesses(directory, token, requireTermination: true,
            currentUserOnly: currentUserOnly, hostProcessId: hostProcessId);
        try
        {
            // Verify the entire set before closing any window. A newly started host,
            // another account, or an unknown command must leave all processes alone.
            foreach (var candidate in candidates)
            {
                var process = candidate.Process;
                token.ThrowIfCancellationRequested();
                if (process.Id == hostProcessId || HasConfirmedExit(candidate.Handle))
                    continue;
                VerifyUiCandidate(candidate, directory, token);
            }

            foreach (var candidate in candidates)
            {
                var process = candidate.Process;
                token.ThrowIfCancellationRequested();
                if (process.Id == hostProcessId || HasConfirmedExit(candidate.Handle))
                    continue;
                VerifyUiCandidate(candidate, directory, token);
                try
                {
                    if (HasConfirmedExit(candidate.Handle)) continue;
                    // Terminate the handle opened during inspection. Process.Kill would
                    // reopen by PID and could target a different process after PID reuse.
                    if (!TerminateProcess(candidate.Handle, -1))
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (HasConfirmedExit(candidate.Handle)) continue;
                        throw InspectionFailure(process, "TerminateProcess", error, BusyMessage);
                    }
                    while (!process.WaitForExit(200))
                        token.ThrowIfCancellationRequested();
                }
                catch (InvalidOperationException) when (HasConfirmedExit(candidate.Handle))
                {
                    // The UI exited after inspection.
                }
            }
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static void VerifyUiCandidate(Candidate candidate, string directory, CancellationToken token)
    {
        var process = candidate.Process;
        if (!VerifyAccountOrExited(process, candidate.Handle, token)) return;
        try
        {
            if (!IsVerifiedUi(candidate))
            {
                if (HasConfirmedExit(candidate.Handle)) return;
                throw new IOException(BusyMessage);
            }
            if (HasConfirmedExit(candidate.Handle)) return;
            if (process.StartTime.ToUniversalTime() != candidate.StartTimeUtc ||
                !Path.GetFullPath(ReadExecutablePath(candidate.Handle)).Equals(
                    Path.GetFullPath(Path.Combine(directory, "resodrive.exe")), StringComparison.OrdinalIgnoreCase))
                throw new IOException(BusyMessage);
        }
        catch (IOException) when (HasConfirmedExit(candidate.Handle))
        {
            // A WMI/command-line read can finish after this exact UI exited.
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            if (HasConfirmedExit(candidate.Handle)) return;
            throw new IOException(BusyMessage, exception);
        }
    }

    private static void EnsureNoInstalledProcesses(string directory, bool currentUserOnly, CancellationToken token)
    {
        var candidates = GetInstalledProcesses(directory, token, currentUserOnly: currentUserOnly);
        try
        {
            foreach (var candidate in candidates)
            {
                if (!HasConfirmedExit(candidate.Handle))
                    throw new IOException(BusyMessage);
            }
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static List<Candidate> GetInstalledProcesses(string directory, CancellationToken token,
        bool requireTermination = false, bool currentUserOnly = false, int? hostProcessId = null)
    {
        // Match the existing other-account exit allowance, within preparation's
        // 60-second overall deadline. Five seconds was insufficient on legacy upgrades.
        var deadline = Stopwatch.GetTimestamp() + 42 * Stopwatch.Frequency;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var identityQueryDenied = false;
            try
            {
                return GetInstalledProcessesOnce(directory, requireTermination, currentUserOnly, hostProcessId,
                    out identityQueryDenied, token);
            }
            catch (IOException) when (currentUserOnly && identityQueryDenied &&
                Stopwatch.GetTimestamp() < deadline)
            {
                // An elevated process can deny both query and SYNCHRONIZE access.
                // Discard the failed snapshot and verify the complete fresh set.
                // Never skip an opaque PID, infer its role, or close it: migration
                // can proceed only after a full inspection succeeds. Fresh scans
                // also inspect replacements and processes started during the wait.
                if (token.WaitHandle.WaitOne(100)) token.ThrowIfCancellationRequested();
            }
        }
    }

    private static List<Candidate> GetInstalledProcessesOnce(string directory, bool requireTermination,
        bool currentUserOnly, int? hostProcessId, out bool identityQueryDenied, CancellationToken token)
    {
        identityQueryDenied = false;
        var executable = Path.GetFullPath(Path.Combine(directory, "resodrive.exe"));
        var processes = Process.GetProcessesByName("resodrive");
        var matches = new List<Candidate>();
        try
        {
            foreach (var process in processes)
            {
                token.ThrowIfCancellationRequested();
                if (process.Id == Environment.ProcessId || HasConfirmedExit(process))
                    continue;
                // Pin the PID and use only the rights needed to read account/image
                // identity. Synchronization and termination belong to matched UIs,
                // not to the preliminary filter over every same-name process.
                SafeProcessHandle? handle = OpenProcess(0x1000, false, process.Id);
                try
                {
                    if (handle.IsInvalid)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (HasConfirmedExit(process)) continue;
                        identityQueryDenied = error == 5;
                        throw InspectionFailure(process, "OpenProcess(query)", error, AccountUnknownMessage);
                    }
                    if (currentUserOnly && BelongsToOtherAccount(process, handle, token)) continue;
                    string path;
                    try { path = ReadExecutablePath(handle); }
                    catch (Win32Exception exception)
                    {
                        if (HasConfirmedExit(handle)) continue;
                        // An opaque same-name process may be a different-account installed host.
                        throw InspectionFailure(process, "QueryFullProcessImageName", exception.NativeErrorCode, BusyMessage);
                    }
                    if (!Path.GetFullPath(path).Equals(executable, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (process.SessionId != Process.GetCurrentProcess().SessionId)
                        throw new IOException("ResoDrive is running in another Windows session. Sign out of that session and retry the installation.");
                    if (requireTermination && process.Id != hostProcessId)
                    {
                        // Keep the query handle until the operational handle is acquired,
                        // so Windows cannot recycle the PID between the two opens.
                        var operational = OpenProcess(0x00101001, false, process.Id); // QUERY_LIMITED | TERMINATE | SYNCHRONIZE
                        if (operational.IsInvalid)
                        {
                            var error = Marshal.GetLastPInvokeError();
                            operational.Dispose();
                            if (HasConfirmedExit(handle)) continue;
                            throw InspectionFailure(process, "OpenProcess(matched installation)", error, BusyMessage);
                        }
                        handle.Dispose();
                        handle = operational;
                    }
                    matches.Add(new Candidate(process, handle, process.StartTime.ToUniversalTime()));
                    handle = null; // The candidate owns the pinned handle.
                }
                finally { handle?.Dispose(); }
            }
            return matches;
        }
        catch
        {
            foreach (var candidate in matches) candidate.Dispose();
            throw;
        }
        finally
        {
            foreach (var process in processes)
                if (!matches.Any(candidate => ReferenceEquals(candidate.Process, process))) process.Dispose();
        }
    }

    private static void VerifySameAccount(SafeProcessHandle processHandle)
    {
        using var current = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (current.User is not { } currentSid)
            throw new IOException(AccountUnknownMessage);
        if (!OpenProcessToken(processHandle, 0x0008, out var token)) // TOKEN_QUERY
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException(AccountUnknownMessage,
                new Win32Exception(error, $"OpenProcessToken failed with Windows error {error}."));
        }
        using (token)
        {
            try
            {
                using var owner = new WindowsIdentity(token.DangerousGetHandle());
                if (owner.User is not { } ownerSid)
                    throw new IOException(AccountUnknownMessage);
                if (!currentSid.Equals(ownerSid))
                    throw new OtherAccountException();
            }
            catch (Exception exception) when (exception is Win32Exception or UnauthorizedAccessException or
                System.Security.SecurityException or ArgumentException)
            {
                throw new IOException(AccountUnknownMessage, exception);
            }
        }
    }

    private static bool IsVerifiedUi(Candidate candidate)
    {
        var process = candidate.Process;
        string? commandLine = null;
        try
        {
            using var query = new ManagementObjectSearcher(
                $"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {process.Id}");
            query.Options.Timeout = TimeSpan.FromSeconds(5);
            using var results = query.Get();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    commandLine = item["CommandLine"] as string;
                    break;
                }
            }
        }
        catch (Exception exception) when (exception is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            throw new IOException(BusyMessage, exception);
        }
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            if (HasConfirmedExit(candidate.Handle)) return false;
            throw new IOException(BusyMessage);
        }

        var arguments = ParseCommandLine(commandLine);
        if (arguments.Length is < 1 or > 2 ||
            !Path.IsPathFullyQualified(arguments[0]) ||
            !Path.GetFullPath(arguments[0]).Equals(Path.GetFullPath(ReadExecutablePath(candidate.Handle)),
                StringComparison.OrdinalIgnoreCase))
            throw new IOException(BusyMessage);
        return arguments.Length == 1 || arguments[1].Equals("--background", StringComparison.OrdinalIgnoreCase) ||
            arguments[1].Equals("--show", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] ParseCommandLine(string commandLine)
    {
        var pointer = CommandLineToArgvW(commandLine, out var count);
        if (pointer == IntPtr.Zero)
            throw new IOException(BusyMessage, new Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            var arguments = new string[count];
            for (var index = 0; index < count; index++)
                arguments[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size)) ?? string.Empty;
            return arguments;
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    private static void EnsureNoRcloneWork(string installationDirectory, bool includeOtherManagedRuntimes,
        bool currentUserOnly, CancellationToken token)
    {
        var paths = new ApplicationPaths();
        using (var ownership = new MountOwnershipStore(paths))
        {
            var records = ownership.LoadForRemoteWipeAsync(token).GetAwaiter().GetResult();
            foreach (var record in records)
            {
                token.ThrowIfCancellationRequested();
                Process process;
                try { process = Process.GetProcessById(record.ProcessId); }
                catch (ArgumentException) { continue; }
                using (process)
                {
                    if (HasConfirmedExit(process)) continue;
                    try
                    {
                        if (Math.Abs((process.StartTime.ToUniversalTime() - record.StartTimeUtc).TotalSeconds) < 1 &&
                            MountOwnershipStore.IsSameExecutablePath(process.MainModule?.FileName, record.ExecutablePath))
                            throw new IOException(BusyMessage);
                    }
                    catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
                    {
                        if (!HasConfirmedExit(process)) throw new IOException(BusyMessage, exception);
                    }
                }
            }
        }

        foreach (var process in Process.GetProcessesByName("rclone"))
        {
            using (process)
            {
                token.ThrowIfCancellationRequested();
                if (HasConfirmedExit(process)) continue;
                using var inspection = OpenProcess(0x1000, false, process.Id);
                if (inspection.IsInvalid)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (HasConfirmedExit(process)) continue;
                    throw InspectionFailure(process, "OpenProcess(rclone query)", error, AccountUnknownMessage);
                }
                if (currentUserOnly && BelongsToOtherAccount(process, inspection, token)) continue;
                try
                {
                    var path = ReadExecutablePath(inspection);
                    var canonical = RemoteWipeWorkStopper.CanonicalExecutablePath(path);
                    var configured = RemoteWipeWorkStopper.CanonicalExecutablePath(paths.RcloneExecutable);
                    var runtimeDirectory = Path.GetDirectoryName(canonical);
                    var componentsDirectory = Path.GetDirectoryName(runtimeDirectory);
                    var managedRuntime = string.Equals(Path.GetFileName(canonical), "rclone.exe", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileName(runtimeDirectory), "rclone", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileName(componentsDirectory), "components", StringComparison.OrdinalIgnoreCase);
                    if (canonical.Equals(configured, StringComparison.OrdinalIgnoreCase))
                        throw new IOException(BusyMessage);
                    if (includeOtherManagedRuntimes && managedRuntime &&
                        !HasVerifiedUnrelatedLiveHost(process, canonical, paths, installationDirectory, token))
                        throw new IOException(BusyMessage);
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
                {
                    if (!HasConfirmedExit(inspection)) throw new IOException(BusyMessage, exception);
                }
            }
        }
    }

    private static bool HasConfirmedExit(Process process)
    {
        try { return process.HasExited; }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) { return false; }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, int exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [LibraryImport("shell32.dll", EntryPoint = "CommandLineToArgvW", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr LocalFree(IntPtr memory);
}
