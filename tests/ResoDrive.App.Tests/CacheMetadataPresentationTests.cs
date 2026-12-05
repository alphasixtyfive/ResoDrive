using System.Windows;
using ResoDrive.Core.Settings;
using ResoDrive.Windows;

namespace ResoDrive.App.Tests;

public sealed class CacheMetadataPresentationTests
{
    [Theory]
    [InlineData("Stopped", true)]
    [InlineData("Failed", true)]
    [InlineData("Mounted", false)]
    public void OfflineCacheActionAppearsOnlyForInactiveDrivesWithRecovery(string lifecycle, bool expected)
    {
        var id = Guid.NewGuid();
        var row = new MountRow(new MountSettings { Id = id, DisplayName = "Disposable drive", RemoteName = "remote" },
            new HostMountStatus(id, lifecycle, "Cache recovery required") { UploadRecoveryRequired = true });
        Assert.Equal(expected, row.CanArchiveOfflineCache);
        Assert.Equal(expected ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed, row.ErrorVisibility);
    }

    [Fact]
    public void SavedCacheWarningDoesNotHideTheWorkingMount()
    {
        var id = Guid.NewGuid();
        var row = new MountRow(new MountSettings { Id = id, DisplayName = "Disposable drive", RemoteName = "remote" },
            new HostMountStatus(id, "Mounted", "No queued uploads", 0, 0) { CacheArchiveAvailable = true });
        Assert.True(row.IsMounted);
        Assert.Equal("Unmount", row.ActionText);
        Assert.Contains("Cache files saved for review", row.StatusLine);
        Assert.Equal(System.Windows.Visibility.Visible, row.ErrorVisibility);
    }

    [Fact]
    public void DamagedMetadataHasSpecificWarningAndRecoveryDetails()
    {
        var id = Guid.NewGuid();
        var row = new MountRow(new MountSettings { Id = id, DisplayName = "Disposable drive", RemoteName = "remote" },
            new HostMountStatus(id, "Degraded", "Cache metadata needs attention", UploadStatusStale: true) { CacheMetadataInvalid = true });
        Assert.Equal("Cache metadata needs attention", row.UploadActivityText);
        Assert.Equal(Visibility.Visible, row.ErrorVisibility);
        Assert.Contains("compares the cached file with the server", row.ErrorDetail, StringComparison.Ordinal);
        Assert.True(row.UploadNeedsAttention);
        row.ApplyStatus(new HostMountStatus(id, "Mounted", "No queued uploads", 0, 0));
        Assert.Equal(Visibility.Collapsed, row.ErrorVisibility);
        Assert.Equal(string.Empty, row.ErrorDetail);
        Assert.Equal(string.Empty, row.UploadActivityText);
    }

    [Fact]
    public void ANewMetadataFailureUpdatesAnOtherwiseUnchangedCard()
    {
        var id = Guid.NewGuid();
        var status = new HostMountStatus(id, "Mounted", "Upload status unavailable", UploadStatusStale: true);
        var row = new MountRow(new MountSettings { Id = id, DisplayName = "Disposable drive", RemoteName = "remote" }, status);
        Assert.Equal(Visibility.Collapsed, row.ErrorVisibility);
        row.ApplyStatus(status with { CacheMetadataInvalid = true });
        Assert.Equal("Cache metadata needs attention", row.UploadActivityText);
        Assert.Equal(Visibility.Visible, row.ErrorVisibility);
    }
}
