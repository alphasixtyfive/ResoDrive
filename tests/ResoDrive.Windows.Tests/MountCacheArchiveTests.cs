using System.Diagnostics;
using System.Security.Cryptography;
using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;
using ResoDrive.Windows;

namespace ResoDrive.Windows.Tests;

[Collection(MountRecoveryInspectionGroup.Name)]
public sealed class MountCacheArchiveTests : IDisposable
{
    private readonly ApplicationPaths _paths = new(Path.Combine(Path.GetTempPath(), "rdrive-cache-archive-tests", Guid.NewGuid().ToString("N")));
    private string Metadata => Path.Combine(_paths.Cache, "vfsMeta", "remote");
    private string Data => Path.Combine(_paths.Cache, "vfs", "remote");
    private string Rclone => Path.Combine(_paths.Root, "fixture-rclone.exe");

    [Fact]
    public async Task MountArchivesOnlyMalformedEntriesBeforeStartingTheEngine()
    {
        var definition = Definition();
        await SeedAsync(definition, enableLaunch: true);
        await File.WriteAllTextAsync(Path.Combine(Metadata, "pending.txt"), """{"Dirty":true,"Size":7}""");
        await File.WriteAllTextAsync(Path.Combine(Data, "pending.txt"), "pending");
        await using var coordinator = Coordinator();

        Assert.True((await coordinator.ReconcileAsync([definition])).Succeeded);

        var archive = GetArchive(definition);
        Assert.Equal("cached", await File.ReadAllTextAsync(Path.Combine(archive, "files", "damaged.txt")));
        Assert.Equal("malformed", await File.ReadAllTextAsync(Path.Combine(archive, "metadata", "damaged.txt")));
        Assert.False(File.Exists(Path.Combine(Data, "damaged.txt")));
        Assert.Equal("pending", await File.ReadAllTextAsync(Path.Combine(Data, "pending.txt")));
        var snapshot = Assert.Single(coordinator.GetSnapshots());
        Assert.True(snapshot.CacheArchiveAvailable);
        Assert.True(snapshot.UploadRecoveryRequired);
        Assert.False((await coordinator.CheckPendingUploadsAsync()).Succeeded);
    }

    [Fact]
    public async Task ConfirmedOfflineRecoveryMovesBothTreesWithoutTouchingOtherDrives()
    {
        var definition = Definition();
        await SeedAsync(definition);
        var unrelated = Path.Combine(_paths.Cache, "vfs", "another");
        Directory.CreateDirectory(unrelated);
        await File.WriteAllTextAsync(Path.Combine(unrelated, "remaining.txt"), "other drive");
        await using (var coordinator = Coordinator())
        {
            Assert.True((await coordinator.ReconcileAsync([definition])).Succeeded);
            Assert.True((await coordinator.ArchiveOfflineCacheAsync(definition.Id)).Succeeded);
            Assert.True((await coordinator.CheckPendingUploadsAsync()).Succeeded);
        }
        var archive = GetArchive(definition);
        Assert.Equal("cached", await File.ReadAllTextAsync(Path.Combine(archive, "files", "damaged.txt")));
        Assert.Equal("malformed", await File.ReadAllTextAsync(Path.Combine(archive, "metadata", "damaged.txt")));
        Assert.False(Directory.Exists(Metadata));
        Assert.False(Directory.Exists(Data));
        Assert.Equal("other drive", await File.ReadAllTextAsync(Path.Combine(unrelated, "remaining.txt")));
        await using var restarted = Coordinator();
        Assert.True((await restarted.ReconcileAsync([definition])).Succeeded);
        Assert.True(Assert.Single(restarted.GetSnapshots()).CacheArchiveAvailable);
    }

    [Fact]
    public async Task MountSetsAsideTheOldCacheWhenTheRecordedDriveIdentityChanged()
    {
        var definition = Definition();
        await SeedAsync(definition, enableLaunch: true);
        var changed = definition with { RemoteName = "replacement" };
        await File.AppendAllTextAsync(_paths.ConfigFile, "\n[replacement]\ntype = local\n");
        await using var coordinator = Coordinator();
        Assert.True((await coordinator.ReconcileAsync([changed])).Succeeded);

        var result = await coordinator.StartAsync(changed.Id);

        // The disposable engine cannot start. Reaching that failure shows the
        // earlier identity check has passed without spending the saved files.
        Assert.Equal("mount.start_failed", result.Error?.Code);
        var archive = GetArchive(definition);
        Assert.Equal("cached", await File.ReadAllTextAsync(Path.Combine(archive, "files", "damaged.txt")));
        Assert.False(Directory.Exists(Data));
        using var journal = new MountRecoveryStore(_paths);
        Assert.Equal("replacement:", Assert.Single(journal.GetEntries()).Source);
    }

