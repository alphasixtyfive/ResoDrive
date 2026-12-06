using System.Diagnostics;
using System.Security.Cryptography;
using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows.Tests;

[Collection(MountRecoveryInspectionGroup.Name)]
public sealed class MountStorageScopeAdoptionTests
{
    [Fact]
    public async Task NewAliasPreservesPendingFilesRecordedByAnEarlierVersion()
    {
        var paths = new ApplicationPaths(Directory.CreateTempSubdirectory("resodrive-legacy-alias-").FullName);
        try
        {
            paths.EnsureCreated();
            await File.WriteAllTextAsync(paths.ConfigFile, """
                [base]
                type = webdav
                url = http://127.0.0.1:1/dav/
                vendor = other
                [new-alias]
                type = alias
                remote = base:docs/child
                """);
            var executable = Path.Combine(paths.Root, "fixture-rclone.exe");
            await File.WriteAllTextAsync(executable, "disposable fixture must never start");
            var metadata = Directory.CreateDirectory(Path.Combine(paths.Cache, "vfsMeta", "base", "docs"));
            var data = Directory.CreateDirectory(Path.Combine(paths.Cache, "vfs", "base", "docs"));
            var pendingMetadata = Path.Combine(metadata.FullName, "pending.txt");
            var pendingFile = Path.Combine(data.FullName, "pending.txt");
            await File.WriteAllTextAsync(pendingMetadata, """{"Dirty":true,"Size":8}""");
            await File.WriteAllTextAsync(pendingFile, "original");
            var previous = Define("old-alias", 'R');
            using (var store = new MountRecoveryStore(paths))
                await store.RecordAsync(previous, metadata.FullName, CancellationToken.None, "old-fingerprint");

            var next = Define("new-alias", 'S');
            await using var coordinator = new RcloneMountCoordinator(executable, paths.ConfigFile, paths, new EmptyInventory())
            {
                CacheEnvironmentHasOverrides = () => false,
            };
            Assert.True((await coordinator.ReconcileAsync([next])).Succeeded);
            var result = await coordinator.StartAsync(next.Id);

            Assert.Equal("mount.cache_recovery_pending", result.Error?.Code);
            using var reloaded = new MountRecoveryStore(paths);
            Assert.Equal(metadata.FullName, reloaded.Find(previous.Id)?.MetadataPath);
            Assert.Null(reloaded.Find(next.Id));
            Assert.Equal("original", await File.ReadAllTextAsync(pendingFile));
        }
        finally { Directory.Delete(paths.Root, recursive: true); }
    }

    [Theory]
    [InlineData(true, "mount.cache_in_use")]
    [InlineData(false, "mount.recovery_unknown")]
    public async Task SurvivingProcessKeepsItsLaunchScopeAfterAliasIsRetargeted(bool adopt, string conflict)
    {
        const string originalConfig = """
            [original]
            type = webdav
            url = http://127.0.0.1:1/dav/
            user = fixture
            vendor = other
            [elsewhere]
            type = webdav
            url = http://127.0.0.1:1/other/
            user = fixture
            vendor = other
            [saved-alias]
            type = alias
            remote = original:docs
            [second-connection]
            type = webdav
            url = http://127.0.0.1:1/dav/docs/child/
            user = fixture
            vendor = other
            """;
        var paths = new ApplicationPaths(Directory.CreateTempSubdirectory("resodrive-storage-adoption-").FullName);
        var original = Define("saved-alias", 'R');
        var candidate = Define("second-connection", 'S');
        var originalScope = Assert.IsType<MountStorageScope>(MountStorageScope.Resolve(original.RemoteName, original.RemotePath,
            MountStorageScope.ParsePlainConfig(originalConfig)));
        try
        {
            paths.EnsureCreated();
            await File.WriteAllTextAsync(paths.ConfigFile, originalConfig);
            using (var store = new MountRecoveryStore(paths))
            {
                var fingerprint = "file:" + Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(paths.ConfigFile)));
                await store.RecordAsync(original, null, CancellationToken.None, fingerprint, storageScope: originalScope);
                await store.RecordAsync(original with { DisplayName = "Updated display name" }, null, CancellationToken.None);
            }

            var configAfterRetarget = originalConfig.Replace("remote = original:docs", "remote = elsewhere:", StringComparison.Ordinal);
            await File.WriteAllTextAsync(paths.ConfigFile, configAfterRetarget);

            var executable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var info = new ProcessStartInfo(executable)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            // Wait for the child to start executing before recording its Windows identity.
            foreach (var argument in new[] { "/d", "/q", "/c", "echo ready&set /p resodriveFixtureExit=" })
                info.ArgumentList.Add(argument);
            using var child = Process.Start(info)!;
            RcloneMountCoordinator? coordinator = null;
            try
            {
                Assert.Equal("ready", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
                child.Refresh();
                using (var ownership = new MountOwnershipStore(paths))
                {
                    await ownership.UpsertAsync(new(original.Id.Value, child.Id, child.StartTime.ToUniversalTime(),
                        child.MainModule!.FileName, "saved-alias:", "R:"), CancellationToken.None);
                }

                coordinator = new RcloneMountCoordinator(executable, paths.ConfigFile, paths, new EmptyInventory())
                {
                    CacheEnvironmentHasOverrides = () => false,
                    ConnectionProbe = (_, _) => Task.FromResult(true),
                };
                var current = adopt ? original : original with { Target = new MountTarget.Drive('T') };
                Assert.True((await coordinator.ReconcileAsync([current, candidate])).Succeeded);
                var survivingDrive = Assert.Single(coordinator.GetSnapshots(), drive => drive.MountId == original.Id);
                Assert.Equal(adopt ? MountLifecycle.Degraded : MountLifecycle.Failed, survivingDrive.Lifecycle);

                var result = await coordinator.StartAsync(candidate.Id);
                Assert.Equal(conflict, result.Error?.Code);
                Assert.False(child.HasExited);
                using var reloaded = new MountRecoveryStore(paths);
                Assert.Equal(originalScope, reloaded.Find(original.Id)?.StorageScope);
                Assert.Null(reloaded.Find(candidate.Id));
            }
            finally
            {
                try
                {
                    if (!child.HasExited)
                    {
                        child.StandardInput.Close();
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        child.Kill();
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    if (coordinator is not null) await coordinator.DisposeAsync();
                }
            }
        }
        finally { Directory.Delete(paths.Root, recursive: true); }
    }

    private static MountDefinition Define(string remote, char letter) => new()
    {
        Id = MountId.New(), DisplayName = remote, RemoteName = remote, Target = new MountTarget.Drive(letter),
        Restart = new RestartPolicy { Enabled = false },
    };

    private sealed class EmptyInventory : IMountTargetInventory
    {
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlySet<char>>(new HashSet<char>()));

        public Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }
}
