using ResoDrive.Core.Contracts;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Results;

namespace ResoDrive.Windows.Tests;

public sealed class MountStorageScopeTests
{
    [Fact]
    public void ResolvesAliasChainToTheTerminalCacheScope()
    {
        var remotes = MountStorageScope.ParsePlainConfig("""
            [base]
            type = webdav
            url = https://example.test/team/
            vendor = nextcloud
            user = account
            pass = fixture
            [alias]
            type = alias
            remote = base:docs
            [nested]
            type = alias
            remote = alias:/reports
            """);

        var parent = MountStorageScope.Resolve("base", "docs", remotes);
        var child = MountStorageScope.Resolve("nested", "2026", remotes);

        Assert.NotNull(parent);
        Assert.NotNull(child);
        Assert.Equal("base/docs/reports/2026", child.CachePath);
        Assert.True(parent.Overlaps(child));
        Assert.True(child.Overlaps(parent));
        Assert.False(child.Overlaps(MountStorageScope.Resolve("alias", "invoices", remotes)));
    }

    [Theory]
    [InlineData("https://EXAMPLE.test:443/team/reports/", "account", "year", true)]
    [InlineData("https://example.test/team%20files/", "account", "reports", true)]
    [InlineData("https://example.test/team/reports2/", "account", "year", false)]
    [InlineData("https://example.test:8443/team/reports/", "account", "year", false)]
    [InlineData("https://example.test/team/reports/", "different-account", "year", false)]
    [InlineData("https://other.test/team/reports/", "account", "year", false)]
    public void IndependentWebDavRemotesRequireTheSameAuthorityAndAccountWithOverlappingPaths(
        string candidateUrl, string candidateUser, string candidatePath, bool overlaps)
    {
        var root = candidateUrl.Contains("%20", StringComparison.Ordinal) ? "team%20files" : "team";
        var remotes = MountStorageScope.ParsePlainConfig($"""
            [base]
            type = webdav
            url = https://example.test/{root}/
            vendor = nextcloud
            user = account
            pass = old
            [second]
            type = webdav
            url = {candidateUrl}
            vendor = nextcloud
            user = {candidateUser}
            pass = new
            """);

        var first = MountStorageScope.Resolve("base", "reports", remotes);
        Assert.NotNull(first);
        Assert.Equal(overlaps, first.Overlaps(MountStorageScope.Resolve("second", candidatePath, remotes)));
    }

    [Fact]
    public void CustomWebDavAuthenticationDoesNotClaimAnAccountMatch()
    {
        var remotes = MountStorageScope.ParsePlainConfig("""
            [token]
            type = webdav
            url = https://example.test/team/
            bearer_token = fixture
            [anonymous]
            type = webdav
            url = https://example.test/team/
            [alias]
            type = alias
            remote = token:docs
            """);

        var token = MountStorageScope.Resolve("token", "docs", remotes);
        Assert.NotNull(token);
        Assert.Null(token.Account);
        Assert.False(token.Overlaps(MountStorageScope.Resolve("anonymous", "docs", remotes)));
        Assert.True(token.Overlaps(MountStorageScope.Resolve("alias", "nested", remotes)));
    }

    [Theory]
    [InlineData("/project/archive", "22", "user", true)]
    [InlineData("project/archive", "22", "user", false)]
    [InlineData("/project/archive", "2222", "user", false)]
    [InlineData("/project/archive", "22", "different-user", false)]
    public void SftpRespectsAbsoluteAndHomeRelativeRoots(string path, string port, string user, bool overlaps)
    {
        var remotes = MountStorageScope.ParsePlainConfig($"""
            [base]
            type = sftp
            host = storage.example.test
            user = user
            [second]
            type = sftp
            host = STORAGE.example.test
            user = {user}
            port = {port}
            """);

        var first = MountStorageScope.Resolve("base", "/project", remotes);
        Assert.NotNull(first);
        Assert.Equal(overlaps, first.Overlaps(MountStorageScope.Resolve("second", path, remotes)));
    }

