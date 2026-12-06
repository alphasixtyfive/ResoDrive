using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows.Tests;

[Collection(MountRecoveryInspectionGroup.Name)]
public sealed class MountCacheCredentialRecoveryTests : IDisposable
{
    private readonly ApplicationPaths _paths = new(Path.Combine(Path.GetTempPath(), "rdrive-cache-identity-tests", Guid.NewGuid().ToString("N")));

    [Theory]
    [InlineData("password and tuning", true)]
    [InlineData("tuning", true)]
    [InlineData("legacy tuning", false)]
    [InlineData("legacy password", false)]
    [InlineData("username", false)]
    [InlineData("endpoint", false)]
    [InlineData("vendor", false)]
    [InlineData("bearer token", false)]
    [InlineData("environment override", false)]
    [InlineData("cache mode", false)]
    [InlineData("cache path", false)]
    public async Task DirtyRecoveryOnlyProceedsWhenChangesPreserveTheProvenCacheScope(string change, bool permitted)
    {
        var original = Remote("obscured-old-password");
        var current = Remote("obscured-old-password");
        var definition = Definition();
        if (change is "password and tuning" or "legacy password" or "cache path") current["pass"] = "obscured-new-password";
        if (change == "username") current["user"] = "bob";
        if (change == "endpoint") current["url"] = "https://another.example.test/remote.php/dav/files/alice/";
        if (change == "vendor") current["vendor"] = "owncloud";
        if (change == "bearer token") current["bearer_token"] = "alternate-auth";
        if (change is "password and tuning" or "tuning" or "legacy tuning")
            definition = definition with { Arguments = ["--vfs-cache-mode=full", "--bwlimit", "2M", "--timeout=12s"] };
        if (change == "cache mode") definition = definition with { Arguments = ["--vfs-cache-mode=off"] };
        var (metadata, data) = await SeedAsync(definition, original,
            includeCredentialScope: !change.StartsWith("legacy", StringComparison.Ordinal),
            physicalNamespace: change == "cache path" ? "another-remote" : "remote");
        await using var coordinator = Coordinator(definition, current, driveOccupied: true,
            hasEnvironmentOverrides: change == "environment override");
        var reconciled = await coordinator.ReconcileAsync([definition], (_, _) => { }, CancellationToken.None);
        Assert.True(reconciled.Succeeded, reconciled.Error?.Message);

        var result = await coordinator.StartAsync(definition.Id);

        // A known occupied target prevents launching the fixture executable.
        // Reaching that check proves replay cleared the preflight identity check.
        Assert.Equal(permitted ? "mount.target_in_use" : "mount.cache_identity_changed", result.Error?.Code);
        Assert.Equal("pending contents", await File.ReadAllTextAsync(data));
        Assert.Contains("\"Dirty\":true", await File.ReadAllTextAsync(metadata), StringComparison.Ordinal);
        using var journal = new MountRecoveryStore(_paths);
        var record = Assert.Single(journal.GetEntries());
        Assert.Equal(MountCacheConfiguration.FromProtectedRemote(original, false).Exact, record.ConfigFingerprint);
        Assert.Equal("--timeout=10s", record.Arguments[^1]);
    }

