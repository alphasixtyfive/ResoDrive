using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;
using ResoDrive.Core.Settings;
using ResoDrive.Host;
using ResoDrive.Windows;

namespace ResoDrive.App.Tests;

public sealed class WorkerQueueTests
{
    [Fact]
    public async Task CheckingUploadsDuringHostInitializationReturnsProgress()
    {
        await using var fixture = new Fixture();
        var result = await fixture.ReopenedWorkerCommandAsync(new HostRequest("check-uploads",
            ExpectedHostBaseDirectory: AppContext.BaseDirectory));
        Assert.False(result.Succeeded);
        Assert.Equal("mount.cache_checking", result.ErrorCode);
    }

    [Fact]
    public async Task UnexpectedLoopFailureCancelsItsRunningPeers()
    {
        await using var fixture = new Fixture();
        var loopStarted = Signal();
        var loopCancelled = Signal();
        var fatal = new InvalidOperationException("Disposable monitor failure");
        Func<CancellationToken, Task>[] work =
        [
            async token =>
            {
                loopStarted.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { loopCancelled.TrySetResult(); }
            },
            async _ =>
            {
                await loopStarted.Task;
                throw fatal;
            }
        ];
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.RunRelatedWorkAsync(work).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(fatal, failure);
        Assert.True(loopCancelled.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ConfirmedCacheRecoveryArchivesAndStartsTheSameDrive()
    {
        await using var fixture = new Fixture(pendingCache: true);
        await fixture.PrepareOfflineRecoveryAsync();
        var request = new HostRequest("recover-cache", fixture.Definition.Id.Value,
            ExpectedHostBaseDirectory: AppContext.BaseDirectory) { CacheRecoveryId = Guid.NewGuid() };

        var unconfirmed = await fixture.CommandAsync(request);

        Assert.Equal("cache.archive_confirmation", unconfirmed.ErrorCode);
        Assert.False(fixture.HasMountOperation);
        Assert.Equal("keep this file", await File.ReadAllTextAsync(fixture.PendingFile));

        var confirmed = await fixture.CommandAsync(request with { Confirmed = true });

        Assert.True(confirmed.Succeeded, confirmed.ErrorMessage);
        Assert.True(HostProtocol.IsSameBaseDirectory(confirmed.HostBaseDirectory, AppContext.BaseDirectory));
        Assert.False(confirmed.CacheRecovery!.Completed);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (fixture.HasMountOperation)
            await Task.Delay(10, deadline.Token);
        var snapshot = Assert.Single(fixture.Mounts.GetSnapshots());
        Assert.Equal(MountLifecycle.WaitingForConnection, snapshot.Lifecycle);
        Assert.True(snapshot.CacheArchiveAvailable);
        Assert.False(File.Exists(fixture.PendingFile));
        var archived = Assert.Single(Directory.GetFiles(fixture.CacheArchiveDirectory, "pending.txt", SearchOption.AllDirectories),
            file => Path.GetDirectoryName(file)!.EndsWith("files", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("keep this file", await File.ReadAllTextAsync(archived));
        var status = await fixture.CommandAsync(request with { Command = "cache-recovery-status" });
        Assert.True(status.CacheRecovery!.Completed);
        Assert.True(status.CacheRecovery.Succeeded);
        Assert.Contains("server is reachable", status.CacheRecovery.Message, StringComparison.Ordinal);
        Assert.Equal(Path.GetDirectoryName(Path.GetDirectoryName(archived)), status.CacheRecovery.SavedDirectory);
        var reopened = await fixture.ReopenedWorkerCommandAsync(request with { Command = "cache-recovery-status" });
        Assert.Equal(status.CacheRecovery, reopened.CacheRecovery);
        var stale = await fixture.CommandAsync(request with { Command = "cache-recovery-status", CacheRecoveryId = Guid.NewGuid() });
        Assert.Equal("cache.recovery_result_unavailable", stale.ErrorCode);
    }

    [Fact]
    public async Task LegacyArchiveWaitsForItsResultWithoutHoldingTheReloadGate()
    {
        await using var fixture = new Fixture(pendingCache: true);
        await fixture.PrepareOfflineRecoveryAsync();
        var other = fixture.Definition with { Id = MountId.New(), DisplayName = "Other drive", RemoteName = "other", Target = new MountTarget.Drive('S') };
        Assert.True((await fixture.Mounts.ReconcileAsync([fixture.Definition, other], (_, _) => { }, CancellationToken.None)).Succeeded);
        var request = new HostRequest("archive-cache", fixture.Definition.Id.Value, Confirmed: true,
            ExpectedHostBaseDirectory: AppContext.BaseDirectory);
        Task<HostResponse> archive;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using (await new AccountDataGuard(fixture.Paths).AcquireAsync(deadline.Token))
        {
            archive = fixture.CommandAsync(request);
            while (!fixture.HasMountOperation) await Task.Delay(10, deadline.Token);
            var unrelated = await fixture.CommandAsync(new HostRequest("start", other.Id.Value,
                ExpectedHostBaseDirectory: AppContext.BaseDirectory)).WaitAsync(deadline.Token);
            Assert.True(unrelated.Succeeded, unrelated.ErrorMessage);
            Assert.False(archive.IsCompleted);
            Assert.True(File.Exists(fixture.PendingFile));
        }
        Assert.True((await archive.WaitAsync(deadline.Token)).Succeeded);
        Assert.False(File.Exists(fixture.PendingFile));
    }

    [Fact]
    public async Task SlowStopPreflightLeavesCommandsForOtherDrivesAvailable()
    {
        await using var fixture = new Fixture();
        var other = fixture.Definition with { Id = MountId.New(), DisplayName = "Other drive", RemoteName = "other", Target = new MountTarget.Drive('S') };
        Assert.True((await fixture.Mounts.ReconcileAsync([fixture.Definition, other])).Succeeded);
        var gate = (SemaphoreSlim)typeof(RcloneMountCoordinator)
            .GetMethod("OperationGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Mounts, [fixture.Definition.Id])!;
        await gate.WaitAsync();
        Task<HostResponse> stop;
        try
        {
            stop = fixture.StopDriveAsync();
            Assert.False(stop.IsCompleted);
            var start = await fixture.CommandAsync(new HostRequest("start", other.Id.Value,
                ExpectedHostBaseDirectory: AppContext.BaseDirectory)).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(start.Succeeded, start.ErrorMessage);
            Assert.False(stop.IsCompleted);
        }
        finally { gate.Release(); }
        Assert.True((await stop.WaitAsync(TimeSpan.FromSeconds(3))).Succeeded);
    }

    [Fact]
    public async Task RecoveryResultKeepsSavedFilesWhenTheMountFails()
    {
        await using var fixture = new Fixture(pendingCache: true);
        await fixture.PrepareOfflineRecoveryAsync();
        fixture.RemoveEngine();
        var request = new HostRequest("recover-cache", fixture.Definition.Id.Value, Confirmed: true,
            ExpectedHostBaseDirectory: AppContext.BaseDirectory) { CacheRecoveryId = Guid.NewGuid() };

        Assert.True((await fixture.CommandAsync(request)).Succeeded);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (fixture.HasMountOperation) await Task.Delay(10, deadline.Token);
        var result = (await fixture.CommandAsync(request with { Command = "cache-recovery-status" })).CacheRecovery!;

        Assert.True(result.Completed);
        Assert.False(result.Succeeded);
        Assert.Contains("rclone.exe could not be found", result.Message, StringComparison.Ordinal);
        Assert.Equal("keep this file", File.ReadAllText(Path.Combine(result.SavedDirectory!, "files", "pending.txt")));
    }

    [Fact]
    public async Task StopRetiresAConnectionRetryEvenWithOtherDriveOperations()
    {
        var attempts = 0;
        await using var fixture = new Fixture(probe: async cancellation =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return false;
        });
        await fixture.WaitForConnectionAsync();
        var release = Signal();
        var entered = new[] { Signal(), Signal() };
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var signal = entered[index];
                fixture.Queue(new(Guid.NewGuid()), async token =>
                {
                    signal.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return Result.Success();
                });
            }
            await Task.WhenAll(entered.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            fixture.MakeRetryDue();
            fixture.QueueConnectionRetries();
            Assert.True(fixture.HasMountOperation);
            var result = await fixture.StopDriveAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Equal(MountLifecycle.Stopped, Assert.Single(fixture.Mounts.GetSnapshots()).Lifecycle);
            fixture.MakeRetryDue();
            Assert.Empty(fixture.Mounts.GetConnectionRetryCandidates());
            fixture.QueueConnectionRetries();
            Assert.Equal(0, fixture.Inventory.StartChecks);
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopCancelsAnInFlightConnectionProbeBeforeTakingTheUploadCheckGate(bool racedIntoStarting)
    {
        var probing = Signal();
        var attempts = 0;
        await using var fixture = new Fixture(async token =>
        {
            if (Interlocked.Increment(ref attempts) == 1) return false;
            probing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return true;
        });
        await fixture.WaitForConnectionAsync();
        fixture.MakeRetryDue();
        fixture.QueueConnectionRetries();
        await probing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (racedIntoStarting) fixture.SetStartingSnapshot();
        var result = await fixture.StopDriveAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(result.Succeeded || (racedIntoStarting && result.ErrorCode == "mount.uploads_pending"), result.ErrorMessage);
        // Cancellation may race the conservative upload guard. A rejected guard
        // still must return promptly and preserve its normal explicit-stop boundary.
        if (!result.Succeeded) Assert.True((await fixture.Mounts.StopAsync(fixture.Definition.Id)).Succeeded);
        Assert.Equal(MountLifecycle.Stopped, Assert.Single(fixture.Mounts.GetSnapshots()).Lifecycle);
        Assert.Empty(fixture.Mounts.GetConnectionRetryCandidates());
        Assert.Equal(0, fixture.Inventory.StartChecks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeverStartedCleanNetworkWaitAllowsOrdinaryHostShutdown(bool probing)
    {
        var entered = Signal();
        var release = Signal();
        var attempts = 0;
        await using var fixture = new Fixture(async token =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return false;
        });
        await fixture.WaitForConnectionAsync();
        try
        {
            if (probing)
            {
                fixture.MakeRetryDue();
                fixture.QueueConnectionRetries();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            var result = await fixture.CommandAsync(new HostRequest("shutdown", ExpectedHostBaseDirectory: AppContext.BaseDirectory));
            Assert.True(result.Succeeded, result.ErrorMessage);
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task LongOperationsCannotStarveAnIndependentDrive(bool occupiedBySync, bool independentIsSync)
    {
        await using var fixture = new Fixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new[] { Signal(), Signal() };
        try
        {
            for (var index = 0; index < 2; index++)
            {
                var entered = started[index];
                Assert.True(fixture.Queue(new(Guid.NewGuid(), occupiedBySync), async token =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return Result.Success();
                }));
            }
            await Task.WhenAll(started.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            var completed = Signal();
            Assert.True(fixture.Queue(new(Guid.NewGuid(), independentIsSync), _ =>
            {
                completed.TrySetResult();
                return Task.FromResult(Result.Success());
            }));
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(release.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("exception")]
    [InlineData("cancel")]
    public async Task AbandonedMountQueueBecomesARetryableFailure(string failure)
    {
        await using var fixture = new Fixture();
        Assert.True((await fixture.Mounts.ReconcileAsync([fixture.Definition])).Succeeded);
        using var cancellation = new CancellationTokenSource();
        if (failure == "cancel") cancellation.Cancel();
        var ran = false;
        fixture.Mounts.MarkPending(fixture.Definition.Id, false);
        Assert.True(fixture.Queue(new(fixture.Definition.Id.Value), _ =>
        {
            ran = true;
            return failure == "exception" ? throw new InvalidOperationException("fixture failure")
                : Task.FromResult(Result.Failure("fixture.failed", "The drive could not start."));
        }, token: cancellation.Token));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (fixture.Mounts.GetSnapshots().Single().Lifecycle == MountLifecycle.Starting)
            await Task.Delay(10, deadline.Token);
        var snapshot = Assert.Single(fixture.Mounts.GetSnapshots());
        Assert.Equal(MountLifecycle.Failed, snapshot.Lifecycle);
        Assert.True(snapshot.UploadStatusStale);
        Assert.NotEqual("Mount queued", snapshot.StatusText);
        Assert.Equal(failure is "failure" or "exception", ran);
        var row = new MountRow(MountDefinitionMapper.ToSettings(fixture.Definition), HostProtocol.ToStatus(snapshot));
        Assert.True(row.CanAct);
        Assert.Equal("Retry", row.ActionText);
    }

    [Fact]
    public async Task FailedQueueNotificationDoesNotStrandTheOperation()
    {
        await using var fixture = new Fixture();
        var key = new HostOperationKey(fixture.Definition.Id.Value);
        var error = new InvalidOperationException("Queue notification failed");

        var failure = Assert.Throws<TargetInvocationException>(() => fixture.Queue(key,
            _ => Task.FromResult(Result.Success()), onQueued: () => throw error));

        Assert.Same(error, failure.InnerException);
        Assert.False(fixture.HasMountOperation);
        Assert.True(fixture.Queue(key, _ => Task.FromResult(Result.Success())));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ApplicationPaths _paths = new(Path.Combine(Path.GetTempPath(), "resodrive-queue-tests", Guid.NewGuid().ToString("N")));
        private readonly Worker _worker;
        private readonly RemoteWipeClient _wipe = new();
        internal RcloneMountCoordinator Mounts { get; }
        internal MountDefinition Definition { get; } = new()
        {
            Id = MountId.New(), DisplayName = "Disposable drive", RemoteName = "fixture", Target = new MountTarget.Drive('R'),
        };
        internal EmptyInventory Inventory { get; } = new();
        internal ApplicationPaths Paths => _paths;
        internal string PendingFile => Path.Combine(_paths.Cache, "vfs", "fixture", "pending.txt");
        internal string CacheArchiveDirectory => RcloneMountCoordinator.GetCacheArchiveDirectory(_paths, Definition.Id.Value);
        internal Fixture(Func<CancellationToken, Task<bool>>? probe = null, bool pendingCache = false)
        {
            if (pendingCache)
            {
                var metadata = Path.Combine(_paths.Cache, "vfsMeta", "fixture");
                Directory.CreateDirectory(metadata);
                Directory.CreateDirectory(Path.GetDirectoryName(PendingFile)!);
                File.WriteAllText(PendingFile, "keep this file");
                File.WriteAllText(Path.Combine(metadata, "pending.txt"), """{"Dirty":true,"Size":14}""");
                File.WriteAllText(Path.Combine(_paths.Root, "mount-upload-recovery.json"), JsonSerializer.Serialize(
                    new[] { new MountRecoveryEntry(Definition.Id.Value, "fixture:", [], Definition.DisplayName, metadata) },
                    JsonSerializerOptions.Web));
            }
            Mounts = new(_paths.RcloneExecutable, _paths.ConfigFile, _paths, Inventory)
            {
                ConnectionProbe = (_, token) => probe?.Invoke(token) ?? Task.FromResult(false),
                DirectConnectionProbeAllowed = _ => true,
            };
            _worker = new(_paths, NullLogger<Worker>.Instance, new Lifetime(), _wipe);
            typeof(Worker).GetField("_mounts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_worker, Mounts);
            typeof(Worker).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_worker,
                new ManagerSettings { Mounts = [MountDefinitionMapper.ToSettings(Definition)] });
            if (pendingCache)
                typeof(Worker).GetField("_definitions", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_worker,
                    new List<MountDefinition> { Definition });
        }

        internal async Task PrepareOfflineRecoveryAsync()
        {
            await File.WriteAllTextAsync(_paths.RcloneExecutable, "Disposable engine placeholder; it must not launch while offline.");
            await File.WriteAllTextAsync(_paths.ConfigFile, "[fixture]\ntype = webdav\nurl = https://files.example/\n");
            Assert.True((await Mounts.ReconcileAsync([Definition], (_, _) => { }, CancellationToken.None)).Succeeded);
        }
        internal async Task WaitForConnectionAsync()
        {
            await PrepareOfflineRecoveryAsync();
            Assert.True((await Mounts.StartAsync(Definition.Id)).Succeeded);
            Assert.Equal(MountLifecycle.WaitingForConnection, Assert.Single(Mounts.GetSnapshots()).Lifecycle);
        }
        internal bool HasMountOperation => Operations.ContainsKey(new(Definition.Id.Value));
        internal void RemoveEngine() => File.Delete(_paths.RcloneExecutable);
        internal void MakeRetryDue() => Mounts.NotifyNetworkChanged();
        internal void SetStartingSnapshot()
        {
            var snapshots = (ConcurrentDictionary<MountId, MountSnapshot>)typeof(RcloneMountCoordinator)
                .GetField("_snapshots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Mounts)!;
            snapshots[Definition.Id] = snapshots[Definition.Id] with { Lifecycle = MountLifecycle.Starting };
        }
        internal void QueueConnectionRetries() => typeof(Worker)
            .GetMethod("QueueConnectionRetries", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_worker, [CancellationToken.None]);
        internal Task<HostResponse> StopDriveAsync() => CommandAsync(new HostRequest("stop", Definition.Id.Value,
            ExpectedHostBaseDirectory: AppContext.BaseDirectory));
        internal Task<HostResponse> CommandAsync(HostRequest request) => (Task<HostResponse>)typeof(Worker)
            .GetMethod("HandleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_worker, [request, CancellationToken.None])!;
        internal async Task<HostResponse> ReopenedWorkerCommandAsync(HostRequest request)
        {
            using var reopened = new Worker(_paths, NullLogger<Worker>.Instance, new Lifetime(), _wipe);
            return await (Task<HostResponse>)typeof(Worker).GetMethod("HandleAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(reopened, [request, CancellationToken.None])!;
        }
        internal Task RunRelatedWorkAsync(IReadOnlyList<Func<CancellationToken, Task>> work) =>
            (Task)typeof(Worker).GetMethod("RunRelatedWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_worker, [work, CancellationToken.None])!;
        private ConcurrentDictionary<HostOperationKey, HostOperation> Operations =>
            (ConcurrentDictionary<HostOperationKey, HostOperation>)typeof(Worker)
                .GetField("_operations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_worker)!;
        internal bool Queue(HostOperationKey key, Func<CancellationToken, Task<OperationResult>> action,
            Action? onQueued = null, CancellationToken token = default) =>
            (bool)typeof(Worker).GetMethod("Queue", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_worker, [key, action, token, onQueued, null, false])!;
        public async ValueTask DisposeAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!Operations.IsEmpty) await Task.Delay(10, deadline.Token);
            await Mounts.DisposeAsync();
            _worker.Dispose();
            _wipe.Dispose();
            Directory.Delete(_paths.Root, true);
        }
    }
    private sealed class EmptyInventory : IMountTargetInventory
    {
        internal int StartChecks { get; private set; }
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(CancellationToken cancellationToken = default)
        {
            StartChecks++;
            return Task.FromResult(Result.Success<IReadOnlySet<char>>(new HashSet<char>()));
        }
        public Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }
    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
