using ResoDrive.Windows;

namespace ResoDrive.Windows.Tests;

public sealed class MountOwnershipStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepairWritePreservesVerifiedOwnershipBackup(bool missingPrimary)
    {
        var root = Path.Combine(Path.GetTempPath(), "rdrive-ownership-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new ApplicationPaths(root);
            paths.EnsureCreated();
            using var store = new MountOwnershipStore(paths);
            var first = new OwnedMount(Guid.NewGuid(), 1, DateTime.UtcNow, "rclone.exe", "first:", "R:");
            var second = first with { MountId = Guid.NewGuid(), ProcessId = 2, Source = "second:", Target = "S:" };
            await store.UpsertAsync(first, CancellationToken.None);
            await store.UpsertAsync(second, CancellationToken.None);
            var backup = await File.ReadAllTextAsync(paths.OwnershipFile + ".bak");
            if (missingPrimary) File.Delete(paths.OwnershipFile);
            else await File.WriteAllTextAsync(paths.OwnershipFile, "not json");

            await store.UpsertAsync(second, CancellationToken.None);
            Assert.Equal(backup, await File.ReadAllTextAsync(paths.OwnershipFile + ".bak"));
            await File.WriteAllTextAsync(paths.OwnershipFile, "interrupted again");
            Assert.Equal(first, Assert.Single(await store.LoadAsync(CancellationToken.None)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[null]")]
    public async Task UnreadableRecordsCannotBeOverwrittenAsAnEmptyCatalog(string json)
    {
        var root = Path.Combine(Path.GetTempPath(), "rdrive-ownership-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new ApplicationPaths(root);
            paths.EnsureCreated();
            await File.WriteAllTextAsync(paths.OwnershipFile, json);
            using var store = new MountOwnershipStore(paths);
            await Assert.ThrowsAsync<IOException>(() => store.LoadAsync(CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => store.UpsertAsync(new OwnedMount(Guid.NewGuid(), 1, DateTime.UtcNow, "rclone.exe", "remote:", "R:"), CancellationToken.None));
            Assert.Equal(json, await File.ReadAllTextAsync(paths.OwnershipFile));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
    [Fact]
    public void LiveUnverifiedProcessIsNotTreatedAsGone()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var owned = new OwnedMount(Guid.NewGuid(), process.Id, process.StartTime.ToUniversalTime(), "missing-rclone.exe", "remote:", "R:");
        Assert.Null(MountOwnershipStore.TryOpenVerified(owned, out var issue));
        Assert.Contains("image path differs", issue, StringComparison.Ordinal);
        Assert.False(MountOwnershipStore.IsDefinitelyGone(owned));
        Assert.True(MountOwnershipStore.IsDefinitelyGone(owned with { StartTimeUtc = owned.StartTimeUtc.AddMinutes(-1) }));
    }

    [Fact]
    public void IsSameExecutablePath_NormalizesEquivalentPaths()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rdrive-ownership");
        var canonical = Path.Combine(directory, "rclone.exe");
        var equivalent = Path.Combine(directory, ".", "rclone.exe");

        Assert.True(MountOwnershipStore.IsSameExecutablePath(canonical, equivalent));
        Assert.False(MountOwnershipStore.IsSameExecutablePath(
            canonical,
            Path.Combine(Path.GetTempPath(), "portable", "rclone.exe")));
    }

    [Fact]
    public void IsSameExecutablePath_RejectsInvalidPersistedPath()
    {
        Assert.False(MountOwnershipStore.IsSameExecutablePath("rclone.exe", "bad\0path"));
        Assert.False(MountOwnershipStore.IsSameExecutablePath(null, "rclone.exe"));
    }

    [Fact]
    public async Task LoadAsync_RecoversFromAtomicBackupWhenPrimaryIsCorrupt()
    {
        var root = Path.Combine(Path.GetTempPath(), "rdrive-ownership-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new ApplicationPaths(root);
            paths.EnsureCreated();
            using var store = new MountOwnershipStore(paths);
            var first = new OwnedMount(Guid.NewGuid(), 1, DateTime.UtcNow, "rclone.exe", "first:", "R:");
            var second = new OwnedMount(Guid.NewGuid(), 2, DateTime.UtcNow, "rclone.exe", "second:", "S:");
            await store.UpsertAsync(first, CancellationToken.None);
            await store.UpsertAsync(second, CancellationToken.None);
            var backupText = await File.ReadAllTextAsync(paths.OwnershipFile + ".bak");
            Assert.Contains(first.MountId.ToString(), backupText);
            Assert.Single(System.Text.Json.JsonSerializer.Deserialize<OwnedMount[]>(backupText)!);
            await File.WriteAllTextAsync(paths.OwnershipFile, "not json");

            var recovered = await store.LoadAsync(CancellationToken.None);

            Assert.Equal(first.MountId, Assert.Single(recovered).MountId);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TemporarilyLockedPrimaryDoesNotRevertToTheOlderOwnershipBackup()
    {
        var root = Path.Combine(Path.GetTempPath(), "rdrive-ownership-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new ApplicationPaths(root);
            paths.EnsureCreated();
            using var store = new MountOwnershipStore(paths);
            var first = new OwnedMount(Guid.NewGuid(), 1, DateTime.UtcNow, "rclone.exe", "first:", "R:");
            var second = first with { MountId = Guid.NewGuid(), ProcessId = 2, Source = "second:", Target = "S:" };
            await store.UpsertAsync(first, CancellationToken.None);
            await store.UpsertAsync(second, CancellationToken.None);

            Task<IReadOnlyList<OwnedMount>> reading;
            using (new FileStream(paths.OwnershipFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                reading = store.LoadAsync(CancellationToken.None);
                Assert.False(reading.IsCompleted);
            }

            var loaded = await reading;
            Assert.Contains(first, loaded);
            Assert.Contains(second, loaded);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task TemporarilyLockedOwnershipFileCanBeReplacedWithoutDroppingOtherRecords()
    {
        var root = Path.Combine(Path.GetTempPath(), "rdrive-ownership-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new ApplicationPaths(root);
            paths.EnsureCreated();
            using var store = new MountOwnershipStore(paths);
            var first = new OwnedMount(Guid.NewGuid(), 1, DateTime.UtcNow, "rclone.exe", "first:", "R:");
            var second = first with { MountId = Guid.NewGuid(), ProcessId = 2, Source = "second:", Target = "S:" };
            await store.UpsertAsync(first, CancellationToken.None);
            await store.UpsertAsync(second, CancellationToken.None);

            using var held = new FileStream(paths.OwnershipFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            var removal = store.RemoveAsync(first.MountId, CancellationToken.None);
            await Task.Delay(50);
            held.Dispose();
            await removal;
            Assert.Equal(second, Assert.Single(await store.LoadAsync(CancellationToken.None)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
