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
        var row = new MountRow(new MountSettings { Id = id, DisplayName = "Disposable drive", RemoteName = "remote", Enabled = false },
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

    [Fact]
    public void MetadataWarningDoesNotHideThePreviousProcessFailure()
    {
        var id = Guid.NewGuid();
        const string processIssue = "Windows could not query the previous process (Windows error 5).";
        var status = new HostMountStatus(id, "Degraded", "Drive is not responding", UploadStatusStale: true)
        {
            CacheMetadataInvalid = true,
            CacheRecoverySuggested = true,
        };
        var row = new MountRow(new MountSettings { Id = id, DisplayName = "Disposable drive", RemoteName = "remote" }, status);

        row.ApplyStatus(status with { PreviousProcessIssue = processIssue });

        Assert.True(row.CanRecoverCacheAndMount);
        Assert.Equal("Cache metadata needs attention", row.UploadActivityText);
        Assert.Equal(processIssue, row.ErrorDetail);
    }

    [Theory]
    [InlineData("Failed", true, true, true)]
    [InlineData("Stopped", true, true, true)]
    [InlineData("Degraded", true, true, true)]
    [InlineData("Degraded", true, false, false)]
    [InlineData("Starting", true, true, false)]
    [InlineData("Mounted", true, true, false)]
    [InlineData("Failed", false, true, false)]
    [InlineData("Failed", true, false, false)]
    public void MountRecoveryPromptRequiresAnEnabledDriveInAnActionableStateAndAHostOffer(
        string lifecycle, bool enabled, bool suggested, bool expected)
    {
        var id = Guid.NewGuid();
        var row = new MountRow(new MountSettings { Id = id, DisplayName = "Disposable drive", RemoteName = "remote", Enabled = enabled },
            new HostMountStatus(id, lifecycle, "Cache needs attention")
            {
                UploadRecoveryRequired = lifecycle != "Degraded",
                CacheRecoverySuggested = suggested
            });

        Assert.Equal(expected, row.CanRecoverCacheAndMount);
        if (expected)
        {
            Assert.Equal("Recover", row.ActionText);
            Assert.Equal(Visibility.Visible, row.ErrorVisibility);
            Assert.Equal("Cache needs attention", row.ErrorDetail);
        }
        row.MarkHostUnavailable();
        Assert.False(row.CanRecoverCacheAndMount);
    }

    [Fact]
    public void DismissedPromptStaysDismissedDuringRetriesAndIncompleteObservations()
    {
        var id = Guid.NewGuid();
        var history = new CacheRecoveryPromptHistory();
        Assert.True(history.TryMarkNotification(id));
        Assert.False(history.TryMarkNotification(id));
        history.MarkOffered(id);
        var failed = new HostMountStatus(id, "Failed", "Cache needs attention")
        {
            UploadRecoveryRequired = true,
            CacheRecoverySuggested = true
        };
        var mounted = new HostMountStatus(id, "Mounted", "Mounted");

        history.Observe(new HostResponse(true, Mounts: [failed]));
        history.Observe(new HostResponse(true, Mounts: [mounted with { Lifecycle = "Starting" }]));
        history.Observe(new HostResponse(true, Mounts: [mounted with { UploadStatusChecking = true }]));
        history.Observe(new HostResponse(true, Mounts: [], MountStatusTruncated: true));
        history.Observe(new HostResponse(false, Mounts: [mounted]));
        Assert.True(history.HasOffered(id));
        Assert.False(history.TryMarkNotification(id));

        history.Observe(new HostResponse(true, Mounts: [mounted]));
        Assert.False(history.HasOffered(id));
        Assert.True(history.TryMarkNotification(id));
    }
}
