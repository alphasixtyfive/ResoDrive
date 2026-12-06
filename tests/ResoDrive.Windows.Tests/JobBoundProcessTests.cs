using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using ResoDrive.Windows;

namespace ResoDrive.Windows.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostProcessHandleTestGroup
{
    public const string Name = "Host process handle inheritance";
}

[Collection(HostProcessHandleTestGroup.Name)]
public sealed class JobBoundProcessTests
{
    [Fact]
    public async Task SyncRunnerPreservesBothOutputStreamsAndExitCode()
    {
        var lines = new List<string>();
        var start = PowerShell("""
            [Console]::WriteLine("stdout text")
            [Console]::Error.WriteLine("stderr text")
            exit 7
            """);
        var runner = new RcloneProcessRunner(ownJob: true);

        var result = await runner.RunAsync(start.FileName, start.ArgumentList.ToArray(),
            TimeSpan.FromSeconds(15), CancellationToken.None, lines.Add);

        Assert.False(result.TimedOut);
        Assert.Equal(7, result.ExitCode);
        Assert.Contains("stdout text", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("stderr text", result.StandardError, StringComparison.Ordinal);
        Assert.Equal("stderr text", Assert.Single(lines));
    }

    [Fact]
    public async Task ClosingTheHostOwnedJobTerminatesTheChildAndItsDescendant()
    {
        using var job = JobBoundProcess.Start(PowerShell("""
            $ErrorActionPreference = 'Stop'
            $start = [Diagnostics.ProcessStartInfo]::new([IO.Path]::Combine([Environment]::SystemDirectory, 'ping.exe'), '127.0.0.1 -n 60')
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $child = [Diagnostics.Process]::Start($start)
            [Console]::WriteLine($child.Id)
            Start-Sleep -Seconds 60
            """));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var line = await job.StandardOutput.ReadLineAsync(timeout.Token);
        if (!int.TryParse(line, out var childId))
            Assert.Fail(await job.StandardError.ReadLineAsync(timeout.Token) ?? "The child did not report its descendant.");
        using var child = Process.GetProcessById(childId);
        _ = child.SafeHandle;
        try
        {
            Assert.False(job.Process.HasExited);
            Assert.False(child.HasExited);

            job.Stop();

            await Task.WhenAll(job.Process.WaitForExitAsync(timeout.Token), child.WaitForExitAsync(timeout.Token));
            Assert.True(job.Process.HasExited);
            Assert.True(child.HasExited);
        }
        finally { ProcessTermination.TryKillTree(child); }
    }

    [Fact]
    public async Task CancellingAnActiveSyncStopsItsJobAndRetainsTheCancellationResult()
    {
        var start = PowerShell("""
            [Console]::Error.WriteLine($PID)
            Start-Sleep -Seconds 60
            """);
        using var cancellation = new CancellationTokenSource();
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = ProcessRunner.RunInJobAsync(start.FileName, start.ArgumentList, TimeSpan.FromSeconds(30),
            line => ready.TrySetResult(int.Parse(line, CultureInfo.InvariantCulture)), cancellation.Token);
        try
        {
            using var child = Process.GetProcessById(await ready.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            _ = child.SafeHandle;
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.True(child.HasExited);
        }
        finally { cancellation.Cancel(); }
    }

    [Fact]
    public async Task AnUnrelatedManagedLaunchCannotInheritAnActivePipesWriter()
    {
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var closeWriter = new ManualResetEventSlim();
        var writerOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inheritanceWindow = Task.Factory.StartNew(() =>
        {
            lock (HostProcessLaunch.InheritanceGate)
            {
                writerOpen.SetResult();
                try { closeWriter.Wait(deadline.Token); }
                finally { pipe.DisposeLocalCopyOfClientHandle(); }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await writerOpen.Task.WaitAsync(deadline.Token);
        using var unrelated = new Process { StartInfo = PowerShell("Start-Sleep -Seconds 60") };
        unrelated.StartInfo.UseShellExecute = false;
        unrelated.StartInfo.CreateNoWindow = true;
        var launch = Task.Factory.StartNew(() =>
        {
            launchAttempted.SetResult();
            return HostProcessLaunch.Start(unrelated);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await launchAttempted.Task.WaitAsync(deadline.Token);
            Assert.NotSame(launch, await Task.WhenAny(launch, Task.Delay(200, deadline.Token)));
            closeWriter.Set();
            await inheritanceWindow.WaitAsync(deadline.Token);
            Assert.True(await launch.WaitAsync(deadline.Token));
            Assert.Equal(0, await pipe.ReadAsync(new byte[1], deadline.Token));
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            closeWriter.Set();
            await inheritanceWindow;
            if (await launch) ProcessTermination.TryKillTree(unrelated);
        }
    }

    private static ProcessStartInfo PowerShell(string code)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(code)));
        return start;
    }
}
