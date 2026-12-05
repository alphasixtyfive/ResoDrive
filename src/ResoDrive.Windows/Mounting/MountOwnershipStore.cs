using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace ResoDrive.Windows;

internal sealed record OwnedMount(Guid MountId, int ProcessId, DateTime StartTimeUtc, string ExecutablePath, string Source, string Target);

internal sealed partial class MountOwnershipStore : IDisposable
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly string _backupPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public MountOwnershipStore(ApplicationPaths paths)
    {
        _path = paths.OwnershipFile;
        _backupPath = _path + ".bak";
    }

    public async Task<IReadOnlyList<OwnedMount>> LoadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await ReadAsync(cancellationToken).ConfigureAwait(false)).Mounts;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertAsync(OwnedMount mount, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (mounts, recoveredFromBackup) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var updated = mounts.Where(item => item.MountId != mount.MountId).Append(mount).ToArray();
            await WriteAsync(updated, recoveredFromBackup, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(Guid mountId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (mounts, recoveredFromBackup) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var updated = mounts.Where(item => item.MountId != mountId).ToArray();
            await WriteAsync(updated, recoveredFromBackup, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static Process? TryOpenVerified(OwnedMount owned)
    {
        using var identity = OpenProcess(QueryLimitedInformation, false, owned.ProcessId);
        if (!HasExactCreationTime(owned, identity)) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(owned.ProcessId);
            // Windows can rename a running image during a normal rclone runtime
            // update. The loader still exposes its original path to a monitorable
            // process, even when the kernel's current image path has changed.
            if (!IsSameExecutablePath(ReadExecutablePath(identity), owned.ExecutablePath) &&
                !IsSameExecutablePath(process.MainModule?.FileName, owned.ExecutablePath))
            {
                process.Dispose();
                return null;
            }
            // Bind the managed wrapper while the identity handle still pins its PID.
            // An adopted mount must support Process.WaitForExitAsync. Recovery that
            // only needs identity can use IsVerifiedRunning with a limited handle.
            _ = process.SafeHandle;
            if (!GetExitCodeProcess(identity, out var exitCode) || exitCode != StillActive)
            {
                process.Dispose();
                return null;
            }
            return process;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            process?.Dispose();
            return null;
        }
    }

    internal static bool IsVerifiedRunning(OwnedMount owned)
    {
        using var identity = TryOpenVerifiedIdentity(owned);
        return identity is not null;
    }

    internal static SafeProcessHandle? TryOpenVerifiedIdentity(OwnedMount owned)
    {
        var identity = OpenProcess(QueryLimitedInformation, false, owned.ProcessId);
        var verified = false;
        try
        {
            verified = IsVerifiedRunning(owned, identity);
            return verified ? identity : null;
        }
        finally { if (!verified) identity.Dispose(); }
    }

    internal static bool IsVerifiedRunning(OwnedMount owned, SafeProcessHandle identity) =>
        HasExactCreationTime(owned, identity) &&
        IsSameExecutablePath(ReadExecutablePath(identity), owned.ExecutablePath) &&
        GetExitCodeProcess(identity, out var exitCode) && exitCode == StillActive;

    private static bool HasExactCreationTime(OwnedMount owned, SafeProcessHandle identity) =>
        owned.ProcessId > 0 && !identity.IsClosed && !identity.IsInvalid && GetProcessId(identity) == (uint)owned.ProcessId &&
        GetProcessTimes(identity, out var startTime, out _, out _, out _) &&
        DateTime.FromFileTimeUtc(startTime) == owned.StartTimeUtc;

    // Windows may retain an exited PID while anyone still holds a handle. Query
    // the same process object that was verified before asking rclone to quit.
    internal static bool HasConfirmedExit(SafeProcessHandle identity) =>
        !identity.IsClosed && !identity.IsInvalid &&
        GetExitCodeProcess(identity, out var exitCode) && exitCode != StillActive &&
        GetProcessTimes(identity, out _, out var exitTime, out _, out _) && exitTime > 0;

    internal static bool IsDefinitelyGone(OwnedMount owned)
    {
        using var identity = OpenProcess(QueryLimitedInformation, false, owned.ProcessId);
        if (identity.IsInvalid)
        {
            if (owned.ProcessId <= 0) return false;
            // Confirm absence independently. Access denial alone never proves exit.
            try { using var process = Process.GetProcessById(owned.ProcessId); return false; }
            catch (ArgumentException) { return true; }
            catch (Win32Exception) { return false; }
        }
        if (GetExitCodeProcess(identity, out var exitCode) && exitCode != StillActive) return true;
        return GetProcessTimes(identity, out var startTime, out _, out _, out _) &&
            Math.Abs((DateTime.FromFileTimeUtc(startTime) - owned.StartTimeUtc).TotalSeconds) >= 1;
    }

    private static unsafe string? ReadExecutablePath(SafeProcessHandle identity)
    {
        var buffer = new char[32768];
        var length = (uint)buffer.Length;
        fixed (char* pointer = buffer)
            return QueryFullProcessImageNameW(identity, 0, pointer, ref length)
                ? new string(pointer, 0, (int)length)
                : null;
    }

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetProcessId(SafeProcessHandle process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, char* buffer, ref uint size);

    internal async Task<IReadOnlyList<OwnedMount>> LoadForRemoteWipeAsync(CancellationToken cancellationToken)
    {
        var records = await TryReadAsync(_path, cancellationToken).ConfigureAwait(false) ??
            await TryReadAsync(_backupPath, cancellationToken).ConfigureAwait(false);
        if (records is null && (File.Exists(_path) || File.Exists(_backupPath)))
            throw new IOException("Remote wipe cannot verify the recorded mount processes.");
        return records ?? [];
    }

    internal static bool IsSameExecutablePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
            return Path.GetFullPath(left).Equals(
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<(IReadOnlyList<OwnedMount> Mounts, bool RecoveredFromBackup)> ReadAsync(CancellationToken cancellationToken)
    {
        var primary = await TryReadAsync(_path, cancellationToken).ConfigureAwait(false);
        if (primary is not null)
            return (primary, false);

        var backup = await TryReadAsync(_backupPath, cancellationToken).ConfigureAwait(false);
        if (backup is not null) return (backup, true);
        if (File.Exists(_path) || File.Exists(_backupPath))
            throw new IOException("The recorded drive processes could not be read. Preserve the cache and repair the ownership records before continuing.");
        return ([], false);
    }

    private static async Task<IReadOnlyList<OwnedMount>?> TryReadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > 1024 * 1024) throw new IOException("Drive process records exceed the inspection limit.");
            var mounts = await JsonSerializer.DeserializeAsync<OwnedMount[]>(stream, Options, cancellationToken).ConfigureAwait(false);
            if (mounts is null || mounts.Any(mount => mount is null || mount.MountId == Guid.Empty ||
                    mount.ProcessId <= 0 || mount.StartTimeUtc == default || string.IsNullOrWhiteSpace(mount.ExecutablePath) ||
                    string.IsNullOrWhiteSpace(mount.Source) || string.IsNullOrWhiteSpace(mount.Target)) ||
                mounts.Select(mount => mount.MountId).Distinct().Count() != mounts.Length)
                throw new JsonException("Invalid drive process records.");
            return mounts;
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return null;
        }
    }

    private async Task WriteAsync(IReadOnlyList<OwnedMount> mounts, bool recoveredFromBackup, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, mounts, Options, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }
            if (File.Exists(_path))
                File.Replace(temporary, _path, recoveredFromBackup ? null : _backupPath, ignoreMetadataErrors: true);
            else
                File.Move(temporary, _path);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
