using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ResoDrive.Windows;

internal sealed partial class MountOwnershipStore
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;

    internal static Process? TryOpenVerified(OwnedMount owned, out string? issue)
    {
        using var identity = OpenMatchingProcess(owned, out issue);
        if (identity is null) return null;

        Process? process = null;
        var verified = false;
        try
        {
            process = Process.GetProcessById(owned.ProcessId);
            // A runtime update can rename a running image while the loader still
            // reports its original path. This fallback requires monitoring access.
            issue = CheckExecutable(owned, identity);
            if (issue is not null)
            {
                try
                {
                    if (!IsSameExecutablePath(process.MainModule?.FileName, owned.ExecutablePath))
                        return null;
                }
                catch (Win32Exception exception)
                {
                    issue += " " + WindowsFailure("read the original loader image", exception.NativeErrorCode);
                    return null;
                }
            }

            // Bind the managed wrapper while the limited handle still pins the PID.
            _ = process.SafeHandle;
            issue = CheckRunning(identity);
            verified = issue is null;
            return verified ? process : null;
        }
        catch (Win32Exception exception)
        {
            issue = WindowsFailure("open a handle to monitor the previous process", exception.NativeErrorCode);
            return null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            issue = "The previous process became unavailable while opening a handle to monitor it.";
            return null;
        }
        finally { if (!verified) process?.Dispose(); }
    }

    internal static SafeProcessHandle? TryOpenVerifiedIdentity(OwnedMount owned, out string? issue)
    {
        var identity = OpenMatchingProcess(owned, out issue);
        if (identity is null) return null;
        issue = CheckExecutable(owned, identity) ?? CheckRunning(identity);
        if (issue is null) return identity;
        identity.Dispose();
        return null;
    }

    internal static string? CheckVerifiedIdentity(OwnedMount owned, SafeProcessHandle identity) =>
        CheckCreation(owned, identity) ?? CheckExecutable(owned, identity) ?? CheckRunning(identity);

    private static SafeProcessHandle? OpenMatchingProcess(OwnedMount owned, out string? issue)
    {
        if (owned.ProcessId <= 0)
        {
            issue = "The ownership record has an invalid process ID.";
            return null;
        }
        var identity = OpenProcess(QueryLimitedInformation, false, owned.ProcessId);
        issue = identity.IsInvalid
            ? WindowsFailure("open the previous process for identity checks", Marshal.GetLastPInvokeError())
            : CheckCreation(owned, identity);
        if (issue is null) return identity;
        identity.Dispose();
        return null;
    }

    private static string? CheckCreation(OwnedMount owned, SafeProcessHandle identity)
    {
        if (identity.IsClosed || identity.IsInvalid) return "The Windows process handle is unavailable.";
        var pid = GetProcessId(identity);
        if (pid == 0) return WindowsFailure("read the process ID", Marshal.GetLastPInvokeError());
        if (pid != (uint)owned.ProcessId) return "The process ID differs from the ownership record.";
        if (!GetProcessTimes(identity, out var startTime, out _, out _, out _))
            return WindowsFailure("read the process creation time", Marshal.GetLastPInvokeError());
        return DateTime.FromFileTimeUtc(startTime) == owned.StartTimeUtc
            ? null : "The process creation time differs from the ownership record.";
    }

    private static unsafe string? CheckExecutable(OwnedMount owned, SafeProcessHandle identity)
    {
        // Windows allows image paths up to 32,767 characters.
        var buffer = new char[32768];
        var length = (uint)buffer.Length;
        fixed (char* pointer = buffer)
        {
            if (!QueryFullProcessImageNameW(identity, 0, pointer, ref length))
                return WindowsFailure("read the executable image path", Marshal.GetLastPInvokeError());
        }
        return IsSameExecutablePath(new string(buffer, 0, (int)length), owned.ExecutablePath)
            ? null : "The executable image path differs from the ownership record.";
    }

    private static string? CheckRunning(SafeProcessHandle identity)
    {
        if (!GetExitCodeProcess(identity, out var exitCode))
            return WindowsFailure("read the process exit code", Marshal.GetLastPInvokeError());
        return exitCode == StillActive ? null : "The recorded process has exited.";
    }

    internal static string WindowsFailure(string action, int error) =>
        string.Create(CultureInfo.InvariantCulture, $"Windows could not {action} (Windows error {error}).");

    // An exited PID can remain present while another caller holds a handle.
    internal static bool HasConfirmedExit(SafeProcessHandle identity, out int windowsError)
    {
        windowsError = 0;
        if (identity.IsClosed || identity.IsInvalid) return false;
        if (!GetExitCodeProcess(identity, out var exitCode))
        {
            windowsError = Marshal.GetLastPInvokeError();
            return false;
        }
        if (exitCode == StillActive) return false;
        if (GetProcessTimes(identity, out _, out var exitTime, out _, out _)) return exitTime > 0;
        windowsError = Marshal.GetLastPInvokeError();
        return false;
    }

    internal static bool IsDefinitelyGone(OwnedMount owned)
    {
        if (owned.ProcessId <= 0) return false;
        using var identity = OpenProcess(QueryLimitedInformation, false, owned.ProcessId);
        if (identity.IsInvalid)
        {
            // Access denial alone never proves exit.
            try { using var process = Process.GetProcessById(owned.ProcessId); return false; }
            catch (ArgumentException) { return true; }
            catch (Win32Exception) { return false; }
        }
        if (GetExitCodeProcess(identity, out var exitCode) && exitCode != StillActive) return true;
        return GetProcessTimes(identity, out var startTime, out _, out _, out _) &&
            Math.Abs((DateTime.FromFileTimeUtc(startTime) - owned.StartTimeUtc).TotalSeconds) >= 1;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetProcessId(SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* buffer, ref uint size);
}
