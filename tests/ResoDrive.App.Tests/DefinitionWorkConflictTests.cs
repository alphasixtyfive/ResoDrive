using ResoDrive.Core.Settings;
using ResoDrive.Host;

namespace ResoDrive.App.Tests;

public sealed class DefinitionWorkConflictTests
{
    [Fact]
    public void ChangedUnmountedDriveDoesNotConflictWithUnrelatedMountedDrive()
    {
        var edited = Mount('U', "Unimor");
        var mounted = Mount('M', "Mounted");

        var changes = new DefinitionWorkConflict(
            [edited, mounted],
            [edited with { DisplayName = "Updated" }, mounted]);
        var analysis = changes.FindActiveWork(
            [mounted.Id],
            [],
            []);

        Assert.False(analysis.HasBlockingWork);
        Assert.Empty(analysis.ActiveChangedMountIds);
    }

    [Fact]
    public void ChangedMountedDriveConflicts()
    {
        var edited = Mount('U', "Unimor");

        var changes = new DefinitionWorkConflict(
            [edited],
            [edited with { DisplayName = "Updated" }]);
        var analysis = changes.FindActiveWork(
            [edited.Id],
            [],
            []);

        Assert.False(analysis.HasBlockingWork);
        Assert.Contains(edited.Id, analysis.ActiveChangedMountIds);
    }

    [Fact]
    public void ChangedDriveConflictsWithItsQueuedSync()
    {
        var syncId = Guid.NewGuid();
        var edited = Mount('U', "Unimor") with
        {
            SyncJobs = [new SyncJobSettings
            {
                Id = syncId,
                DisplayName = "Backup",
                LocalPath = @"C:\Data"
            }]
        };

        var changes = new DefinitionWorkConflict(
            [edited],
            [edited with { DisplayName = "Updated" }]);
        var analysis = changes.FindActiveWork(
            [],
            [],
            [new(syncId, IsSync: true)]);

        Assert.True(analysis.HasBlockingWork);
    }

    [Fact]
    public void SyncOnlyChangeDoesNotRestartMountedDrive()
    {
        var edited = Mount('U', "Unimor");
        var replacement = edited with
        {
            SyncJobs = [new SyncJobSettings
            {
                Id = Guid.NewGuid(),
                DisplayName = "Backup",
                LocalPath = @"C:\Data"
            }]
        };

        var changes = new DefinitionWorkConflict(
            [edited],
            [replacement]);
        var analysis = changes.FindActiveWork(
            [edited.Id],
            [],
            []);

        Assert.True(changes.SettingsChanged);
        Assert.Empty(analysis.ActiveChangedMountIds);
        Assert.False(analysis.HasBlockingWork);
    }

    [Fact]
    public void NewDriveDoesNotInterruptExistingMountedDrive()
    {
        var mounted = Mount('M', "Mounted");
        var added = Mount('U', "Unimor");

        var changes = new DefinitionWorkConflict(
            [mounted],
            [mounted, added]);
        var analysis = changes.FindActiveWork(
            [mounted.Id],
            [],
            []);

        Assert.Empty(analysis.ActiveChangedMountIds);
        Assert.False(analysis.HasBlockingWork);
    }

    [Fact]
    public void UnrelatedQueuedOperationDoesNotBlockChange()
    {
        var edited = Mount('U', "Unimor");
        var other = Mount('M', "Other");

        var changes = new DefinitionWorkConflict(
            [edited, other],
            [edited with { DisplayName = "Updated" }, other]);
        var analysis = changes.FindActiveWork(
            [],
            [],
            [new(other.Id)]);

        Assert.False(analysis.HasBlockingWork);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReloadComparesNestedArgumentsByValue(bool editArgument)
    {
        var job = new SyncJobSettings
        {
            Id = Guid.NewGuid(),
            DisplayName = "Backup",
            LocalPath = @"C:\Data",
            Arguments = ["--transfers", "2"]
        };
        var current = Mount('U', "Drive") with { Arguments = ["--read-only"], SyncJobs = [job] };
        var incoming = current with
        {
            Arguments = ["--read-only"],
            SyncJobs = [job with { Arguments = ["--transfers", editArgument ? "4" : "2"] }]
        };

        var changes = new DefinitionWorkConflict([current], [incoming]);
        var analysis = changes.FindActiveWork([current.Id], [], [new(job.Id, IsSync: true)]);

        Assert.Equal(editArgument, changes.SettingsChanged);
        Assert.Equal(editArgument, analysis.HasBlockingWork);
        Assert.Empty(analysis.ActiveChangedMountIds);
    }

    private static MountSettings Mount(char driveLetter, string name) => new()
    {
        Id = Guid.NewGuid(),
        DisplayName = name,
        RemoteName = "remote",
        Target = new MountTargetSettings { DriveLetter = driveLetter }
    };
}
