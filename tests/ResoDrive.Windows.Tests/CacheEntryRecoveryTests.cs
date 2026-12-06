using System.Text.Json;

namespace ResoDrive.Windows.Tests;

public sealed class CacheEntryRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "resodrive-cache-recovery-" + Guid.NewGuid().ToString("N"));
    private const string OriginalMetadata = "{\"Dirty\":false,\"Size\":4}\n,\n\"Dirty\":false\n}";
    private string Cache => Path.Combine(_root, "cache");
    private string MetadataRoot => Path.Combine(Cache, "vfsMeta", "remote");
    private string Metadata => Path.Combine(MetadataRoot, "file.bin");
    private string Data => Path.Combine(Cache, "vfs", "remote", "file.bin");
    private string Mounted => Path.Combine(_root, "mounted");
    private string Backups => Path.Combine(_root, "backups");

    public CacheEntryRecoveryTests()
    {
        Directory.CreateDirectory(MetadataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(Data)!);
        Directory.CreateDirectory(Mounted);
        File.WriteAllText(Metadata, OriginalMetadata);
        File.WriteAllText(Data, "data");
        File.WriteAllText(Path.Combine(Mounted, "file.bin"), "data");
    }

    [Fact]
    public async Task MatchingServerCopyAllowsRcloneReadOnlyAfterVerifiedBackups()
    {
        var read = false;
        var result = await Recover((_, destination, _) =>
        {
            var backup = Path.GetDirectoryName(destination)!;
            Assert.Equal(OriginalMetadata, File.ReadAllText(Path.Combine(backup, "metadata.original.bin")));
            Assert.Equal("data", File.ReadAllText(Path.Combine(backup, "cached-file.original.bin")));
            Assert.True(File.Exists(Path.Combine(backup, "manifest.json")));
            File.WriteAllText(destination, "data");
            return Task.CompletedTask;
        }, readMounted: (_, _) =>
        {
            read = true;
            File.WriteAllText(Metadata, "{\"Dirty\":false,\"Size\":4}");
            return Task.CompletedTask;
        });
        Assert.True(result.Recovered);
        Assert.True(read);
        Assert.Equal("data", File.ReadAllText(Data));
        AssertBackups(result);
        Assert.Empty(DirtyCacheReader.Read(MetadataRoot, Cache, CancellationToken.None).Files);
    }

    [Fact]
    public async Task DifferentServerBytesPreserveBothCopiesAndNeverReadTheMount()
    {
        var read = false;
        var result = await Recover((_, destination, token) => File.WriteAllTextAsync(destination, "different", token),
            readMounted: (_, _) => { read = true; return Task.CompletedTask; });
        Assert.False(result.Recovered);
        Assert.False(read);
        AssertOriginals();
        AssertBackups(result);
        Assert.Equal("different", File.ReadAllText(Path.Combine(result.BackupDirectory!, "server-file.bin")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentCacheChangesStopRecoveryWithoutOverwritingTheNewBytes(bool metadataChanged)
    {
        var read = false;
        var result = await Recover((_, destination, _) =>
        {
            File.WriteAllText(destination, "data");
            File.WriteAllText(metadataChanged ? Metadata : Data, "concurrent change");
            return Task.CompletedTask;
        }, readMounted: (_, _) => { read = true; return Task.CompletedTask; });
        Assert.False(result.Recovered);
        Assert.False(read);
        Assert.Equal("concurrent change", File.ReadAllText(metadataChanged ? Metadata : Data));
        AssertBackups(result);
    }

    [Fact]
    public async Task FailedDownloadKeepsOriginalsAndVerifiedBackup()
    {
        var result = await Recover((_, _, _) => throw new IOException("server unavailable"));
        Assert.False(result.Recovered);
        AssertOriginals();
        AssertBackups(result);
    }

    [Fact]
    public async Task CancellationAfterBackupDoesNotDiscardItOrReadTheMount()
    {
        using var cancellation = new CancellationTokenSource();
        var read = false;
        var result = await Recover((_, _, token) => { cancellation.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
            readMounted: (_, _) => { read = true; return Task.CompletedTask; }, token: cancellation.Token);
        Assert.False(result.Recovered);
        Assert.False(read);
        AssertOriginals();
        AssertBackups(result);
    }

    [Fact]
    public async Task ChangedAccountOrDriveStopsRecoveryAfterBackup()
    {
        var checks = 0;
        var read = false;
        var result = await Recover(DownloadMatching, () => ++checks == 1,
            (_, _) => { read = true; return Task.CompletedTask; });
        Assert.False(result.Recovered);
        Assert.False(read);
        AssertOriginals();
        AssertBackups(result);
    }

    [Theory]
    [InlineData("{\"Dirty\":true,\"Size\":4}")]
    [InlineData("{\"Dirty\":false,\"Size\":3}")]
    [InlineData("{\"Dirty\":true,\"Dirty\":false,\"Size\":4}")]
    [InlineData(OriginalMetadata)]
    public async Task StillDirtyMalformedOrWrongSizeMetadataCannotBeDeclaredRepaired(string afterRead)
    {
        var result = await Recover(DownloadMatching, readMounted: (_, _) =>
        {
            File.WriteAllText(Metadata, afterRead);
            return Task.CompletedTask;
        });
        Assert.False(result.Recovered);
        Assert.Equal("data", File.ReadAllText(Data));
        AssertBackups(result);
    }

    [Fact]
    public async Task AnOpenWriterCannotBeMistakenForAStableBackup()
    {
        using var writer = new FileStream(Data, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var result = await Recover(DownloadMatching);
        Assert.False(result.Recovered);
        writer.Dispose();
        AssertOriginals();
    }

    [Fact]
    public async Task CacheAndBackupPathOverlapIsRejectedBeforeAnyCopy()
    {
        var issue = Issue();
        var result = await CacheEntryRecovery.RecoverAsync(issue, Cache, Mounted, Path.Combine(Cache, "backups"),
            DownloadMatching, () => true, null, null, CancellationToken.None);
        Assert.False(result.Recovered);
        Assert.Null(result.BackupDirectory);
        AssertOriginals();
    }

    [Fact]
    public void MalformedCleanPrefixCannotAuthorizeStopAndKeepsPreviousPendingCounts()
    {
        var issue = Issue();
        Assert.Equal(Metadata, issue.MetadataFile);
        Assert.Equal(MetadataRoot, issue.MetadataRoot);
        var observation = new MountUploadObservation(null, new VfsTransferStatus(2, 1, 0, 4, false)) { CacheMetadataInvalid = true };
        Assert.True(observation.BlocksStop);
        Assert.True(observation.HasCacheError);
        var snapshot = new ResoDrive.Core.Domain.MountSnapshot { MountId = ResoDrive.Core.Domain.MountId.New() }.WithTransfers(observation);
        var wire = HostProtocol.ToStatus(snapshot);
        Assert.True(wire.CacheMetadataInvalid);
        Assert.True(wire.UploadStatusStale);
        Assert.Equal(2, wire.UploadsQueued);
        Assert.Equal(1, wire.UploadsInProgress);
    }

    [Theory]
    [InlineData(@"C:\data\backup", @"C:\data", true)]
    [InlineData(@"C:\data", @"C:\data", true)]
    [InlineData(@"C:\data-other\backup", @"C:\data", false)]
    [InlineData(@"D:\backup", @"C:\data", false)]
    public void PathContainmentRespectsDirectoryBoundaries(string path, string parent, bool inside)
        => Assert.Equal(inside, CacheEntryRecovery.Within(path, parent));

    [Fact]
    public async Task MissingMountOwnershipCannotLaunchRecovery()
    {
        var paths = new ApplicationPaths(Path.Combine(_root, "empty-account"));
        var result = await new CacheMetadataRecoveryService(paths).RecoverAsync(Guid.NewGuid(), null);
        Assert.False(result.Recovered);
        Assert.Null(result.BackupDirectory);
        AssertOriginals();
    }

    [Fact]
    public async Task WipeRemovesTheManagedCachedAndServerCopiesBeforeAcknowledging()
    {
        var paths = new ApplicationPaths(_root);
        var service = new CacheMetadataRecoveryService(paths);
        var result = await service.RecoverEntryAsync(Issue(), Mounted,
            (_, destination, token) => File.WriteAllTextAsync(destination, "disposable server contents", token),
            () => true, null, CancellationToken.None);
        Assert.False(result.Recovered);
        AssertBackups(result);
        Assert.Equal(paths.RecoveryBackups, Path.GetDirectoryName(result.BackupDirectory));
        Assert.True(File.Exists(Path.Combine(result.BackupDirectory!, "server-file.bin")));

        using var http = new HttpClient(new WipeAcknowledgement(() =>
        {
            Assert.False(Directory.Exists(paths.RecoveryBackups));
            Assert.False(File.Exists(Data));
            Assert.True(File.Exists(Path.Combine(Mounted, "file.bin")));
        }));
        using var client = new RemoteWipeClient(http);
        var wipe = new RemoteWipeCoordinator(paths, client);
        await wipe.AcceptAsync(new RemoteWipeRegistration(Guid.NewGuid(), "https://cloud.example/remote.php/dav/files/test",
            "https://cloud.example", "test", "disposable-token"), CancellationToken.None);
        await wipe.ResumeAsync(_ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(RemoteWipePhase.Completed, new RemoteWipeStateStore(paths).Read()!.Phase);
        await Assert.ThrowsAsync<IOException>(() => service.RecoverEntryAsync(
            new CacheMetadataException(MetadataRoot, Metadata, new JsonException()), Mounted,
            (_, _, _) => throw new InvalidOperationException("A stale repair must not download again."),
            () => true, null, CancellationToken.None));
        Assert.False(Directory.Exists(paths.RecoveryBackups));
    }

    [Fact]
    public async Task InterruptedManifestWriteKeepsThePreviousCompleteFile()
    {
        var path = Path.Combine(_root, "manifest.json");
        await CacheRecoveryManifest.WriteAsync(path, new { Pending = 7 }, CancellationToken.None);
        var original = await File.ReadAllTextAsync(path);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CacheRecoveryManifest.WriteAsync(path, new { Pending = 0 }, new CancellationToken(canceled: true)));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp"));
    }

    private sealed class WipeAcknowledgement(Action assertCleanup) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.EndsWith("/index.php/core/wipe/success", request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            assertCleanup();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    private CacheMetadataException Issue() => Assert.Throws<CacheMetadataException>(() => DirtyCacheReader.Read(MetadataRoot, Cache, CancellationToken.None));
    private static Task DownloadMatching(string _, string destination, CancellationToken token) => File.WriteAllTextAsync(destination, "data", token);
    private Task<CacheRecoveryResult> Recover(Func<string, string, CancellationToken, Task> download,
        Func<bool>? canRecover = null, Func<string, CancellationToken, Task>? readMounted = null, CancellationToken token = default) =>
        CacheEntryRecovery.RecoverAsync(Issue(), Cache, Mounted, Backups, download, canRecover ?? (() => true), readMounted, null, token);
    private void AssertOriginals()
    {
        Assert.Equal(OriginalMetadata, File.ReadAllText(Metadata));
        Assert.Equal("data", File.ReadAllText(Data));
    }
    private static void AssertBackups(CacheRecoveryResult result)
    {
        Assert.NotNull(result.BackupDirectory);
        Assert.Equal(OriginalMetadata, File.ReadAllText(Path.Combine(result.BackupDirectory, "metadata.original.bin")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(result.BackupDirectory, "cached-file.original.bin")));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.BackupDirectory, "manifest.json")));
        Assert.Equal("file.bin", manifest.RootElement.GetProperty("RelativePath").GetString());
    }
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