    [Fact]
    public async Task IncompatibleCacheWithVerifiedPendingUploadsWaitsForConfirmation()
    {
        var definition = Definition();
        await SeedAsync(definition, enableLaunch: true);
        await File.WriteAllTextAsync(Path.Combine(Metadata, "pending.txt"), """{"Dirty":true,"Size":7}""");
        await File.WriteAllTextAsync(Path.Combine(Data, "pending.txt"), "pending");
        await File.AppendAllTextAsync(_paths.ConfigFile, "\n[replacement]\ntype = local\n");
        await using var coordinator = Coordinator();
        Assert.True((await coordinator.ReconcileAsync([definition])).Succeeded);

        Assert.Equal("mount.cache_identity_changed", (await coordinator.StartAsync(definition.Id)).Error?.Code);
        Assert.True(File.Exists(Path.Combine(Data, "pending.txt")));
        Assert.True((await coordinator.ArchiveOfflineCacheAsync(definition.Id)).Succeeded);
        Assert.Equal("pending", await File.ReadAllTextAsync(Path.Combine(GetArchive(definition), "files", "pending.txt")));
    }

    [Fact]
    public async Task FailedJournalCommitReturnsBothTreesAndRetainsTheRecord()
    {
        var definition = Definition();
        await SeedAsync(definition);
        await using var coordinator = Coordinator();
        Assert.True((await coordinator.ReconcileAsync([definition])).Succeeded);
        using var held = new FileStream(Path.Combine(_paths.Root, "mount-upload-recovery.json"), FileMode.Open, FileAccess.Read, FileShare.Read);

        Assert.False((await coordinator.ArchiveOfflineCacheAsync(definition.Id)).Succeeded);

        Assert.Equal("cached", await File.ReadAllTextAsync(Path.Combine(Data, "damaged.txt")));
        Assert.Equal("malformed", await File.ReadAllTextAsync(Path.Combine(Metadata, "damaged.txt")));
        Assert.True(Assert.Single(coordinator.GetSnapshots()).UploadRecoveryRequired);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfflineRecoveryKeepsCacheWhenOwnershipMayOverlap(bool liveRecord)
    {
        var definition = Definition();
        var other = Definition() with { DisplayName = "Other drive", Target = new MountTarget.Drive('S'), RemotePath = "nested" };
        await SeedAsync(definition);
        if (liveRecord)
        {
            using var process = Process.GetCurrentProcess();
            using var ownership = new MountOwnershipStore(_paths);
            await ownership.UpsertAsync(new(other.Id.Value, process.Id, process.StartTime.ToUniversalTime(),
                process.MainModule!.FileName, "remote:nested", "S:"), CancellationToken.None);
        }
        else
        {
            using var recovery = new MountRecoveryStore(_paths);
            await recovery.RecordAsync(other, Path.Combine(Metadata, "nested"), CancellationToken.None);
            Directory.CreateDirectory(Path.Combine(Metadata, "nested"));
            await File.WriteAllTextAsync(Path.Combine(Metadata, "nested", "pending.txt"), """{"Dirty":true,"Size":7}""");
        }
        await using var coordinator = Coordinator();
        Assert.True((await coordinator.ReconcileAsync([definition, other])).Succeeded);

        Assert.False((await coordinator.ArchiveOfflineCacheAsync(definition.Id)).Succeeded);

        Assert.True(File.Exists(Path.Combine(Data, "damaged.txt")));
        Assert.False(Directory.Exists(RcloneMountCoordinator.GetCacheArchiveDirectory(_paths, definition.Id.Value)));
    }

    private async Task SeedAsync(MountDefinition definition, bool enableLaunch = false)
    {
        Directory.CreateDirectory(Metadata);
        Directory.CreateDirectory(Data);
        await File.WriteAllTextAsync(Path.Combine(Metadata, "damaged.txt"), "malformed");
        await File.WriteAllTextAsync(Path.Combine(Data, "damaged.txt"), "cached");
        await File.WriteAllTextAsync(_paths.ConfigFile, "[remote]\ntype = local\n");
        if (enableLaunch) await File.WriteAllTextAsync(Rclone, "invalid executable fixture");
        using var journal = new MountRecoveryStore(_paths);
        var fingerprint = "file:" + Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(_paths.ConfigFile)));
        await journal.RecordAsync(definition, Metadata, CancellationToken.None, fingerprint);
    }

    private string GetArchive(MountDefinition definition) =>
        Assert.Single(Directory.GetDirectories(RcloneMountCoordinator.GetCacheArchiveDirectory(_paths, definition.Id.Value)));

    private static MountDefinition Definition() => new()
    {
        Id = MountId.New(), DisplayName = "Fixture drive", RemoteName = "remote", Target = new MountTarget.Drive('R'),
        AutoMount = AutoMountPolicy.Never, Enabled = true
    };

    private RcloneMountCoordinator Coordinator() => new(Rclone, _paths.ConfigFile, _paths, new EmptyInventory());

    public void Dispose()
    {
        if (Directory.Exists(_paths.Root)) Directory.Delete(_paths.Root, true);
    }

    private sealed class EmptyInventory : IMountTargetInventory
    {
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlySet<char>>(new HashSet<char>()));

        public Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }
}
