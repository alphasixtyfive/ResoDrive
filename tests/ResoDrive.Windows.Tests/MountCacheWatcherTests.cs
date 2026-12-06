using System.Reflection;
using System.Threading.Channels;

namespace ResoDrive.Windows.Tests;

public sealed class MountCacheWatcherTests : IDisposable
{
    private readonly string _cacheRoot = Directory.CreateTempSubdirectory("resodrive-cache-watcher-").FullName;

    [Fact]
    public async Task WatchesMetadataWithoutReceivingCachedFileWrites()
    {
        var changes = Channel.CreateUnbounded<string?>();
        using var watcher = new MountCacheWatcher(_cacheRoot, (path, _) => changes.Writer.TryWrite(path));
        Assert.True(watcher.IsWatching);
        var data = Path.Combine(_cacheRoot, "vfs", "remote");
        Directory.CreateDirectory(data);
        await File.WriteAllTextAsync(Path.Combine(data, "large-file"), "cached contents");

        var metadata = Path.Combine(_cacheRoot, "vfsMeta", "remote");
        Directory.CreateDirectory(metadata);
        var file = Path.Combine(metadata, "large-file");
        await File.WriteAllTextAsync(file, """{"Dirty":true,"Size":15}""");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? observed;
        do
        {
            observed = await changes.Reader.ReadAsync(deadline.Token);
            if (observed is not null)
                Assert.StartsWith(Path.Combine(_cacheRoot, "vfsMeta") + Path.DirectorySeparatorChar, observed, StringComparison.OrdinalIgnoreCase);
        } while (!string.Equals(file, observed, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReattachesAfterMetadataDirectoryIsReplaced()
    {
        var changes = Channel.CreateUnbounded<string?>();
        using var watcher = new MountCacheWatcher(_cacheRoot, (path, _) => changes.Writer.TryWrite(path));
        Assert.True(changes.Reader.TryRead(out _)); // Initial watch installation.
        var metadata = Path.Combine(_cacheRoot, "vfsMeta");
        Directory.Move(metadata, Path.Combine(_cacheRoot, "old-metadata"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(await changes.Reader.ReadAsync(deadline.Token));
        Assert.False(watcher.EnsureWatching());

        Directory.CreateDirectory(metadata);
        Assert.Null(await changes.Reader.ReadAsync(deadline.Token));
        Assert.True(watcher.EnsureWatching());
        var file = Path.Combine(metadata, "new-metadata");
        await File.WriteAllTextAsync(file, """{"Dirty":true,"Size":1}""");
        await WaitForFileAsync(changes.Reader, file, deadline.Token);
    }

    [Fact]
    public async Task InvalidatesAllDriveObservationsWhenTheWatcherOverflows()
    {
        var changes = Channel.CreateUnbounded<string?>();
        using var watcher = new MountCacheWatcher(_cacheRoot, (path, _) => changes.Writer.TryWrite(path));
        Assert.True(changes.Reader.TryRead(out _));
        SimulateOverflow(watcher);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(await changes.Reader.ReadAsync(deadline.Token));
        Assert.False(watcher.IsWatching);

        Assert.True(watcher.EnsureWatching());
        var file = Path.Combine(_cacheRoot, "vfsMeta", "after-overflow");
        await File.WriteAllTextAsync(file, """{"Dirty":true,"Size":1}""");
        await WaitForFileAsync(changes.Reader, file, deadline.Token);
    }

    [Fact]
    public async Task RearmedWatcherPublishesNewEpochBeforeTheInvalidationCallbackFinishes()
    {
        var rearmEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var invalidations = 0;
        using var watcher = new MountCacheWatcher(_cacheRoot, (path, _) =>
        {
            // Initial watch and overflow complete normally. Pause just the rearm
            // notification while a different drive asks whether its proof is current.
            if (path is not null || Interlocked.Increment(ref invalidations) != 3) return;
            rearmEntered.SetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        var original = watcher.ActiveEpoch;
        Assert.NotNull(original);
        SimulateOverflow(watcher);
        Assert.Null(watcher.ActiveEpoch);

        var rearm = Task.Run(watcher.EnsureWatching);
        try
        {
            await rearmEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var current = watcher.ActiveEpoch;
            Assert.NotNull(current);
            Assert.NotEqual(original, current);
        }
        finally { release.Set(); }
        Assert.True(await rearm.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static void SimulateOverflow(MountCacheWatcher watcher)
    {
        var metadataWatcher = typeof(MountCacheWatcher).GetField("_metadataWatcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher);
        typeof(MountCacheWatcher).GetMethod("WatcherError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(watcher, [metadataWatcher, new ErrorEventArgs(new InternalBufferOverflowException())]);
    }

    private static async Task WaitForFileAsync(ChannelReader<string?> changes, string file, CancellationToken token)
    {
        while (!string.Equals(await changes.ReadAsync(token), file, StringComparison.OrdinalIgnoreCase)) { }
    }

    public void Dispose() => Directory.Delete(_cacheRoot, recursive: true);
}
