using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ResoDrive.Windows;

/// <summary>A Windows child and its descendants are owned by the sync runner from creation.</summary>
internal sealed partial class JobBoundProcess : IDisposable
{
    private const uint KillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint UseStandardHandles = 0x00000100;
    private const uint CreateSuspended = 0x00000004;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const nuint HandleList = 0x00020002;
    private const nuint JobList = 0x0002000D;
    private readonly SafeFileHandle _job;

    private JobBoundProcess(SafeFileHandle job, Process process,
        AnonymousPipeServerStream output, AnonymousPipeServerStream error)
    {
        _job = job;
        Process = process;
        StandardOutput = new StreamReader(output);
        StandardError = new StreamReader(error);
    }

    internal Process Process { get; }
    internal StreamReader StandardOutput { get; }
    internal StreamReader StandardError { get; }

    internal static JobBoundProcess Start(ProcessStartInfo startInfo)
    {
        if (!Path.IsPathFullyQualified(startInfo.FileName))
            throw new InvalidOperationException("A managed sync requires an absolute executable path.");

        SafeFileHandle? job = null;
        Process? process = null;
        AnonymousPipeServerStream? output = null;
        AnonymousPipeServerStream? error = null;
        try
        {
            // The unnamed job handle is non-inheritable. The child never keeps
            // this handle open after the Windows host exits.
            job = CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid) throw NativeFailure("CreateJobObject");
            var limits = new ExtendedJobLimits { Basic = new BasicJobLimits { LimitFlags = KillOnJobClose } };
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits,
                    (uint)Marshal.SizeOf<ExtendedJobLimits>()))
                throw NativeFailure("SetInformationJobObject");

            ProcessInformation child;
            lock (HostProcessLaunch.InheritanceGate)
            {
                using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                try
                {
                    output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                    error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                    child = CreateChild(startInfo, job, input.ClientSafePipeHandle, output.ClientSafePipeHandle, error.ClientSafePipeHandle);
                }
                finally
                {
                    // Close every inheritable copy before another host child can
                    // start, even if pipe or process creation failed.
                    input.DisposeLocalCopyOfClientHandle();
                    output?.DisposeLocalCopyOfClientHandle();
                    error?.DisposeLocalCopyOfClientHandle();
                }
            }
            using var nativeProcess = new SafeProcessHandle(child.Process, ownsHandle: true);
            using var thread = new SafeWaitHandle(child.Thread, ownsHandle: true);
            // It is already in the job. Keeping the thread suspended until the
            // managed Process owns a handle avoids racing a fast child exit.
            process = Process.GetProcessById(checked((int)child.ProcessId));
            _ = process.SafeHandle;
            if (ResumeThread(thread) == uint.MaxValue) throw NativeFailure("ResumeThread");
            return new JobBoundProcess(job, process, output, error);
        }
        catch
        {
            job?.Dispose();
            process?.Dispose();
            output?.Dispose();
            error?.Dispose();
            throw;
        }
    }

    internal void Stop() => _job.Dispose();

    public void Dispose()
    {
        Stop();
        StandardOutput.Dispose();
        StandardError.Dispose();
        Process.Dispose();
    }

    private static unsafe ProcessInformation CreateChild(ProcessStartInfo startInfo, SafeFileHandle job,
        SafePipeHandle input, SafePipeHandle output, SafePipeHandle error)
    {
        nuint attributeBytes = 0;
        _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeBytes);
        if (attributeBytes == 0) throw NativeFailure("InitializeProcThreadAttributeList");
        var attributes = Marshal.AllocHGlobal(checked((nint)attributeBytes));
        var initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref attributeBytes))
                throw NativeFailure("InitializeProcThreadAttributeList");
            initialized = true;
            var jobHandle = job.DangerousGetHandle();
            if (!UpdateProcThreadAttribute(attributes, 0, JobList, (IntPtr)(&jobHandle),
                    (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw NativeFailure("UpdateProcThreadAttribute(sync job)");
            var handles = stackalloc nint[]
            {
                input.DangerousGetHandle(), output.DangerousGetHandle(), error.DangerousGetHandle(),
            };
            if (!UpdateProcThreadAttribute(attributes, 0, HandleList, (IntPtr)handles,
                    (nuint)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                throw NativeFailure("UpdateProcThreadAttribute(sync output handles)");
            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = (uint)Marshal.SizeOf<StartupInfoEx>(),
                    Flags = UseStandardHandles,
                    StandardInput = handles[0],
                    StandardOutput = handles[1],
                    StandardError = handles[2],
                },
                AttributeList = attributes,
            };
            var command = CetProcessLauncher.BuildCommandLine(startInfo).ToCharArray();
            fixed (char* commandPointer = command)
            {
                // Sync inherits the host environment and working directory, as
                // it did with Process.Start. The handle list restricts inheritance.
                if (!CreateProcessW(startInfo.FileName, commandPointer, IntPtr.Zero, IntPtr.Zero, true,
                        ExtendedStartupInfoPresent | CreateSuspended | CreateNoWindow,
                        IntPtr.Zero, null, ref startup, out var child))
                    throw NativeFailure("CreateProcess(sync job)");
                return child;
            }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
        }
    }

    private static Win32Exception NativeFailure(string stage)
    {
        var error = Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"{stage} failed with Windows error {error}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicJobLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedJobLimits
    {
        public BasicJobLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref ExtendedJobLimits limits, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(SafeWaitHandle thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(IntPtr attributes, uint count, uint flags, ref nuint bytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(IntPtr attributes, uint flags, nuint attribute,
        IntPtr value, nuint bytes, IntPtr previousValue, IntPtr returnBytes);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(IntPtr attributes);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(string application, char* command, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags,
        IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInformation process);
}