    [Fact]
    public void RejectsCyclesAndDoesNotResolveInlineOrLocalTargets()
    {
        var remotes = MountStorageScope.ParsePlainConfig("""
            [first]
            type = alias
            remote = second:one
            [second]
            type = alias
            remote = first:two
            [inline]
            type = alias
            remote = :webdav,url=https://example.test/:folder
            [local]
            type = alias
            remote = C:/folder
            """);

        Assert.Throws<IOException>(() => MountStorageScope.Resolve("first", "", remotes));
        Assert.Null(MountStorageScope.Resolve("inline", "", remotes));
        Assert.Null(MountStorageScope.Resolve("local", "", remotes));
    }

    [Fact]
    public async Task RecoveryJournalKeepsTheOriginalStorageScopeWhenMetadataArrives()
    {
        var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), $"rdrive-scope-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(paths.Root);
        try
        {
            var definition = new MountDefinition
            {
                Id = new MountId(Guid.NewGuid()), DisplayName = "Reports", RemoteName = "alias",
                RemotePath = "2026", Target = new MountTarget.Drive('P')
            };
            var scope = MountStorageScope.Resolve("alias", "2026", MountStorageScope.ParsePlainConfig("""
                [base]
                type = webdav
                url = https://example.test/team/private-token/
                user = private-user
                pass = private-password
                [alias]
                type = alias
                remote = base:reports
                """));
            Assert.NotNull(scope);
            using (var journal = new MountRecoveryStore(paths))
            {
                await journal.RecordAsync(definition, null, default, "fingerprint", storageScope: scope);
                await journal.RecordAsync(definition, Path.Combine(paths.Cache, "vfsMeta", "base", "reports", "2026"), default);
            }
            using var recovered = new MountRecoveryStore(paths);
            Assert.Equal(scope, recovered.Find(definition.Id)?.StorageScope);
            var json = await File.ReadAllTextAsync(Path.Combine(paths.Root, "mount-upload-recovery.json"));
            Assert.DoesNotContain("private-", json, StringComparison.Ordinal);
        }
        finally { Directory.Delete(paths.Root, recursive: true); }
    }

    [Fact]
    public async Task AnotherAliasCannotReplayAStoppedDrivesPendingCache()
    {
        const string config = """
            [base]
            type = webdav
            url = http://127.0.0.1:1/dav/
            [original]
            type = alias
            remote = base:reports
            [different]
            type = alias
            remote = base:reports/child
            """;
        var paths = new ApplicationPaths(Directory.CreateTempSubdirectory("rdrive-alias-pending-").FullName);
        var original = new MountDefinition
        {
            Id = MountId.New(), DisplayName = "Original", RemoteName = "original", Target = new MountTarget.Drive('R')
        };
        var other = original with { Id = MountId.New(), DisplayName = "Other", RemoteName = "different", Target = new MountTarget.Drive('S') };
        try
        {
            paths.EnsureCreated();
            await File.WriteAllTextAsync(paths.ConfigFile, config);
            var metadata = Path.Combine(paths.Cache, "vfsMeta", "base", "reports", "child");
            Directory.CreateDirectory(metadata);
            await File.WriteAllTextAsync(Path.Combine(metadata, "pending.txt"), "{\"Dirty\":true,\"Size\":4}");
            using (var journal = new MountRecoveryStore(paths))
                await journal.RecordAsync(original, Path.GetDirectoryName(metadata), default, "fingerprint",
                    storageScope: MountStorageScope.Resolve("original", "", MountStorageScope.ParsePlainConfig(config)));

            await using var coordinator = new RcloneMountCoordinator(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                paths.ConfigFile, paths, new EmptyInventory()) { CacheEnvironmentHasOverrides = () => false };
            Assert.True((await coordinator.ReconcileAsync([other])).Succeeded);
            var result = await coordinator.StartAsync(other.Id);

            Assert.Equal("mount.cache_recovery_pending", result.Error?.Code);
            Assert.True(File.Exists(Path.Combine(metadata, "pending.txt")));
            using var reread = new MountRecoveryStore(paths);
            Assert.NotNull(reread.Find(original.Id));
            Assert.Null(reread.Find(other.Id));
        }
        finally { Directory.Delete(paths.Root, recursive: true); }
    }

    private sealed class EmptyInventory : IMountTargetInventory
    {
        public Task<OperationResult<IReadOnlySet<char>>> GetOccupiedDriveLettersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success<IReadOnlySet<char>>(new HashSet<char>()));

        public Task<OperationResult<bool>> IsMountedAsync(MountTarget target, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Success(false));
    }
}
