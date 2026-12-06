using System.Reflection;
using ResoDrive.Windows;

namespace ResoDrive.Windows.Tests;

public sealed class CacheInspectionTests
{
    [Fact]
    public void AParentTimestampChangeDoesNotInvalidateASiblingProofButStructuralChangesDo()
    {
        var directory = Directory.CreateTempSubdirectory("resodrive-archive-scope-").FullName;
        var paths = new ApplicationPaths(directory);
        var metadataRoot = Path.Combine(paths.Cache, "vfsMeta");
        var target = Path.Combine(metadataRoot, "target");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.Combine(metadataRoot, "sibling"));
        var entry = new MountRecoveryEntry(Guid.NewGuid(), "target:", [], "Target", target);
        try
        {
            using var inspection = new OfflineCacheInspection(paths);
            var proof = inspection.WatchRecoveryScope(entry);
            Assert.NotNull(proof);
            Emit(new FileSystemEventArgs(WatcherChangeTypes.Changed, metadataRoot, "sibling"));
            Emit(new FileSystemEventArgs(WatcherChangeTypes.Changed, paths.Cache, "vfsMeta"));
            Assert.True(proof());

            Emit(new FileSystemEventArgs(WatcherChangeTypes.Changed, target, "entry"));
            Assert.False(proof());
            var next = inspection.WatchRecoveryScope(entry);
            Assert.NotNull(next);
            Emit(new FileSystemEventArgs(WatcherChangeTypes.Deleted, paths.Cache, "vfsMeta"));
            Assert.False(next());

            void Emit(FileSystemEventArgs change) => typeof(OfflineCacheInspection)
                .GetMethod("CacheChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(inspection, [change]);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task AResponseDeadlineDoesNotRestartTheProgressingScan()
    {
        using var inspection = new CacheInspection<int, int>();
        using var release = new ManualResetEventSlim();
        var first = inspection.GetOrStart(1, token =>
        {
            release.Wait(token);
            return 42;
        });
        Assert.NotNull(first);
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => first.WaitAsync(TimeSpan.FromMilliseconds(20)));
            var second = inspection.GetOrStart(1, _ => throw new InvalidOperationException("The scan should still be running."));
            Assert.Same(first, second);
        }
        finally { release.Set(); }

        var finished = await first.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(42, finished.Value);
        Assert.True(finished.IsFresh);
    }

    [Fact]
    public async Task AnInvalidatedScanNeverSuppliesAResultForAnotherGeneration()
    {
        using var inspection = new CacheInspection<int, int>();
        using var release = new ManualResetEventSlim();
        var first = inspection.GetOrStart(1, token =>
        {
            release.Wait(token);
            return 7;
        });
        Assert.NotNull(first);
        Assert.Null(inspection.GetOrStart(2, _ => 9));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var second = inspection.GetOrStart(2, _ => 9);
        Assert.NotNull(second);
        Assert.Equal(9, (await second.WaitAsync(TimeSpan.FromSeconds(4))).Value);
    }
}
