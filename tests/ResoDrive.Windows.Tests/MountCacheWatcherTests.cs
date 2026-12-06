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
        var metadataWatcher = typeof(MountCacheWatcher).GetField("_metadataWatcher", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(watcher);
        typeof(MountCacheWatcher).GetMethod("WatcherError", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(watcher, [metadataWatcher, new ErrorEventArgs(new InternalBufferOverflowException())]);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(await changes.Reader.ReadAsync(deadline.Token));
        Assert.False(watcher.IsWatching);

        Assert.True(watcher.EnsureWatching());
        var file = Path.Combine(_cacheRoot, "vfsMeta", "after-overflow");
        await File.WriteAllTextAsync(file, """{"Dirty":true,"Size":1}""");
        await WaitForFileAsync(changes.Reader, file, deadline.Token);
    }

    private static async Task WaitForFileAsync(ChannelReader<string?> changes, string file, CancellationToken token)
    {
        while (!string.Equals(await changes.ReadAsync(token), file, StringComparison.OrdinalIgnoreCase)) { }
    }

    public void Dispose() => Directory.Delete(_cacheRoot, recursive: true);
}