    [Fact]
    public async Task ConfigurationReplacementDuringConnectivityCheckCannotAuthorizeReplay()
    {
        var original = Remote("obscured-old-password");
        var current = Remote("obscured-new-password");
        var definition = Definition();
        var (_, data) = await SeedAsync(definition, original, includeCredentialScope: true, physicalNamespace: "remote");
        await using var coordinator = Coordinator(definition, current, driveOccupied: false,
            connectionProbe: async token =>
            {
                await File.WriteAllTextAsync(_paths.ConfigFile, "changed protected file", token);
                return true;
            });
        Assert.True((await coordinator.ReconcileAsync([definition], (_, _) => { }, CancellationToken.None)).Succeeded);

        var result = await coordinator.StartAsync(definition.Id);

        Assert.Equal("mount.config_changed", result.Error?.Code);
        Assert.Equal("pending contents", await File.ReadAllTextAsync(data));
        using var journal = new MountRecoveryStore(_paths);
        Assert.Equal(MountCacheConfiguration.FromProtectedRemote(original, false).Exact,
            Assert.Single(journal.GetEntries()).ConfigFingerprint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenericRemoteAllowsTuningChangesOnlyWithTheOriginalConfigAndPhysicalScope(bool newPassword)
    {
        var definition = Definition() with { Arguments = ["--vfs-cache-mode=full", "--timeout=12s"] };
        var original = Remote("original");
        original["vendor"] = "other";
        var current = new Dictionary<string, string>(original);
        if (newPassword) current["pass"] = "different";
        var (_, data) = await SeedAsync(definition, original, includeCredentialScope: false, physicalNamespace: "remote",
            includeStorageScope: true);
        await using var coordinator = Coordinator(definition, current, driveOccupied: true);
        Assert.True((await coordinator.ReconcileAsync([definition], (_, _) => { }, CancellationToken.None)).Succeeded);

        var result = await coordinator.StartAsync(definition.Id);

        Assert.Equal(newPassword ? "mount.cache_identity_changed" : "mount.target_in_use", result.Error?.Code);
        Assert.Equal("pending contents", await File.ReadAllTextAsync(data));
        Assert.False(Directory.Exists(RcloneMountCoordinator.GetCacheArchiveDirectory(_paths, definition.Id.Value)));
    }

    [Fact]
    public async Task UnchangedConfigCannotReplayPendingFilesAfterAnEnvironmentOverrideObscuresItsScope()
    {
        var definition = Definition();
        var original = Remote("original");
        original["vendor"] = "other";
        var (_, data) = await SeedAsync(definition, original, includeCredentialScope: false, physicalNamespace: "remote",
            includeStorageScope: true);
        await using var coordinator = Coordinator(definition, original, driveOccupied: true, hasEnvironmentOverrides: true);
        Assert.True((await coordinator.ReconcileAsync([definition], (_, _) => { }, CancellationToken.None)).Succeeded);

        var result = await coordinator.StartAsync(definition.Id);

        Assert.Equal("mount.cache_identity_changed", result.Error?.Code);
        Assert.Equal("pending contents", await File.ReadAllTextAsync(data));
    }

    [Fact]
    public async Task GoneLegacyOrphanCannotReplayUnlocatedPendingFilesUnderTheCurrentRemote()
    {
        var definition = Definition();
        var current = Remote("obscured-current-password");
        var (_, data) = await SeedAsync(definition, current, includeCredentialScope: false, physicalNamespace: "remote");
        var journalFile = Path.Combine(_paths.Root, "mount-upload-recovery.json");
        File.Delete(journalFile);
        using (var journal = new MountRecoveryStore(_paths))
            await journal.RecordOrphanAsync(new OwnedMount(definition.Id.Value, 1, DateTime.UtcNow,
                _paths.RcloneExecutable, "remote:", "R:"), CancellationToken.None);
        await using var coordinator = Coordinator(definition, current, driveOccupied: false);
        Assert.True((await coordinator.ReconcileAsync([definition], (_, _) => { }, CancellationToken.None)).Succeeded);

        var result = await coordinator.StartAsync(definition.Id);

        Assert.Equal("mount.cache_identity_changed", result.Error?.Code);
        Assert.Equal("pending contents", await File.ReadAllTextAsync(data));
        using var reloaded = new MountRecoveryStore(_paths);
        var entry = Assert.Single(reloaded.GetEntries());
        Assert.False(entry.ArgumentsKnown);
        Assert.Null(entry.ConfigFingerprint);
    }

    [Fact]
    public async Task ConfirmedRecoverAndMountTriesCompatiblePasswordRotationBeforeArchiving()
    {
        var definition = Definition();
        var original = Remote("obscured-old-password");
        var (metadata, data) = await SeedAsync(definition, original, includeCredentialScope: true, physicalNamespace: "remote");
        await using var coordinator = Coordinator(definition, Remote("obscured-new-password"), driveOccupied: true);
        Assert.True((await coordinator.ReconcileAsync([definition], (_, _) => { }, CancellationToken.None)).Succeeded);

        var result = await coordinator.RecoverCacheAndMountAsync(definition.Id);

        Assert.Equal("mount.target_in_use", result.Error?.Code);
        Assert.Equal("pending contents", await File.ReadAllTextAsync(data));
        Assert.Contains("\"Dirty\":true", await File.ReadAllTextAsync(metadata), StringComparison.Ordinal);
        Assert.False(Directory.Exists(RcloneMountCoordinator.GetCacheArchiveDirectory(_paths, definition.Id.Value)));
    }

    [Fact]
    public async Task FailedLaunchRetainsTheDirtyCacheAndUpdatedReplayIdentity()
    {
        var definition = Definition() with { Arguments = ["--vfs-cache-mode=full", "--timeout=12s"] };
        var current = Remote("obscured-new-password");
        var expected = MountCacheConfiguration.FromProtectedRemote(current, false);
        var (metadata, data) = await SeedAsync(definition, Remote("obscured-old-password"),
            includeCredentialScope: true, physicalNamespace: "remote");
        await using var coordinator = Coordinator(definition, current, driveOccupied: false);
        Assert.True((await coordinator.ReconcileAsync([definition], (_, _) => { }, CancellationToken.None)).Succeeded);

        // The dummy executable fails only after the launch intent was written.
        var result = await coordinator.StartAsync(definition.Id);

        Assert.Equal("mount.start_failed", result.Error?.Code);
        Assert.Equal("pending contents", await File.ReadAllTextAsync(data));
        using var journal = new MountRecoveryStore(_paths);
        var record = Assert.Single(journal.GetEntries());
        Assert.Equal(expected.Exact, record.ConfigFingerprint);
        Assert.Equal(expected.CredentialScope, record.CredentialScope);
        Assert.Equal("--timeout=12s", record.Arguments[^1]);
        Assert.Equal(Path.GetDirectoryName(metadata), record.MetadataPath);
    }

    private static Dictionary<string, string> Remote(string password) => new(StringComparer.Ordinal)
    {
        ["type"] = "webdav",
        ["vendor"] = "nextcloud",
        ["url"] = "https://files.example.test/remote.php/dav/files/alice/",
        ["user"] = "alice",
        ["pass"] = password,
    };

    private static MountDefinition Definition() => new()
    {
        Id = MountId.New(), DisplayName = "Credential rotation", RemoteName = "remote",
        Target = new MountTarget.Drive('R'), AutoMount = AutoMountPolicy.Never,
        Arguments = ["--vfs-cache-mode=full", "--timeout=10s"],
    };

    private async Task<(string Metadata, string Data)> SeedAsync(MountDefinition definition,
        IReadOnlyDictionary<string, string> remote, bool includeCredentialScope, string physicalNamespace,
        bool includeStorageScope = false)
    {
        _paths.EnsureCreated();
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.RcloneExecutable)!);
        await File.WriteAllTextAsync(_paths.RcloneExecutable, "Never launched by this fixture.");
        await File.WriteAllTextAsync(_paths.ConfigFile, "Isolated configuration supplied by the test.");
        await File.WriteAllTextAsync(_paths.ConfigSecretFile, "Protected configuration marker.");
        var metadata = Path.Combine(_paths.Cache, "vfsMeta", physicalNamespace, "pending.txt");
        var data = Path.Combine(_paths.Cache, "vfs", physicalNamespace, "pending.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        await File.WriteAllTextAsync(metadata, """{"Dirty":true,"Size":16}""");
        await File.WriteAllTextAsync(data, "pending contents");
        var configuration = MountCacheConfiguration.FromProtectedRemote(remote, false);
        var scope = includeStorageScope ? MountStorageScope.Resolve(definition.RemoteName, definition.RemotePath,
            new Dictionary<string, IReadOnlyDictionary<string, string>> { [definition.RemoteName] = remote }) : null;
        using var journal = new MountRecoveryStore(_paths);
        await journal.RecordAsync(definition with { Arguments = ["--vfs-cache-mode=full", "--timeout=10s"] },
            Path.GetDirectoryName(metadata), CancellationToken.None, configuration.Exact,
            includeCredentialScope ? configuration.CredentialScope : null, scope);
        return (metadata, data);
    }

    private RcloneMountCoordinator Coordinator(MountDefinition definition, IReadOnlyDictionary<string, string> remote,
        bool driveOccupied, bool hasEnvironmentOverrides = false, Func<CancellationToken, Task<bool>>? connectionProbe = null) =>
        new(_paths.RcloneExecutable, _paths.ConfigFile, _paths, new TargetInventory(driveOccupied))
        {
            RemoteConfiguration = new ProtectedRemote(definition.RemoteName, remote),
            DirectConnectionProbeAllowed = _ => true,
            CacheEnvironmentHasOverrides = () => hasEnvironmentOverrides,
            ConnectionProbe = (_, token) => connectionProbe?.Invoke(token) ?? Task.FromResult(true),
        };

    public void Dispose()
    {
        if (Directory.Exists(_paths.Root)) Directory.Delete(_paths.Root, recursive: true);
    }

    private sealed class ProtectedRemote(string name, IReadOnlyDictionary<string, string> remote) : IRcloneRemoteConfigurationAccess
    {
        public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> ReadAsync(string executablePath,
            string configPath, string passwordCommand, IReadOnlyCollection<string> remoteNames, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>(
                new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal) { [name] = remote });
    }

    private sealed class TargetInventory(bool driveOccupied) : IMountTargetInventory
    {
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlySet<char>>(driveOccupied ? new HashSet<char> { 'R' } : new HashSet<char>()));
        public Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }
}
