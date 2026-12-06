using System.Diagnostics;

namespace ResoDrive.Windows;

internal static class HostProcessLaunch
{
    // Process.Start uses a private runtime lock but permits handle inheritance.
    // Every managed launch in the host must also share the lock that protects
    // its native sync launches from opening inheritable pipes at the same time.
    internal static readonly object InheritanceGate = new();

    internal static bool Start(Process process)
    {
        lock (InheritanceGate) return process.Start();
    }
}
