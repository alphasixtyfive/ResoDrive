using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ResoDrive.Windows.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class InstallerProcessIsolationGroup
{
    public const string Name = "Installer process isolation";
}

[Collection(InstallerProcessIsolationGroup.Name)]
public sealed partial class InstallerProcessInspectionTests
{
    [Theory]
    [InlineData(0x1000u, true)] // Query limited information without module, wait, or termination access.
    [InlineData(0x20000u, false)] // Read control without process identity access.
    public async Task MountOwnershipVerifiesExactIdentityWithLimitedRightsAndKeepsUnreadableProcessesProtected(
        uint access, bool canVerify)
    {
        using var fixture = new Fixture();
        using var rclone = fixture.StartProcess("rclone.exe");
        var owned = new OwnedMount(Guid.NewGuid(), rclone.Id, rclone.StartTime.ToUniversalTime(),
            Path.Combine(fixture.Data, "rclone.exe"), "remote:", "R:");
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(rclone, identity.User!.Value, access);
        using var reader = CreateReaderWithoutDebugPrivilege();
        try
        {
            WindowsIdentity.RunImpersonated(reader, () =>
            {
                using var modules = OpenProcess(0x0410, false, rclone.Id);
                Assert.True(modules.IsInvalid);
                Assert.Equal(5, Marshal.GetLastPInvokeError());

                using var processIdentity = MountOwnershipStore.TryOpenVerifiedIdentity(owned, out var issue);
                Assert.Equal(canVerify, processIdentity is not null);
                if (canVerify) Assert.Null(issue);
                else Assert.Contains("identity checks (Windows error 5)", issue, StringComparison.Ordinal);
                Assert.Null(MountOwnershipStore.TryOpenVerifiedIdentity(owned with { ExecutablePath = owned.ExecutablePath + ".old" }, out var imageIssue));
                if (canVerify) Assert.Contains("image path differs", imageIssue, StringComparison.Ordinal);
                var uncertainStart = owned with { StartTimeUtc = owned.StartTimeUtc.AddTicks(-1) };
                Assert.Null(MountOwnershipStore.TryOpenVerifiedIdentity(uncertainStart, out var timeIssue));
                if (canVerify) Assert.Contains("creation time differs", timeIssue, StringComparison.Ordinal);
                Assert.False(MountOwnershipStore.IsDefinitelyGone(uncertainStart));
                Assert.Null(MountOwnershipStore.TryOpenVerified(owned, out var monitorIssue));
                Assert.Contains(canVerify ? "monitor the previous process (Windows error 5)" : "identity checks (Windows error 5)",
                    monitorIssue, StringComparison.Ordinal);
                Assert.False(MountOwnershipStore.IsDefinitelyGone(owned));
                Assert.Equal(canVerify, MountOwnershipStore.IsDefinitelyGone(owned with { StartTimeUtc = owned.StartTimeUtc.AddMinutes(-1) }));
            });
            Assert.False(rclone.HasExited);
        }
        finally
        {
            await rclone.StandardInput.WriteLineAsync("exit");
            await rclone.StandardInput.FlushAsync();
            await rclone.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            // The managed wait can observe the exit code before the kernel
            // process is signaled. Finish natural cleanup before fixture disposal.
            Assert.Equal(0u, WaitForSingleObject(rclone.SafeHandle, 5000));
        }
        // A denied query can remain ambiguous while another handle pins an
        // exited process. Positive exit proof is required only in the queryable case.
        if (canVerify) Assert.True(MountOwnershipStore.IsDefinitelyGone(owned));
    }

