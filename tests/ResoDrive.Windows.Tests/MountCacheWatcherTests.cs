using System.Reflection;
using System.Threading.Channels;

namespace ResoDrive.Windows.Tests;

public sealed class MountCacheWatcherTests : IDisposable
{
    private readonly string _cacheRoot = Directory.CreateTempSubdirectory("resodrive-cache-watcher-").FullName;

    [Fact]
    public async Task WatchesDataNamesAndMetadataWritesForTheSameScope()
    {
        var changes = Channel.CreateUnbounded<string?>();
        using var watcher = new MountCacheWatcher(_cacheRoot, (path, _) => changes.Writer.TryWrite(path));
        Assert.True(watcher.IsWatching);
        var data = Path.Combine(_cacheRoot, "vfs", "remote");
        Directory.CreateDirectory(data);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var dataFile = Path.Combine(data, "large-file");
        var metadataDirectory = Path.Combine(_cacheRoot, "vfsMeta", "remote");
        var metadataFile = Path.Combine(metadataDirectory, "large-file");
        await File.WriteAllTextAsync(dataFile, "cached contents", deadline.Token);
        await WaitForFileAsync(changes.Reader, metadataFile, deadline.Token);

        // The rename comes from the same watcher after the payload write. The
        // renamed entry has a distinct path, so a write event would expose itself here.
        await File.AppendAllTextAsync(dataFile, " appended", deadline.Token);
        var renamed = Path.Combine(data, "renamed");
        File.Move(dataFile, renamed);
        var renamedMetadata = Path.Combine(metadataDirectory, "renamed");
        Assert.Equal(renamedMetadata, await changes.Reader.ReadAsync(deadline.Token));

        Directory.CreateDirectory(metadataDirectory);
        await File.WriteAllTextAsync(metadataFile, """{"Dirty":true,"Size":15}""", deadline.Token);
        await WaitForFileAsync(changes.Reader, metadataFile, deadline.Token);
        while (changes.Reader.TryRead(out _)) { }
        await File.WriteAllTextAsync(metadataFile, """{"Dirty":false,"Size":15}""", deadline.Token);
        await WaitForFileAsync(changes.Reader, metadataFile, deadline.Token);
    }

    [Fact]
    public async Task ReattachesAfterDataDirectoryIsReplaced()
    {
        var changes = Channel.CreateUnbounded<string?>();
        using var watcher = new MountCacheWatcher(_cacheRoot, (path, _) => changes.Writer.TryWrite(path));
        Assert.True(changes.Reader.TryRead(out _));
        var data = Path.Combine(_cacheRoot, "vfs");
        Directory.Move(data, Path.Combine(_cacheRoot, "old-data"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(await changes.Reader.ReadAsync(deadline.Token));
        Assert.False(watcher.EnsureWatching());

        Directory.CreateDirectory(data);
        Assert.Null(await changes.Reader.ReadAsync(deadline.Token));
        Assert.True(watcher.EnsureWatching());
        await File.WriteAllTextAsync(Path.Combine(data, "unpaired"), "cached contents", deadline.Token);
        await WaitForFileAsync(changes.Reader, Path.Combine(_cacheRoot, "vfsMeta", "unpaired"), deadline.Token);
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
