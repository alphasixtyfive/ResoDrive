using System.Collections;
using System.Diagnostics;
using System.Reflection;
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
        Directory.Move(archive, Path.Combine(_paths.Root, "copied-outside-archive"));
        Assert.False(Assert.Single(restarted.GetSnapshots()).CacheArchiveAvailable);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyRecoveryWithIndependentLiveCachePreservesEveryFile(bool unknownCache, bool automatic)
    {
        var target = Definition();
        var historic = target with { RemoteName = "earlier-varna" };
        var healthy = Definition() with { DisplayName = "Working drive", RemoteName = "healthy", Target = new MountTarget.Drive('S') };
        var healthyMetadata = Path.Combine(_paths.Cache, "vfsMeta", healthy.RemoteName);
        var healthyData = Path.Combine(_paths.Cache, "vfs", healthy.RemoteName);
        var unknown = Path.Combine(_paths.Cache, "vfs", "unassigned-file");
        Directory.CreateDirectory(healthyMetadata);
        Directory.CreateDirectory(healthyData);
        await File.WriteAllTextAsync(Path.Combine(healthyMetadata, "pending"), """{"Dirty":true,"Size":7}""");
        await File.WriteAllTextAsync(Path.Combine(healthyData, "pending"), "pending");
        if (unknownCache) await File.WriteAllTextAsync(unknown, "unknown");
        await File.WriteAllTextAsync(Rclone, "invalid executable fixture");
        await File.WriteAllTextAsync(_paths.ConfigFile, "[remote]\ntype = webdav\nurl = https://localhost/dav\n");
        using (var journal = new MountRecoveryStore(_paths))
            await journal.RecordAsync(historic, null, CancellationToken.None);

        await using var coordinator = new RcloneMountCoordinator(Rclone, _paths.ConfigFile, _paths, new EmptyInventory())
        {
            DirectConnectionProbeAllowed = _ => true,
            ConnectionProbe = (_, _) => Task.FromResult(true)
        };
        Assert.True((await coordinator.ReconcileAsync([target, healthy])).Succeeded);
        Assert.True(coordinator.GetSnapshots().Single(snapshot => snapshot.MountId == target.Id).CacheRecoverySuggested);
        var journalStore = PrivateField<MountRecoveryStore>(coordinator, "_recovery");
        await journalStore.RecordAsync(healthy, healthyMetadata, CancellationToken.None);

        // The observed session is injected so no rclone process needs to run. Its
        // actual live PID is used only as proof of liveness and is removed before
        // disposing the coordinator, which would otherwise stop its sessions.
        using var process = Process.GetCurrentProcess();
        var sessions = PrivateField<IDictionary>(coordinator, "_sessions");
        var sessionType = typeof(RcloneMountCoordinator).GetNestedType("Session", BindingFlags.NonPublic)!;
        var controlType = typeof(RcloneMountCoordinator).GetNestedType("RcloneControl", BindingFlags.NonPublic)!;
        var control = Activator.CreateInstance(controlType, "127.0.0.1:1", "fixture", "fixture");
        var session = Activator.CreateInstance(sessionType, process, healthy, control)!;
        sessionType.GetProperty("LastTransfers")!.SetValue(session,
            new VfsTransferStatus(1, 0, 0, 7, false) { MetadataPath = healthyMetadata });
        await PrivateField<MountOwnershipStore>(coordinator, "_ownership").UpsertAsync(
            new(healthy.Id.Value, process.Id, process.StartTime.ToUniversalTime(), Rclone, "healthy:", "S:"), CancellationToken.None);
        sessions.Add(healthy.Id, session);
        try
        {
            var result = automatic ? await coordinator.StartAsync(target.Id) : await coordinator.RecoverCacheAndMountAsync(target.Id);
            Assert.Equal("pending", await File.ReadAllTextAsync(Path.Combine(healthyData, "pending")));
            Assert.Equal(healthyMetadata, journalStore.Find(healthy.Id)?.MetadataPath);
            if (unknownCache)
            {
                Assert.Equal("mount.cache_identity_changed", result.Error?.Code);
                Assert.Equal("earlier-varna:", journalStore.Find(target.Id)?.Source);
                Assert.Equal("unknown", await File.ReadAllTextAsync(unknown));
                Assert.False(Directory.Exists(Path.Combine(_paths.Cache, "retired-records")));
            }
            else
            {
                // The invalid fixture executable fails only after preflight passes.
                var log = Path.Combine(_paths.Logs, "resodrive-host.log");
                Assert.True(result.Error?.Code == "mount.start_failed",
                    result.Error?.Message + (File.Exists(log) ? await File.ReadAllTextAsync(log) : string.Empty));
                Assert.Equal("remote:", journalStore.Find(target.Id)?.Source);
                var preserved = Assert.Single(Directory.GetFiles(Path.Combine(_paths.Cache, "retired-records")));
                Assert.Contains("earlier-varna:", await File.ReadAllTextAsync(preserved), StringComparison.Ordinal);
                Assert.False(coordinator.GetSnapshots().Single(snapshot => snapshot.MountId == target.Id).CacheArchiveAvailable);
            }
        }
        finally { sessions.Remove(healthy.Id); }
    }

    [Fact]
    public async Task RecoverAndMountKeepsTheRecoveryOfferWhenTheOriginalProcessCannotBeVerified()
    {
        var definition = Definition();
        Directory.CreateDirectory(Metadata);
        using (var journal = new MountRecoveryStore(_paths))
            await journal.RecordAsync(definition, Metadata, CancellationToken.None);
        using var process = Process.GetCurrentProcess();
        using (var ownership = new MountOwnershipStore(_paths))
            await ownership.UpsertAsync(new(definition.Id.Value, process.Id, process.StartTime.ToUniversalTime(), Rclone,
                "remote:", "R:"), CancellationToken.None);
        await using var coordinator = Coordinator();
        Assert.True((await coordinator.ReconcileAsync([definition])).Succeeded);
        var blocked = Assert.Single(coordinator.GetSnapshots());
        Assert.True(blocked.CacheRecoverySuggested);
        Assert.Contains("image path differs", HostProtocol.ToStatus(blocked).PreviousProcessIssue, StringComparison.Ordinal);
        Assert.True((await coordinator.ReconcileAsync([definition])).Succeeded);
        var hostLog = await File.ReadAllLinesAsync(Path.Combine(_paths.Logs, "resodrive-host.log"));
        var diagnostic = Assert.Single(hostLog, line => line.Contains("event=mount.previous_process_blocked", StringComparison.Ordinal));
        Assert.Contains("image path differs", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(_paths.Root, diagnostic, StringComparison.OrdinalIgnoreCase);

        coordinator.MarkPending(definition.Id, stopping: false);
        var recovery = await coordinator.RecoverCacheAndMountAsync(definition.Id);
        Assert.Equal("cache.recovery_process_unavailable", recovery.Error?.Code);
        coordinator.ReportOperationFailure(definition.Id, recovery.Error!.Message);

        Assert.True(Assert.Single(coordinator.GetSnapshots()).CacheRecoverySuggested);
        Assert.Equal(recovery.Error.Message, Assert.Single(coordinator.GetSnapshots()).PreviousProcessIssue);
        Assert.False(process.HasExited);
        Assert.Equal(Metadata, PrivateField<MountRecoveryStore>(coordinator, "_recovery").Find(definition.Id)?.MetadataPath);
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

    private static T PrivateField<T>(RcloneMountCoordinator coordinator, string name) =>
        (T)typeof(RcloneMountCoordinator).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(coordinator)!;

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