    [Fact]
    public async Task RetainedLimitedRightsMountIdentityConfirmsNaturalExitWithoutReopeningPinnedPid()
    {
        using var fixture = new Fixture();
        using var rclone = fixture.StartProcess("rclone.exe");
        var owned = new OwnedMount(Guid.NewGuid(), rclone.Id, rclone.StartTime.ToUniversalTime(),
            Path.Combine(fixture.Data, "rclone.exe"), "remote:", "R:");
        // Another owner keeps a handle to the process even after it exits.
        using var owner = OpenProcess(0x00101000, false, rclone.Id);
        Assert.False(owner.IsInvalid);
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(rclone, identity.User!.Value, 0x1000);
        using var reader = CreateReaderWithoutDebugPrivilege();
        using var retained = WindowsIdentity.RunImpersonated(reader, () => MountOwnershipStore.TryOpenVerifiedIdentity(owned, out _));
        try
        {
            Assert.NotNull(retained);
            Assert.Null(MountOwnershipStore.CheckVerifiedIdentity(owned, retained));
            Assert.Contains("process ID differs", MountOwnershipStore.CheckVerifiedIdentity(owned with { ProcessId = Environment.ProcessId }, retained),
                StringComparison.Ordinal);
            Assert.False(MountOwnershipStore.HasConfirmedExit(retained, out _));
            WindowsIdentity.RunImpersonated(reader, () =>
            {
                using var wait = OpenProcess(0x100000, false, rclone.Id);
                Assert.True(wait.IsInvalid);
            });

            // Reopening by PID can fail while an owner holds the old object. Keep
            // only the already verified handle available to the recovery reader.
            SetProcessAccess(rclone, identity.User.Value, 0x20000);
            WindowsIdentity.RunImpersonated(reader, () =>
            {
                Assert.Null(MountOwnershipStore.TryOpenVerifiedIdentity(owned, out _));
                Assert.Null(MountOwnershipStore.CheckVerifiedIdentity(owned, retained));
                Assert.False(MountOwnershipStore.HasConfirmedExit(retained, out _));
            });
        }
        finally
        {
            await rclone.StandardInput.WriteLineAsync("exit");
            await rclone.StandardInput.FlushAsync();
            Assert.Equal(0u, WaitForSingleObject(owner, 5000));
        }
        WindowsIdentity.RunImpersonated(reader, () =>
        {
            using var reopened = OpenProcess(0x1000, false, rclone.Id);
            Assert.True(reopened.IsInvalid);
            Assert.NotNull(MountOwnershipStore.CheckVerifiedIdentity(owned, retained));
            Assert.True(MountOwnershipStore.HasConfirmedExit(retained, out _));
        });
    }

    [Fact]
    public async Task QueryableUnrelatedProcessWithoutSynchronizationRightsDoesNotBlockMigration()
    {
        using var fixture = new Fixture();
        using var unrelated = fixture.StartProcess(Path.Combine("..", "other-install", "resodrive.exe"));
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(unrelated, identity.User!.Value, 0x1000);
        using var reader = CreateReaderWithoutDebugPrivilege();
        await WindowsIdentity.RunImpersonatedAsync(reader, async () =>
        {
            using var sync = OpenProcess(0x00101000, false, unrelated.Id);
            Assert.True(sync.IsInvalid); // This is the old account filter's false failure.
            Assert.Equal(5, Marshal.GetLastPInvokeError());
            using var query = OpenProcess(0x1000, false, unrelated.Id);
            Assert.False(query.IsInvalid);

            await InstallerProcessInspection.WaitForOtherAccountProcessesExitAsync(fixture.Binaries,
                CancellationToken.None, currentUserOnly: true);
            await InstallerProcessInspection.VerifyStoppedAsync(fixture.Binaries,
                CancellationToken.None, currentUserOnly: true);
            Assert.False(unrelated.HasExited);
        });
    }

    [Fact]
    public async Task StoppingInstalledWindowsDoesNotRequirePermissionToTerminateTheHost()
    {
        using var fixture = new Fixture();
        using var host = fixture.StartProcess("resodrive.exe");
        using var identity = WindowsIdentity.GetCurrent();
        const uint queryAndSynchronize = 0x00101000;
        SetProcessAccess(host, identity.User!.Value, queryAndSynchronize);
        using var reader = CreateReaderWithoutDebugPrivilege();

        await WindowsIdentity.RunImpersonatedAsync(reader, async () =>
        {
            using var query = OpenProcess(queryAndSynchronize, false, host.Id);
            Assert.False(query.IsInvalid);
            using var terminate = OpenProcess(0x0001, false, host.Id);
            Assert.Equal(5, Marshal.GetLastPInvokeError());
            Assert.True(terminate.IsInvalid);

            await InstallerProcessInspection.StopVerifiedUiAsync(
                fixture.Binaries, host.Id, CancellationToken.None);
            Assert.False(host.HasExited);
        });
    }

