using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows.Tests;

public sealed class MountStartPreflightTests : IDisposable
{
    private readonly ApplicationPaths _paths = new(Path.Combine(Path.GetTempPath(), "resodrive-start-preflight", Guid.NewGuid().ToString("N")));

    [Fact]
    public async Task EightStartsShareThreeConfigReadersAndExplicitRecoveryDoesNotWaitBehindThem()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(_paths.ConfigFile, "protected fixture");
        await File.WriteAllTextAsync(_paths.ConfigSecretFile, "disposable");
        await File.WriteAllTextAsync(_paths.RcloneExecutable, "the probe prevents any launch");
        var remotes = new BlockedRemotes();
        await using var coordinator = new RcloneMountCoordinator(_paths.RcloneExecutable, _paths.ConfigFile, _paths, new EmptyInventory())
        {
            RemoteConfiguration = remotes,
            DirectConnectionProbeAllowed = _ => true,
            ConnectionProbe = (_, _) => Task.FromResult(false),
        };
        var drives = Enumerable.Range(0, 9).Select(index => new MountDefinition
        {
            Id = MountId.New(), DisplayName = $"Drive {index}", RemoteName = $"remote{index}",
            Target = new MountTarget.Drive((char)('D' + index)), Enabled = true
        }).ToArray();
        Assert.True((await coordinator.ReconcileAsync(drives)).Succeeded);
        var starts = drives.Take(8).Select(drive => coordinator.StartAsync(drive.Id)).ToArray();
        Task<OperationResult>? recovery = null;
        try
        {
            await remotes.ThreeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            recovery = coordinator.RecoverCacheAndMountAsync(drives[8].Id);
            await remotes.RecoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, remotes.NormalCalls);
        }
        finally
        {
            remotes.Release.TrySetResult();
            var results = await Task.WhenAll(recovery is null ? starts : [.. starts, recovery]).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(results, result => Assert.True(result.Succeeded, result.Error?.Message));
        }
        Assert.Equal(8, remotes.NormalCalls);
        Assert.Equal(3, remotes.NormalCallsAtPeak);
    }

    public void Dispose()
    {
        if (Directory.Exists(_paths.Root)) Directory.Delete(_paths.Root, recursive: true);
    }

    private sealed class BlockedRemotes : IRcloneRemoteConfigurationAccess
    {
        private int _active;
        internal int NormalCallsAtPeak { get; private set; }
        internal int NormalCalls;
        internal TaskCompletionSource ThreeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RecoveryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> ReadAsync(
            string executablePath, string configPath, string passwordCommand, IReadOnlyCollection<string> remoteNames, CancellationToken token)
        {
            var name = Assert.Single(remoteNames);
            if (name == "remote8") RecoveryEntered.TrySetResult();
            else
            {
                Interlocked.Increment(ref NormalCalls);
                var active = Interlocked.Increment(ref _active);
                Assert.InRange(active, 1, 3);
                if (active == 3)
                {
                    NormalCallsAtPeak = active;
                    ThreeEntered.TrySetResult();
                }
            }
            await Release.Task.WaitAsync(token);
            if (name != "remote8") Interlocked.Decrement(ref _active);
            return new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                [name] = new Dictionary<string, string> { ["type"] = "webdav", ["url"] = $"https://{name}.example.test/" }
            };
        }
    }

    private sealed class EmptyInventory : IMountTargetInventory
    {
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlySet<char>>(new HashSet<char>()));
        public Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }
}
