using System.Diagnostics;
using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;
using ResoDrive.Windows;

namespace ResoDrive.Windows.Tests;

public sealed class RcloneMountCoordinatorPendingTests
{
    [Theory]
    [InlineData("remote-r:folder", "R:", "remote-s", "", false, null)]
    [InlineData("remote-r:folder", "R:", "remote-r", "sibling", false, null)]
    [InlineData("REMOTE-R:folder", "R:", "remote-r", "folder/child", true, null)]
    [InlineData("remote-r:folder", "s:", "remote-s", "", true, null)]
    [InlineData("unknown source", "R:", "remote-s", "", true, null)]
    [InlineData("remote-r:folder", "unknown target", "remote-s", "", true, null)]
    [InlineData("remote-r:", "R:", "remote-s", "", true, "remote-s")]
    public async Task UnverifiedProcessOnlyBlocksPotentiallyConflictingMounts(
        string source, string target, string remoteName, string remotePath, bool blocked, string? recordedCacheRemote)
    {
        var paths = TestPaths();
        paths.EnsureCreated();
        try
        {
            await File.WriteAllTextAsync(paths.RcloneExecutable, "Preflight fixture; never launched.");
            await File.WriteAllTextAsync(paths.ConfigFile, "");
            var orphan = Definition('R');
            if (recordedCacheRemote is not null)
            {
                using var recovery = new MountRecoveryStore(paths);
                await recovery.RecordAsync(orphan, Path.Combine(paths.Cache, "vfsMeta", recordedCacheRemote),
                    CancellationToken.None);
            }
            using var process = Process.GetCurrentProcess();
            using var ownership = new MountOwnershipStore(paths);
            await ownership.UpsertAsync(new OwnedMount(orphan.Id.Value, process.Id, process.StartTime.ToUniversalTime(),
                process.MainModule!.FileName, source, target), CancellationToken.None);
            await using var coordinator = new RcloneMountCoordinator(paths.RcloneExecutable, paths.ConfigFile,
                paths, new OccupiedInventory());
            var mount = Definition('S') with { RemoteName = remoteName, RemotePath = remotePath };

            Assert.True((await coordinator.ReconcileAsync([mount])).Succeeded);
            var result = await coordinator.StartAsync(mount.Id);

            // An independent drive reaches its own inventory check even while another
            // process has unknown upload status. The fixture reserves S: to avoid launch.
            Assert.Equal(blocked ? "mount.recovery_unknown" : "mount.target_in_use", result.Error?.Code);
            Assert.Equal("mount.uploads_pending", (await coordinator.CheckPendingUploadsAsync()).Error?.Code);
            Assert.False(process.HasExited);
        }
        finally { Directory.Delete(paths.Root, recursive: true); }
    }

    [Fact]
    public async Task ReconcileCanDeferCacheRecoveryBehindAnIndependentStartupMount()
    {
        var paths = TestPaths();
        var recovering = Definition('R');
        var healthy = Definition('S');
        var metadata = Path.Combine(paths.Cache, "vfsMeta", recovering.RemoteName);
        paths.EnsureCreated();
        try
        {
            Directory.CreateDirectory(metadata);
            await File.WriteAllTextAsync(Path.Combine(metadata, "pending.txt"), """{"Dirty":true,"Size":10}""");
            await File.WriteAllTextAsync(paths.RcloneExecutable, "Preflight fixture; never launched.");
            await File.WriteAllTextAsync(paths.ConfigFile, "");
            var fingerprint = "file:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([]));
            using (var store = new MountRecoveryStore(paths))
                await store.RecordAsync(recovering, metadata, CancellationToken.None, fingerprint);
            await using var coordinator = new RcloneMountCoordinator(paths.RcloneExecutable, paths.ConfigFile,
                paths, new OccupiedInventory());
            var pending = new Dictionary<MountId, Func<CancellationToken, Task<OperationResult>>>();

            Assert.True((await coordinator.ReconcileAsync([recovering, healthy],
                (id, start) => pending.Add(id, start), CancellationToken.None)).Succeeded);

            Assert.Equal(recovering.Id, Assert.Single(pending).Key);
            Assert.All(coordinator.GetSnapshots(), snapshot => Assert.Equal(MountLifecycle.Stopped, snapshot.Lifecycle));
            Assert.Equal("mount.target_in_use", (await coordinator.StartAsync(healthy.Id)).Error?.Code);
            Assert.Equal("mount.target_in_use", (await pending[recovering.Id](CancellationToken.None)).Error?.Code);
            Assert.True(File.Exists(Path.Combine(metadata, "pending.txt")));
        }
        finally { Directory.Delete(paths.Root, recursive: true); }
    }