    [Fact]
    public async Task QueryableMatchedProcessWithoutTerminationRightsStillBlocksAndKeepsData()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        var marker = Path.Combine(fixture.Data, "cache-marker");
        await File.WriteAllTextAsync(marker, "unsent changes");
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(ui, identity.User!.Value, 0x1000);
        using var reader = CreateReaderWithoutDebugPrivilege();
        await WindowsIdentity.RunImpersonatedAsync(reader, async () =>
        {
            // Both account checks can read this matching process without requesting
            // synchronization or termination. A live process still blocks migration.
            await InstallerProcessInspection.WaitForOtherAccountProcessesExitAsync(fixture.Binaries,
                CancellationToken.None, currentUserOnly: true);
            await InstallerProcessInspection.WaitForOtherAccountProcessesExitAsync(fixture.Binaries,
                CancellationToken.None);
            var busy = await Assert.ThrowsAsync<IOException>(() => InstallerProcessInspection.VerifyStoppedAsync(
                fixture.Binaries, CancellationToken.None, currentUserOnly: true));
            Assert.Contains("background work is still running", busy.Message, StringComparison.Ordinal);

            var failure = await Assert.ThrowsAsync<IOException>(() => InstallerProcessInspection.StopVerifiedUiAsync(
                fixture.Binaries, null, CancellationToken.None, currentUserOnly: true));
            Assert.Contains("Windows error 5", failure.InnerException!.Message, StringComparison.Ordinal);
            Assert.Contains("matched installation", failure.InnerException.Message, StringComparison.Ordinal);
            Assert.False(ui.HasExited);
            Assert.Equal("unsent changes", await File.ReadAllTextAsync(marker));
        });
    }

    [Fact]
    public async Task InstallerStillRejectsAnIdentityQueryDenialWithoutMigrationRetries()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(ui, identity.User!.Value, 0x100000);
        using var reader = CreateReaderWithoutDebugPrivilege();
        await WindowsIdentity.RunImpersonatedAsync(reader, async () =>
        {
            var failure = await Assert.ThrowsAsync<IOException>(() =>
                InstallerProcessInspection.WaitForOtherAccountProcessesExitAsync(
                    fixture.Binaries, CancellationToken.None));
            Assert.Contains("could not verify which Windows account", failure.Message, StringComparison.Ordinal);
            Assert.Contains("OpenProcess(query)", failure.InnerException!.Message, StringComparison.Ordinal);
            Assert.Equal(5, Assert.IsType<Win32Exception>(failure.InnerException).NativeErrorCode);
            Assert.False(ui.HasExited);
        });
    }

    [Theory]
    [InlineData(0x100000u, 250)] // SYNCHRONIZE available, identity query denied
    [InlineData(0x100000u, 6000)] // Natural exit later than the old five-second bound
    [InlineData(0x20000u, 250)] // Both identity query and SYNCHRONIZE denied
    public async Task MigrationWaitsForNaturallyExitingProcessWhoseIdentityQueryIsDenied(uint access, int exitDelayMilliseconds)
    {
        using var fixture = new Fixture();
        using var helper = fixture.StartProcess("resodrive.exe");
        var marker = Path.Combine(fixture.Data, "cache-marker");
        await File.WriteAllTextAsync(marker, "unsent changes");
        await File.WriteAllTextAsync(Path.Combine(fixture.Data, "settings.json"), "{\"revision\":17}");
        var destination = fixture.Data + "-migrated";
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(helper, identity.User!.Value, access);
        using var reader = CreateReaderWithoutDebugPrivilege();
        var inspection = WindowsIdentity.RunImpersonatedAsync(reader, async () =>
        {
            using var query = OpenProcess(0x1000, false, helper.Id);
            Assert.True(query.IsInvalid);
            Assert.Equal(5, Marshal.GetLastPInvokeError());
            if (access == 0x20000u)
            {
                using var wait = OpenProcess(0x100000, false, helper.Id);
                Assert.True(wait.IsInvalid);
                Assert.Equal(5, Marshal.GetLastPInvokeError());
            }
            await new UserDataDirectoryMigration(fixture.Data, destination).MigrateAsync(token =>
                InstallationPreparationService.ForUserDataMigration().PrepareAsync(
                    fixture.Binaries, cancellationToken: token));
        });
        await Task.Delay(exitDelayMilliseconds);
        Assert.False(inspection.IsCompleted);
        Assert.False(helper.HasExited);
        Assert.True(Directory.Exists(fixture.Data));
        Assert.False(Directory.Exists(destination));
        Assert.Equal("unsent changes", await File.ReadAllTextAsync(marker));
        await helper.StandardInput.WriteLineAsync("exit");
        await helper.StandardInput.FlushAsync();
        await inspection.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(helper.HasExited);
        Assert.Equal(0, helper.ExitCode);
        Assert.False(Directory.Exists(fixture.Data));
        Assert.Equal("unsent changes", await File.ReadAllTextAsync(Path.Combine(destination, "cache-marker")));
        Assert.Equal("{\"revision\":17}", await File.ReadAllTextAsync(Path.Combine(destination, "settings.json")));
    }

    [Fact]
    public async Task MigrationRechecksMatchingProcessesStartedWhileAnOpaqueProcessExits()
    {
        using var fixture = new Fixture();
        using var helper = fixture.StartProcess(Path.Combine("..", "other-install", "resodrive.exe"));
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(helper, identity.User!.Value, 0x20000);
        using var reader = CreateReaderWithoutDebugPrivilege();
        var inspection = WindowsIdentity.RunImpersonatedAsync(reader, () =>
            InstallerProcessInspection.VerifyStoppedAsync(fixture.Binaries, CancellationToken.None,
                currentUserOnly: true));
        await Task.Delay(250);
        Assert.False(inspection.IsCompleted);
        using var newUi = fixture.StartProcess("resodrive.exe");
        await helper.StandardInput.WriteLineAsync("exit");
        await helper.StandardInput.FlushAsync();
        var error = await Assert.ThrowsAsync<IOException>(() => inspection.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("background work is still running", error.Message, StringComparison.Ordinal);
        Assert.False(newUi.HasExited);
    }

    [Fact]
    public async Task MigrationStillBlocksWhenIdentityAndExitWaitAccessAreBothDenied()
    {
        using var fixture = new Fixture();
        using var helper = fixture.StartProcess("resodrive.exe");
        var marker = Path.Combine(fixture.Data, "cache-marker");
        await File.WriteAllTextAsync(marker, "unsent changes");
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(helper, identity.User!.Value, 0x20000); // READ_CONTROL only
        using var reader = CreateReaderWithoutDebugPrivilege();
        await WindowsIdentity.RunImpersonatedAsync(reader, async () =>
        {
            using var wait = OpenProcess(0x100000, false, helper.Id);
            Assert.True(wait.IsInvalid);
            Assert.Equal(5, Marshal.GetLastPInvokeError());
            var failure = await Assert.ThrowsAsync<IOException>(() =>
                InstallerProcessInspection.WaitForOtherAccountProcessesExitAsync(
                    fixture.Binaries, CancellationToken.None, currentUserOnly: true).WaitAsync(TimeSpan.FromSeconds(55)));
            Assert.Equal(5, Assert.IsType<Win32Exception>(failure.InnerException).NativeErrorCode);
        });
        Assert.False(helper.HasExited);
        Assert.Equal("unsent changes", await File.ReadAllTextAsync(marker));
    }

    [Theory]
    [InlineData(0x100000u)]
    [InlineData(0x20000u)]
    public async Task MigrationCancellationDuringUnreadableProcessWaitPreservesTheProcessAndData(uint access)
    {
        using var fixture = new Fixture();
        using var helper = fixture.StartProcess("resodrive.exe");
        var marker = Path.Combine(fixture.Data, "cache-marker");
        await File.WriteAllTextAsync(marker, "unsent changes");
        using var identity = WindowsIdentity.GetCurrent();
        SetProcessAccess(helper, identity.User!.Value, access);
        using var reader = CreateReaderWithoutDebugPrivilege();
        using var canceled = new CancellationTokenSource();
        await WindowsIdentity.RunImpersonatedAsync(reader, async () =>
        {
            canceled.CancelAfter(TimeSpan.FromMilliseconds(250));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InstallerProcessInspection.WaitForOtherAccountProcessesExitAsync(
                    fixture.Binaries, canceled.Token, currentUserOnly: true));
        });
        Assert.False(helper.HasExited);
        Assert.Equal("unsent changes", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task AbsentHostSkipsThePipeConnectionTimeout()
    {
        using var fixture = new Fixture();
        Assert.False(InstallerProcessInspection.IsHostMutexPresent());
        var response = await new InstallationPreparationService.Runtime()
            .ShutdownAsync(fixture.Binaries, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(response.Succeeded);
        Assert.Equal("host.unavailable", response.ErrorCode);
    }

    [Fact]
    public async Task AbsentHostStillHonorsCallerCancellation()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new InstallationPreparationService.Runtime().ShutdownAsync(fixture.Binaries, cancellation.Token));
    }

    [Fact]
    public async Task PresentHostMutexStillRequiresTheShutdownHandshake()
    {
        using var fixture = new Fixture();
        using var mutex = new Mutex(false, $"Local\\{HostProtocol.GetPipeName(new ApplicationPaths())}", out var created);
        Assert.True(created);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new InstallationPreparationService.Runtime().ShutdownAsync(fixture.Binaries, cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task RealShutdownUploadRejectionLeavesTheVerifiedUiAndCacheAlone()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        var paths = new ApplicationPaths();
        var cacheMarker = Path.Combine(paths.Root, "cache-marker");
        await File.WriteAllTextAsync(cacheMarker, "unsent changes");
        var pipeName = HostProtocol.GetPipeName(paths);
        using var mutex = new Mutex(false, $"Local\\{pipeName}", out var created);
        Assert.True(created);
        using var server = CurrentUserPipe.CreateServer(pipeName);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var preparation = new InstallationPreparationService().PrepareAsync(fixture.Binaries,
            cancellationToken: cancellation.Token);
        await server.WaitForConnectionAsync(cancellation.Token);
        var request = await HostProtocol.ReadAsync<HostRequest>(server, cancellation.Token);
        Assert.NotNull(request);
        Assert.Equal("shutdown", request.Command);
        Assert.True(request.Confirmed);
        Assert.Equal(fixture.Binaries, request.ExpectedHostBaseDirectory);
        await HostProtocol.WriteAsync(server,
            new HostResponse(false, "mount.pending_uploads", "Uploads are still pending."), cancellation.Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => preparation);
        Assert.Contains("Uploads are still pending", error.Message, StringComparison.Ordinal);
        Assert.False(ui.HasExited);
        Assert.Equal("unsent changes", await File.ReadAllTextAsync(cacheMarker));
    }

    [Fact]
    public async Task HostStartingAfterTheFastProbeBlocksOrphanClosure()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        var paths = new ApplicationPaths();
        var cacheMarker = Path.Combine(paths.Root, "cache-marker");
        await File.WriteAllTextAsync(cacheMarker, "unsent changes");
        var runtime = new InstallationPreparationService.Runtime();
        var response = await runtime.ShutdownAsync(fixture.Binaries, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("host.unavailable", response.ErrorCode);

        using var mutex = new Mutex(false, $"Local\\{HostProtocol.GetPipeName(paths)}", out var created);
        Assert.True(created);
        await Assert.ThrowsAsync<IOException>(() => runtime.StopOrphanedUiAsync(fixture.Binaries, CancellationToken.None));
        Assert.False(ui.HasExited);
        Assert.Equal("unsent changes", await File.ReadAllTextAsync(cacheMarker));
    }

    [Fact]
    public async Task VerifiedIsolatedUiCanBeClosed()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        Assert.False(ui.HasExited);

        await InstallerProcessInspection.StopVerifiedUiAsync(fixture.Binaries, null, CancellationToken.None);

        Assert.True(ui.HasExited);
    }

    [Fact]
    public async Task OtherAccountWaitLeavesSameAccountUiRunning()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");

        await InstallerProcessInspection.WaitForOtherAccountProcessesExitAsync(
            fixture.Binaries, CancellationToken.None);

        Assert.False(ui.HasExited);
    }

    [Fact]
    public async Task ExistingHostMutexBlocksUiClosure()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        await Task.Run(() =>
        {
            using var mutex = new Mutex(true, $"Local\\{HostProtocol.GetPipeName(new ApplicationPaths())}", out var created);
            Assert.True(created);
            try
            {
                Assert.Throws<IOException>(() =>
                    InstallerProcessInspection.StopOrphanedUiAsync(fixture.Binaries, CancellationToken.None)
                        .GetAwaiter().GetResult());
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        });
        Assert.False(ui.HasExited);
    }

    [Fact]
    public async Task LivePrivateRcloneBlocksUiClosure()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        using var rclone = fixture.StartProcess(Path.Combine("components", "rclone", "rclone.exe"));

        await Assert.ThrowsAsync<IOException>(() =>
            InstallerProcessInspection.StopOrphanedUiAsync(fixture.Binaries, CancellationToken.None));

        Assert.False(ui.HasExited);
        Assert.False(rclone.HasExited);
    }

    [Fact]
    public async Task OrphanedManagedRcloneAtAnotherRootStillBlocksUiClosure()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        using var orphan = fixture.StartProcess(Path.Combine("..", "other-data",
            "components", "rclone", "rclone.exe"));

        await Assert.ThrowsAsync<IOException>(() =>
            InstallerProcessInspection.StopOrphanedUiAsync(fixture.Binaries, CancellationToken.None));

        Assert.False(ui.HasExited);
        Assert.False(orphan.HasExited);
    }

    [Fact]
    public void OnlyMatchingAuthenticatedLiveHostEvidenceCanExemptAnotherRoot()
    {
        var parentDirectory = Path.Combine(Path.GetTempPath(), "other-installation");
        var childStart = DateTime.UtcNow;
        var parentStart = childStart.AddSeconds(-10);
        var accepted = new HostResponse(true, HostBaseDirectory: parentDirectory, HostProcessId: 42);

        Assert.True(InstallerProcessInspection.MatchesAuthenticatedHostEvidence(
            42, childStart, 42, parentStart, parentDirectory, accepted));
        Assert.False(InstallerProcessInspection.MatchesAuthenticatedHostEvidence(
            43, childStart, 42, parentStart, parentDirectory, accepted));
        Assert.False(InstallerProcessInspection.MatchesAuthenticatedHostEvidence(
            42, childStart, 42, childStart.AddSeconds(1), parentDirectory, accepted));
        Assert.False(InstallerProcessInspection.MatchesAuthenticatedHostEvidence(
            42, childStart, 42, parentStart, parentDirectory,
            accepted with { HostProcessId = 43 }));
        Assert.False(InstallerProcessInspection.MatchesAuthenticatedHostEvidence(
            42, childStart, 42, parentStart, parentDirectory,
            accepted with { HostBaseDirectory = Path.Combine(Path.GetTempPath(), "wrong-installation") }));
    }

    [Fact]
    public void HostRoleAndRcloneConfigMustBeExactAndUnambiguous()
    {
        var root = Path.Combine(Path.GetTempPath(), "resodrive-lineage-test");
        var host = Path.Combine(root, "resodrive.exe");
        var rclone = Path.Combine(root, "components", "rclone", "rclone.exe");
        var config = Path.Combine(root, "rclone.conf");
        var otherConfig = Path.Combine(root, "other.conf");

        Assert.True(InstallerProcessInspection.IsHostCommandLine($"\"{host}\" --host", host));
        Assert.False(InstallerProcessInspection.IsHostCommandLine($"\"{host}\" --show", host));
        Assert.True(InstallerProcessInspection.HasExpectedConfig(
            $"\"{rclone}\" copy source remote: --config \"{config}\"", rclone, config));
        Assert.False(InstallerProcessInspection.HasExpectedConfig(
            $"\"{rclone}\" copy source remote: --config \"{config}\" --config \"{otherConfig}\"",
            rclone, config));
        Assert.False(InstallerProcessInspection.HasExpectedConfig(
            $"\"{rclone}\" copy source remote:", rclone, config));
    }

    [Fact]
    public async Task UnknownCommandLineBlocksUiClosure()
    {
        using var fixture = new Fixture();
        using var unknown = fixture.StartProcess("resodrive.exe", "/k");

        await Assert.ThrowsAsync<IOException>(() =>
            InstallerProcessInspection.StopOrphanedUiAsync(fixture.Binaries, CancellationToken.None));

        Assert.False(unknown.HasExited);
    }

    [Fact]
    public async Task HostRoleWithoutMutexIsNeverClosedAsUi()
    {
        using var fixture = new Fixture();
        using var host = fixture.StartProcess("resodrive.exe", "/k --host");

        await Assert.ThrowsAsync<IOException>(() =>
            InstallerProcessInspection.StopVerifiedUiAsync(fixture.Binaries, null, CancellationToken.None));

        Assert.False(host.HasExited);
    }

    [Fact]
    public async Task UserDataMigrationStillRefusesUnverifiedHostAndActiveUploadProcess()
    {
        using var fixture = new Fixture();
        using var host = fixture.StartProcess("resodrive.exe", "/k --host");
        await Assert.ThrowsAsync<IOException>(() =>
            InstallerProcessInspection.StopVerifiedUiAsync(fixture.Binaries, null, CancellationToken.None, currentUserOnly: true));
        Assert.False(host.HasExited);
        using var rclone = fixture.StartProcess(Path.Combine("components", "rclone", "rclone.exe"));
        await Assert.ThrowsAsync<IOException>(() =>
            InstallerProcessInspection.StopOrphanedUiAsync(fixture.Binaries, CancellationToken.None, currentUserOnly: true));
        Assert.False(host.HasExited);
        Assert.False(rclone.HasExited);
    }

    [Fact]
    public async Task CorruptOwnershipRecordBlocksOrphanRecovery()
    {
        using var fixture = new Fixture();
        using var ui = fixture.StartProcess("resodrive.exe");
        File.WriteAllText(new ApplicationPaths().OwnershipFile, "not json");

        var error = await Assert.ThrowsAsync<IOException>(() =>
            InstallerProcessInspection.StopOrphanedUiAsync(fixture.Binaries, CancellationToken.None));

        Assert.Contains("recorded mount processes", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(ui.HasExited);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly List<(Process Process, SafeProcessHandle Handle)> _processes = [];
        private readonly string? _oldRoot = Environment.GetEnvironmentVariable("RDRIVE_DATA_DIR");
        private readonly string _root = Path.Combine(Path.GetTempPath(), "resodrive-installer-tests-" + Guid.NewGuid().ToString("N"));

        internal Fixture()
        {
            Binaries = Path.Combine(_root, "binaries");
            Data = Path.Combine(_root, "data");
            Directory.CreateDirectory(Binaries);
            Directory.CreateDirectory(Data);
            Environment.SetEnvironmentVariable("RDRIVE_DATA_DIR", Data);
        }

        internal string Binaries { get; }
        internal string Data { get; }

        internal Process StartProcess(string relativePath, string? arguments = null)
        {
            var executable = Path.Combine(relativePath.Equals("resodrive.exe", StringComparison.OrdinalIgnoreCase) ?
                Binaries : Data, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), executable);
            var startInfo = new ProcessStartInfo(executable, arguments ?? string.Empty)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Fixture process failed to start.");
            // The caller disposes its Process before this fixture. Retain separate
            // cleanup rights now, before tests restrict the disposable child's ACL.
            var retained = OpenProcess(0x00101001, false, process.Id);
            Assert.False(retained.IsInvalid);
            _processes.Add((process, retained));
            var ready = "resodrive-inspection-ready-" + Guid.NewGuid().ToString("N");
            process.StandardInput.WriteLine("echo " + ready);
            process.StandardInput.Flush();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var signaled = false;
            while (process.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult() is { } line)
                if (line.Trim() == ready) { signaled = true; break; }
            timeout.Token.ThrowIfCancellationRequested();
            Assert.True(signaled, "The disposable child did not signal readiness.");
            Assert.False(process.HasExited);
            return process;
        }

        public void Dispose()
        {
            foreach (var (process, handle) in _processes)
            {
                try
                {
                    // Only this fixture's copied cmd.exe children are terminated
                    // during cleanup, using handles retained before identity tests.
                    if (WaitForSingleObject(handle, 0) == 258)
                    {
                        Assert.True(TerminateProcess(handle, 1));
                        Assert.Equal(0u, WaitForSingleObject(handle, 5000));
                    }
                }
                finally { handle.Dispose(); process.Dispose(); }
            }
            Environment.SetEnvironmentVariable("RDRIVE_DATA_DIR", _oldRoot);
            var temporaryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var fullRoot = Path.GetFullPath(_root);
            if (!fullRoot.StartsWith(temporaryRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(fullRoot).StartsWith("resodrive-installer-tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing to remove a test directory outside the expected temporary root.");
            for (var attempt = 0; attempt < 20 && Directory.Exists(fullRoot); attempt++)
            {
                try { Directory.Delete(fullRoot, recursive: true); }
                catch (Exception exception) when (attempt < 19 && exception is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(250); // Windows may briefly retain the terminated test image.
                }
            }
        }
    }

    private static void SetProcessAccess(Process child, string userSid, uint access)
    {
        // Only this disposable child's DACL changes. Its original start handle
        // retains cleanup rights even after the query-only ACL is applied.
        Assert.True(ConvertStringSecurityDescriptorToSecurityDescriptorW(
            $"D:P(A;;0x{access:X};;;{userSid})", 1, out var descriptor, out _));
        try { Assert.True(SetKernelObjectSecurity(child.SafeHandle, 4, descriptor)); }
        finally { _ = LocalFree(descriptor); }
    }

    private static SafeAccessTokenHandle CreateReaderWithoutDebugPrivilege()
    {
        // Hosted runners can have SeDebugPrivilege enabled, bypassing process
        // DACLs. Restrict a private impersonation token, never the runner's token.
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        Assert.True(DuplicateTokenEx(identity.AccessToken, 0x002C, IntPtr.Zero, 2, 2, out var reader));
        try
        {
            Assert.True(LookupPrivilegeValueW(null, "SeDebugPrivilege", out var privilege));
            var privileges = new TokenPrivileges { Count = 1, Privilege = privilege, Attributes = 0 };
            Assert.True(AdjustTokenPrivileges(reader, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero));
            var error = Marshal.GetLastPInvokeError();
            Assert.True(error is 0 or 1300); // ERROR_NOT_ALL_ASSIGNED: absent is already disabled.
            return reader;
        }
        catch { reader.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint Count;
        public Luid Privilege;
        public uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(SafeAccessTokenHandle source, uint access, IntPtr attributes,
        uint impersonationLevel, uint tokenType, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out Luid privilege);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(SafeAccessTokenHandle token,
        [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TokenPrivileges privileges, uint length,
        IntPtr previous, IntPtr returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle handle, uint exitCode);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string descriptor, uint revision, out IntPtr securityDescriptor, out uint size);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetKernelObjectSecurity(SafeProcessHandle handle, uint information, IntPtr descriptor);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr memory);
}
