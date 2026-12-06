using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows.Tests;

public sealed class RcloneMountCoordinatorLifetimeTests
{
    [Fact]
    public async Task ReleasingAFaultedHostPreservesLiveProcessAndRecoveryJournal()
    {
        await using var fixture = new Fixture();
        await fixture.SeedPendingCacheAsync(fixture.Definition);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
            { UseShellExecute = false, CreateNoWindow = true })!;
        using var witness = Process.GetProcessById(process.Id);
        var version = File.ReadAllText(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json"));
        using (var ownership = new MountOwnershipStore(fixture.Paths))
            await ownership.UpsertAsync(new OwnedMount(fixture.Definition.Id.Value, process.Id,
                process.StartTime.ToUniversalTime(), Path.Combine(Environment.SystemDirectory, "cmd.exe"), "fixture:", "R:"), CancellationToken.None);
        var observer = fixture.ObserveAsync(fixture.AddSession(process, fixture.Definition));
        try
        {
            await fixture.DisposeCoordinatorAsync(forRestart: true);
            await observer.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(witness.HasExited);
            Assert.Equal(version, await File.ReadAllTextAsync(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
            using var recovered = new MountOwnershipStore(fixture.Paths);
            Assert.Equal(witness.Id, Assert.Single(await recovered.LoadAsync(CancellationToken.None)).ProcessId);
        }
        finally
        {
            if (!witness.HasExited) witness.Kill(entireProcessTree: true);
            await witness.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task HealthyDriveKeepsPollingWhileAnotherReadinessProbeIsBlocked()
    {
        await using var fixture = new Fixture();
        var slow = fixture.Definition;
        var healthy = slow with { Id = MountId.New(), DisplayName = "Healthy drive", RemoteName = "healthy", Target = new MountTarget.Drive('S') };
        Assert.True((await fixture.Coordinator.ReconcileAsync([slow, healthy])).Succeeded);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
            { UseShellExecute = false, CreateNoWindow = true })!;
        fixture.AddSession(process, slow);
        fixture.AddSession(process, healthy);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthyChecks = 0;
        var slowChecks = 0;
        fixture.Inventory.CheckMounted = async target =>
        {
            if (target == slow.Target)
            {
                Interlocked.Increment(ref slowChecks);
                entered.TrySetResult();
                return await release.Task;
            }
            return Interlocked.Increment(ref healthyChecks) == 1;
        };
        var errors = new ConcurrentQueue<Exception>();
        try
        {
            fixture.Coordinator.QueueHealthChecks(errors.Enqueue);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => fixture.Coordinator.GetSnapshots().Any(snapshot =>
                snapshot.MountId == healthy.Id && snapshot.Lifecycle == MountLifecycle.Mounted));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (fixture.Coordinator.GetSnapshots().Single(snapshot => snapshot.MountId == healthy.Id).Lifecycle != MountLifecycle.Degraded)
            {
                fixture.Coordinator.QueueHealthChecks(errors.Enqueue);
                await Task.Delay(10, deadline.Token);
            }
            Assert.False(release.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref slowChecks));
            Assert.Empty(errors);
        }
        finally
        {
            release.TrySetResult(false);
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task StartupQueuesCacheInspectionWithoutWaitingOnTheDriveGate()
    {
        await using var fixture = new Fixture();
        var drive = fixture.Definition with { AutoMount = AutoMountPolicy.OnApplicationStart };
        await fixture.SeedPendingCacheAsync(drive);
        var gate = (SemaphoreSlim)typeof(RcloneMountCoordinator)
            .GetMethod("OperationGate", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(fixture.Coordinator, [drive.Id])!;
        Func<CancellationToken, Task<OperationResult>>? start = null;
        await gate.WaitAsync();
        try
        {
            var result = await fixture.Coordinator.ReconcileAsync([drive], (id, operation) =>
            {
                Assert.Equal(drive.Id, id);
                start = operation;
            }, CancellationToken.None, queueStartupCacheChecks: true).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(result.Succeeded);
            Assert.NotNull(start);
        }
        finally { gate.Release(); }
        var recovery = await start!(CancellationToken.None);
        Assert.Equal("rclone.not_found", recovery.Error?.Code);
    }

    [Fact]
    public async Task CacheWatcherInvalidatesOnlyItsDriveAndIdlePollingWaitsForAChange()
    {
        await using var fixture = new Fixture();
        var first = fixture.Definition;
        var second = first with { Id = MountId.New(), DisplayName = "Second disposable drive", RemoteName = "second", Target = new MountTarget.Drive('S') };
        Assert.True((await fixture.Coordinator.ReconcileAsync([first, second])).Succeeded);
        var watcher = Field<FileSystemWatcher>(Field<MountCacheWatcher>(fixture.Coordinator, "_cacheWatcher"), "_metadataWatcher");
        watcher.EnableRaisingEvents = false;
        var firstMeta = Path.Combine(fixture.Paths.Cache, "vfsMeta", "first");
        var secondMeta = Path.Combine(fixture.Paths.Cache, "vfsMeta", "second");
        Directory.CreateDirectory(firstMeta);
        Directory.CreateDirectory(secondMeta);
        using var process = await ExitedProcessAsync();
        var firstSession = fixture.AddSession(process, first);
        var secondSession = fixture.AddSession(process, second);
        var snapshots = Field<ConcurrentDictionary<MountId, MountSnapshot>>(fixture.Coordinator, "_snapshots");
        foreach (var (definition, session, metadata) in new[] { (first, firstSession, firstMeta), (second, secondSession, secondMeta) })
        {
            var clean = new VfsTransferStatus(0, 0, 0, 0, false) { MetadataPath = metadata };
            session.GetType().GetProperty("LastTransfers")!.SetValue(session, clean);
            snapshots[definition.Id] = new MountSnapshot { MountId = definition.Id, Lifecycle = MountLifecycle.Mounted }
                .WithTransfers(new(clean, null));
        }
        watcher.EnableRaisingEvents = true;
        // A healthy idle observation avoids another filesystem/control inspection.
        await fixture.Coordinator.RefreshHealthAsync();
        Assert.All(snapshots.Values, snapshot => Assert.False(snapshot.UploadStatusStale));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Coordinator.UploadStatusInvalidated += (_, _) =>
        {
            if (snapshots[first.Id].UploadStatusChecking) changed.TrySetResult();
        };
        await File.WriteAllTextAsync(Path.Combine(firstMeta, "file"), "{\"Dirty\":true,\"Size\":100}");
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(snapshots[first.Id].UploadStatusStale);
        Assert.True(snapshots[first.Id].UploadStatusChecking);
        Assert.False(snapshots[second.Id].UploadStatusStale);
        Assert.False(snapshots[second.Id].UploadStatusChecking);
        Assert.False((await fixture.Coordinator.CheckPendingUploadsForMountAsync(first.Id)).Succeeded);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RestartBudgetResetsOnlyAfterContinuouslyReadyObservations(bool loseReadiness, bool suspendHealthChecks)
    {
        var clock = new HealthClock();
        await using var fixture = new Fixture(clock);
        var drive = fixture.Definition with { Restart = fixture.Definition.Restart with { MaximumAttempts = 2 } };
        Assert.True((await fixture.Coordinator.ReconcileAsync([drive])).Succeeded);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var session = fixture.AddSession(process, drive);
        var ready = true;
        var exited = false;
        fixture.Inventory.CheckMounted = _ => Task.FromResult(ready);
        var attempts = Field<ConcurrentDictionary<MountId, int>>(fixture.Coordinator, "_restartAttempts");
        attempts[drive.Id] = 2;
        try
        {
            await fixture.Coordinator.RefreshHealthAsync();
            clock.Advance(TimeSpan.FromSeconds(1));
            ready = !loseReadiness;
            await fixture.Coordinator.RefreshHealthAsync();
            Assert.Equal(2, attempts[drive.Id]);

            clock.Advance(TimeSpan.FromSeconds(suspendHealthChecks ? 20 : 1));
            ready = true;
            await fixture.Coordinator.RefreshHealthAsync();
            if (loseReadiness || suspendHealthChecks)
            {
                Assert.Equal(2, attempts[drive.Id]);
                clock.Advance(TimeSpan.FromSeconds(2));
                await fixture.Coordinator.RefreshHealthAsync();
            }

            Assert.False(attempts.ContainsKey(drive.Id));
            process.Kill();
            await process.WaitForExitAsync();
            exited = true;
            await fixture.ObserveAsync(session).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, attempts[drive.Id]);
        }
        finally
        {
            if (!exited)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    [Theory]
    [InlineData("clean", true)]
    [InlineData("dirty", false)]
    [InlineData("unknown", false)]
    public async Task AStuckOrdinaryDriveOffersConfirmedRecoveryOnlyAfterSustainedFailureAndVerifiedCache(
        string dataState, bool expectRecovery)
    {
        var clock = new HealthClock();
        await using var fixture = new Fixture(clock);
        var drive = fixture.Definition;
        Assert.True((await fixture.Coordinator.ReconcileAsync([drive])).Succeeded);
        await fixture.SeedPendingCacheAsync(drive);
        using var process = await ExitedProcessAsync();
        var session = fixture.AddSession(process, drive, withControl: true);
        var metadataPath = Field<MountRecoveryStore>(fixture.Coordinator, "_recovery").Find(drive.Id)!.MetadataPath;
        var transfer = dataState == "unknown" ? null : new VfsTransferStatus(0, 0, 0, 0, false)
        {
            MetadataPath = metadataPath,
            Dirty = dataState == "dirty" ? 1 : 0,
        };
        var publish = typeof(RcloneMountCoordinator)
            .GetMethod("PublishTransfers", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var snapshot = new MountSnapshot { MountId = drive.Id, Lifecycle = MountLifecycle.Degraded };
        for (var observation = 0; observation <= 12; observation++)
        {
            publish.Invoke(fixture.Coordinator, [session, snapshot,
                new MountUploadObservation(transfer, null) { Generation = Field<long>(session, "CacheGeneration") }, false]);
            Assert.Equal(expectRecovery && observation == 12, Assert.Single(fixture.Coordinator.GetSnapshots()).CacheRecoverySuggested);
            clock.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task ConfirmedRecoveryOfAnUnreadyOrdinaryDriveStillRequiresSavedProcessIdentity()
    {
        await using var fixture = new Fixture();
        var drive = fixture.Definition;
        Assert.True((await fixture.Coordinator.ReconcileAsync([drive])).Succeeded);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        fixture.AddSession(process, drive);
        fixture.Inventory.CheckMounted = _ => Task.FromResult(false);
        try
        {
            var recovery = await fixture.Coordinator.RecoverCacheAndMountAsync(drive.Id);
            Assert.Equal("cache.recovery_process_unavailable", recovery.Error?.Code);
            Assert.Contains("ownership record", recovery.Error!.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitObserverUsesCurrentPolicyAndKeepsRecoveryPausedAcrossReconciliation(bool lowerAttemptLimit)
    {
        await using var fixture = new Fixture();
        var original = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([original]);
        await fixture.SeedPendingCacheAsync(original);
        if (lowerAttemptLimit)
            Field<ConcurrentDictionary<MountId, int>>(fixture.Coordinator, "_restartAttempts")[original.Id] = 1;
        using var process = await ExitedProcessAsync();
        var session = fixture.AddSession(process, original);
        var policy = lowerAttemptLimit ? original.Restart with { MaximumAttempts = 1 } : original.Restart with { Enabled = false };
        var replacement = original with { Restart = policy };
        await fixture.Coordinator.ReconcileAsync([replacement]);

        await fixture.ObserveAsync(session).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(MountLifecycle.Failed, Assert.Single(fixture.Coordinator.GetSnapshots()).Lifecycle);
        await fixture.Coordinator.ReconcileAsync([replacement]);
        await fixture.Coordinator.ReconcileAsync([replacement with { AutoMount = AutoMountPolicy.OnApplicationStart }]);
        var snapshot = Assert.Single(fixture.Coordinator.GetSnapshots());
        Assert.Equal(MountLifecycle.Failed, snapshot.Lifecycle);
        Assert.True(snapshot.UploadRecoveryRequired);
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
        Assert.Equal(0, fixture.Inventory.StartChecks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRestartHonorsPolicyChangesWithoutDiscardingRecovery(bool lowerAttemptLimit)
    {
        await using var fixture = new Fixture();
        var original = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([original]);
        await fixture.SeedPendingCacheAsync(original);
        if (lowerAttemptLimit)
            Field<ConcurrentDictionary<MountId, int>>(fixture.Coordinator, "_restartAttempts")[original.Id] = 1;
        using var process = await ExitedProcessAsync();
        var observer = fixture.ObserveAsync(fixture.AddSession(process, original));
        await WaitUntilAsync(() => fixture.Coordinator.GetSnapshots().Single().Lifecycle == MountLifecycle.WaitingToRestart);
        var policy = lowerAttemptLimit ? original.Restart with { MaximumAttempts = 1 } : original.Restart with { Enabled = false };
        var replacement = original with { Restart = policy };
        await fixture.Coordinator.ReconcileAsync([replacement]);

        await observer.WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = Assert.Single(fixture.Coordinator.GetSnapshots());
        Assert.Equal(MountLifecycle.Stopped, snapshot.Lifecycle);
        Assert.True(snapshot.UploadRecoveryRequired);
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
        Assert.Equal(0, fixture.Inventory.StartChecks);
        await fixture.Coordinator.ReconcileAsync([replacement]);
        snapshot = Assert.Single(fixture.Coordinator.GetSnapshots());
        Assert.Equal(MountLifecycle.Stopped, snapshot.Lifecycle);
        Assert.True(snapshot.UploadRecoveryRequired);
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
        Assert.Equal(0, fixture.Inventory.StartChecks);

        // A failed manual preflight preserves the pause and exhausted retry budget.
        // The disposable fixture intentionally has no rclone binary.
        var manual = await fixture.Coordinator.StartAsync(original.Id);
        Assert.Equal("rclone.not_found", manual.Error?.Code);
        var attempts = Field<ConcurrentDictionary<MountId, int>>(fixture.Coordinator, "_restartAttempts");
        Assert.True(attempts.ContainsKey(original.Id));
        Assert.True(RecoveryIsPaused(fixture.Coordinator, original.Id));
        await fixture.Coordinator.ReconcileAsync([replacement]);
        Assert.Equal(MountLifecycle.Failed, Assert.Single(fixture.Coordinator.GetSnapshots()).Lifecycle);
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledManualStartPreservesExplicitRecoveryPause(bool cancelWhileWaiting)
    {
        await using var fixture = new Fixture();
        var definition = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([definition]);
        await fixture.SeedPendingCacheAsync(definition);
        Assert.True((await fixture.Coordinator.StopAsync(definition.Id, allowPendingUploads: true)).Succeeded);
        var before = Assert.Single(fixture.Coordinator.GetSnapshots());
        var gate = OperationGate(fixture);
        using var cancellation = new CancellationTokenSource();
        if (cancelWhileWaiting) await gate.WaitAsync();
        else cancellation.Cancel();
        try
        {
            var start = fixture.Coordinator.StartAsync(definition.Id, cancellation.Token);
            if (cancelWhileWaiting)
            {
                Assert.False(start.IsCompleted);
                cancellation.Cancel();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { if (cancelWhileWaiting) gate.Release(); }

        await fixture.Coordinator.ReconcileAsync([definition]);

        Assert.Equal(before, Assert.Single(fixture.Coordinator.GetSnapshots()));
        Assert.True(RecoveryIsPaused(fixture.Coordinator, definition.Id));
        Assert.Equal(0, fixture.Inventory.StartChecks);
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
        Assert.NotNull(Field<MountRecoveryStore>(fixture.Coordinator, "_recovery").Find(definition.Id));
    }

    [Fact]
    public async Task FailedManualPreflightAndAutomaticRecoveryPreserveExplicitPause()
    {
        await using var fixture = new Fixture();
        var definition = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([definition]);
        await fixture.SeedPendingCacheAsync(definition);
        Assert.True((await fixture.Coordinator.StopAsync(definition.Id, allowPendingUploads: true)).Succeeded);

        var start = await fixture.Coordinator.StartAsync(definition.Id);

        Assert.Equal("rclone.not_found", start.Error?.Code);
        Assert.True(RecoveryIsPaused(fixture.Coordinator, definition.Id));
        var before = Assert.Single(fixture.Coordinator.GetSnapshots());
        var intentType = typeof(RcloneMountCoordinator).GetNestedType("StartIntent", BindingFlags.NonPublic)!;
        var automatic = (Task<OperationResult>)typeof(RcloneMountCoordinator)
            .GetMethod("StartInternalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Coordinator, [definition.Id, Enum.Parse(intentType, "CacheRecovery"), CancellationToken.None])!;
        Assert.True((await automatic).Succeeded);
        await fixture.Coordinator.ReconcileAsync([definition]);
        Assert.Equal(before, Assert.Single(fixture.Coordinator.GetSnapshots()));
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
        Assert.Equal(0, fixture.Inventory.StartChecks);
    }

    [Fact]
    public async Task CancellationDuringManualPreflightPreservesRecoveryPause()
    {
        await using var fixture = new Fixture();
        var definition = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([definition]);
        await File.WriteAllTextAsync(fixture.Paths.ConfigFile, "[fixture]\ntype = local\n");
        await fixture.SeedPendingCacheAsync(definition);
        Assert.True((await fixture.Coordinator.StopAsync(definition.Id, allowPendingUploads: true)).Succeeded);
        var before = Assert.Single(fixture.Coordinator.GetSnapshots());
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.Paths.RcloneExecutable)!);
        await File.WriteAllTextAsync(fixture.Paths.RcloneExecutable, "Disposable preflight fixture; never executed");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Inventory.BeforeStartCheck = token =>
        {
            entered.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var cancellation = new CancellationTokenSource();
        var start = fixture.Coordinator.StartAsync(definition.Id, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));

        await fixture.Coordinator.ReconcileAsync([definition]);

        Assert.Equal(before, Assert.Single(fixture.Coordinator.GetSnapshots()));
        Assert.True(RecoveryIsPaused(fixture.Coordinator, definition.Id));
        Assert.Equal(1, fixture.Inventory.StartChecks);
        Assert.NotNull(Field<MountRecoveryStore>(fixture.Coordinator, "_recovery").Find(definition.Id));
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
    }

    [Fact]
    public async Task AcceptedManualStartOfLiveSessionClearsPauseAndRetryBudget()
    {
        await using var fixture = new Fixture();
        var definition = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([definition]);
        await fixture.SeedPendingCacheAsync(definition);
        Assert.True((await fixture.Coordinator.StopAsync(definition.Id, allowPendingUploads: true)).Succeeded);
        var attempts = Field<ConcurrentDictionary<MountId, int>>(fixture.Coordinator, "_restartAttempts");
        attempts[definition.Id] = 3;
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
            { UseShellExecute = false, CreateNoWindow = true })!;
        fixture.AddSession(process, definition);
        try
        {
            Assert.True((await fixture.Coordinator.StartAsync(definition.Id)).Succeeded);
            Assert.False(RecoveryIsPaused(fixture.Coordinator, definition.Id));
            Assert.False(attempts.ContainsKey(definition.Id));
            Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
        }
        finally
        {
            Assert.True((await fixture.Coordinator.StopAsync(definition.Id, allowPendingUploads: true)).Succeeded);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeliberatePolicyChangeCanResumeOnlyAPolicyPausedRecovery(bool lowerAttemptLimit)
    {
        await using var fixture = new Fixture();
        var original = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([original]);
        await fixture.SeedPendingCacheAsync(original);
        if (lowerAttemptLimit)
            Field<ConcurrentDictionary<MountId, int>>(fixture.Coordinator, "_restartAttempts")[original.Id] = 1;
        using var process = await ExitedProcessAsync();
        var session = fixture.AddSession(process, original);
        var pausedPolicy = lowerAttemptLimit ? original.Restart with { MaximumAttempts = 1 } : original.Restart with { Enabled = false };
        await fixture.Coordinator.ReconcileAsync([original with { Restart = pausedPolicy }]);
        await fixture.ObserveAsync(session).WaitAsync(TimeSpan.FromSeconds(5));

        var resumedPolicy = pausedPolicy with { Enabled = true, MaximumAttempts = 3 };
        await fixture.Coordinator.ReconcileAsync([original with { Restart = resumedPolicy }]);

        var snapshot = Assert.Single(fixture.Coordinator.GetSnapshots());
        Assert.Equal(MountLifecycle.Failed, snapshot.Lifecycle);
        Assert.Contains("rclone.exe could not be found", snapshot.StatusText, StringComparison.Ordinal);
        Assert.False(Field<ConcurrentDictionary<MountId, int>>(fixture.Coordinator, "_restartAttempts").ContainsKey(original.Id));
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
    }

    [Fact]
    public async Task ADelayedRetryAndPolicyEditDoNotUndoAnExplicitDisconnectWithPendingRecovery()
    {
        await using var fixture = new Fixture();
        var original = fixture.Definition;
        await fixture.Coordinator.ReconcileAsync([original]);
        await fixture.SeedPendingCacheAsync(original);
        using var process = await ExitedProcessAsync();
        var observer = fixture.ObserveAsync(fixture.AddSession(process, original));
        await WaitUntilAsync(() => fixture.Coordinator.GetSnapshots().Single().Lifecycle == MountLifecycle.WaitingToRestart);
        Assert.True((await fixture.Coordinator.StopAsync(original.Id, allowPendingUploads: true)).Succeeded);
        await observer.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.Coordinator.ReconcileAsync([original with { Restart = original.Restart with { MaximumAttempts = 3 } }]);

        var snapshot = Assert.Single(fixture.Coordinator.GetSnapshots());
        Assert.Equal(MountLifecycle.Stopped, snapshot.Lifecycle);
        Assert.True(snapshot.UploadRecoveryRequired);
        Assert.Equal(0, fixture.Inventory.StartChecks);
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
    }

    [Fact]
    public async Task PolicyPauseDoesNotPreventCrashRecoveryInANewCoordinatorLifetime()
    {
        await using var fixture = new Fixture();
        var original = fixture.Definition;
        var replacement = original with { Restart = original.Restart with { Enabled = false } };
        await fixture.Coordinator.ReconcileAsync([original]);
        await fixture.SeedPendingCacheAsync(original);
        using var process = await ExitedProcessAsync();
        var session = fixture.AddSession(process, original);
        await fixture.Coordinator.ReconcileAsync([replacement]);
        await fixture.ObserveAsync(session).WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.DisposeCoordinatorAsync();

        await using var recovered = new RcloneMountCoordinator(fixture.Paths.RcloneExecutable, fixture.Paths.ConfigFile,
            fixture.Paths, new CountingInventory());
        await recovered.ReconcileAsync([replacement]);

        var snapshot = Assert.Single(recovered.GetSnapshots());
        Assert.Equal(MountLifecycle.Failed, snapshot.Lifecycle);
        Assert.Contains("rclone.exe could not be found", snapshot.StatusText, StringComparison.Ordinal);
        Assert.True(snapshot.UploadRecoveryRequired);
        Assert.True(File.Exists(Path.Combine(fixture.Paths.Root, "mount-upload-recovery.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposalWaitsForEveryObserverToReleaseTheActualOperationGate(bool failedObserver)
    {
        await using var fixture = new Fixture();
        var gate = OperationGate(fixture);
        var lifetime = Field<CancellationTokenSource>(fixture.Coordinator, "_lifetime");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task ObserveAsync()
        {
            await gate.WaitAsync();
            entered.SetResult();
            try
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token); }
                catch (OperationCanceledException) { cancellationObserved.SetResult(); }
                await release.Task;
            }
            finally { gate.Release(); }
        }
        var observer = ObserveAsync();
        fixture.Coordinator.TrackExitObserver(observer);
        if (failedObserver)
            fixture.Coordinator.TrackExitObserver(Task.FromException(new IOException("Disposable observer failure")));
        await entered.Task;
        var disposal = fixture.DisposeCoordinatorAsync();
        try
        {
            await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(disposal.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await observer.WaitAsync(TimeSpan.FromSeconds(5));
        if (failedObserver)
            await Assert.ThrowsAsync<IOException>(() => disposal.WaitAsync(TimeSpan.FromSeconds(5)));
        else await disposal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(instance)!;

    private static SemaphoreSlim OperationGate(Fixture fixture) =>
        (SemaphoreSlim)typeof(RcloneMountCoordinator).GetMethod("OperationGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Coordinator, [fixture.Definition.Id])!;

    private static bool RecoveryIsPaused(RcloneMountCoordinator coordinator, MountId id)
    {
        var pauses = Field<object>(coordinator, "_pausedRecovery");
        return (bool)pauses.GetType().GetMethod("ContainsKey")!.Invoke(pauses, [id])!;
    }

    private static async Task<Process> ExitedProcessAsync()
    {
        var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 7") { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return process;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private bool _disposed;
        public ApplicationPaths Paths { get; } = new(Path.Combine(Path.GetTempPath(), "resodrive-observer-tests", Guid.NewGuid().ToString("N")));
        public CountingInventory Inventory { get; } = new();
        public MountDefinition Definition { get; } = new()
        {
            Id = MountId.New(), DisplayName = "Disposable drive", RemoteName = "fixture", Target = new MountTarget.Drive('R'),
            Restart = new RestartPolicy { InitialDelay = TimeSpan.FromSeconds(1), MaximumDelay = TimeSpan.FromSeconds(1) }
        };
        public RcloneMountCoordinator Coordinator { get; }

        public Fixture(TimeProvider? mountHealthClock = null) => Coordinator = new(Paths.RcloneExecutable, Paths.ConfigFile, Paths, Inventory)
        {
            MountHealthClock = mountHealthClock ?? TimeProvider.System,
        };

        public async Task SeedPendingCacheAsync(MountDefinition definition)
        {
            var metadata = Path.Combine(Paths.Cache, "vfsMeta", definition.RemoteName);
            var data = Path.Combine(Paths.Cache, "vfs", definition.RemoteName);
            Directory.CreateDirectory(metadata);
            Directory.CreateDirectory(data);
            await File.WriteAllTextAsync(Path.Combine(data, "file.txt"), "pending upload");
            await File.WriteAllTextAsync(Path.Combine(metadata, "file.txt"), """{"Dirty":true,"Size":14}""");
            var fingerprint = File.Exists(Paths.ConfigFile)
                ? "file:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(Paths.ConfigFile)))
                : null;
            await Field<MountRecoveryStore>(Coordinator, "_recovery").RecordAsync(definition, metadata, CancellationToken.None, fingerprint);
        }

        public object AddSession(Process process, MountDefinition definition, bool withControl = false)
        {
            var type = typeof(RcloneMountCoordinator).GetNestedType("Session", BindingFlags.NonPublic)!;
            var control = withControl ? Activator.CreateInstance(
                typeof(RcloneMountCoordinator).GetNestedType("RcloneControl", BindingFlags.NonPublic)!,
                "127.0.0.1:1", "fixture", "fixture") : null;
            var session = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, [process, definition, control], null)!;
            var sessions = typeof(RcloneMountCoordinator).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Coordinator)!;
            Assert.True((bool)sessions.GetType().GetMethod("TryAdd")!.Invoke(sessions, [definition.Id, session])!);
            return session;
        }

        public Task ObserveAsync(object session)
        {
            var task = (Task)typeof(RcloneMountCoordinator).GetMethod("ObserveExitAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Coordinator, [session])!;
            Coordinator.TrackExitObserver(task);
            return task;
        }

        public async Task DisposeCoordinatorAsync(bool forRestart = false)
        {
            if (_disposed) return;
            _disposed = true;
            if (forRestart) await Coordinator.ReleaseForHostRestartAsync();
            else await Coordinator.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try { await DisposeCoordinatorAsync(); }
            finally { if (Directory.Exists(Paths.Root)) Directory.Delete(Paths.Root, recursive: true); }
        }
    }

    private sealed class CountingInventory : IMountTargetInventory
    {
        public int StartChecks { get; private set; }
        public Func<CancellationToken, Task>? BeforeStartCheck { get; set; }
        public Func<MountTarget, Task<bool>>? CheckMounted { get; set; }
        public async Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(CancellationToken cancellationToken = default)
        {
            StartChecks++;
            if (BeforeStartCheck is not null) await BeforeStartCheck(cancellationToken);
            return Result.Success<IReadOnlySet<char>>(new HashSet<char>());
        }
        public async Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Result.Success(CheckMounted is not null && await CheckMounted(target));
    }

    private sealed class HealthClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