    [Fact]
    public async Task MarkPending_PublishesEveryQueuedMountImmediately()
    {
        var paths = TestPaths();
        await using var coordinator = new RcloneMountCoordinator(
            Path.Combine(paths.Root, "rclone.exe"),
            paths.ConfigFile,
            paths,
            new EmptyInventory());
        var first = Definition('R');
        var second = Definition('S');
        Assert.True((await coordinator.ReconcileAsync([first, second])).Succeeded);

        coordinator.MarkPending(first.Id, stopping: false);
        coordinator.MarkPending(second.Id, stopping: false);

        var snapshots = coordinator.GetSnapshots().ToDictionary(snapshot => snapshot.MountId);
        Assert.Equal(MountLifecycle.Starting, snapshots[first.Id].Lifecycle);
        Assert.Equal("Mount queued", snapshots[first.Id].StatusText);
        Assert.Equal(MountLifecycle.Starting, snapshots[second.Id].Lifecycle);
        Assert.Equal("Mount queued", snapshots[second.Id].StatusText);
    }

    [Fact]
    public async Task MarkPending_DoesNotReplaceAnExistingActiveState()
    {
        var paths = TestPaths();
        await using var coordinator = new RcloneMountCoordinator(
            Path.Combine(paths.Root, "rclone.exe"),
            paths.ConfigFile,
            paths,
            new EmptyInventory());
        var mount = Definition('R');
        Assert.True((await coordinator.ReconcileAsync([mount])).Succeeded);
        coordinator.MarkPending(mount.Id, stopping: false);

        // A duplicate queued start must preserve the current in-progress state instead of
        // publishing a second, potentially stale transition.
        coordinator.MarkPending(mount.Id, stopping: false);

        var snapshot = Assert.Single(coordinator.GetSnapshots());
        Assert.Equal(MountLifecycle.Starting, snapshot.Lifecycle);
        Assert.Equal("Mount queued", snapshot.StatusText);
    }

    [Fact]
    public void LaunchChanged_WhenDriveNameChanges()
    {
        var current = Definition('R');
        var renamed = current with { DisplayName = "Renamed drive" };

        Assert.True(RcloneMountCoordinator.LaunchChanged(current, renamed));
    }

    [Fact]
    public void ReconnectPolicy_ZeroAttemptsMeansKeepTryingWithBoundedBackoff()
    {
        var policy = new RestartPolicy
        {
            Enabled = true,
            MaximumAttempts = 0,
            InitialDelay = TimeSpan.FromSeconds(5),
            MaximumDelay = TimeSpan.FromMinutes(5)
        };

        Assert.True(RcloneMountCoordinator.ShouldRestart(policy, 1));
        Assert.True(RcloneMountCoordinator.ShouldRestart(policy, 10_000));
        Assert.Equal(TimeSpan.FromSeconds(5), RcloneMountCoordinator.RestartDelay(policy, 1));
        Assert.Equal(TimeSpan.FromMinutes(5), RcloneMountCoordinator.RestartDelay(policy, 10_000));
    }

    [Fact]
    public void ReconnectPolicy_HonorsFiniteAttemptLimit()
    {
        var policy = new RestartPolicy { Enabled = true, MaximumAttempts = 3 };

        Assert.True(RcloneMountCoordinator.ShouldRestart(policy, 3));
        Assert.False(RcloneMountCoordinator.ShouldRestart(policy, 4));
    }

    private static MountDefinition Definition(char drive) => new()
    {
        Id = MountId.New(),
        DisplayName = $"Drive {drive}",
        RemoteName = $"remote-{char.ToLowerInvariant(drive)}",
        Target = new MountTarget.Drive(drive),
        AutoMount = AutoMountPolicy.OnApplicationStart
    };

    private static ApplicationPaths TestPaths() => new(
        Path.Combine(Path.GetTempPath(), "rdrive-tests", Guid.NewGuid().ToString("N")));

    private sealed class EmptyInventory : IMountTargetInventory
    {
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlySet<char>>(new HashSet<char>()));

        public Task<OperationResult<bool>> IsMountedAsync(
            MountTarget target,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }

    private sealed class OccupiedInventory : IMountTargetInventory
    {
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlySet<char>>(new HashSet<char> { 'R', 'S' }));

        public Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }
}
