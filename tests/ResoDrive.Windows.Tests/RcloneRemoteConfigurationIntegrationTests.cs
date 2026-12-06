using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace ResoDrive.Windows.Tests;

/// <summary>Optional local RC interoperability test. Every configuration and credential is disposable.</summary>
public sealed class RcloneRemoteConfigurationIntegrationTests
{
    [RcloneFixtureFact]
    public async Task RealRclone_ReadsOnlySelectedRemotesAndPreservesEncryptedConfig()
    {
        var executable = Environment.GetEnvironmentVariable("RDRIVE_TEST_RCLONE")!;
        var root = Path.Combine(Path.GetTempPath(), $"rdrive-rclone-interop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var config = Path.Combine(root, "rclone.conf");
        var passwordScript = Path.Combine(root, "fixture-password.cmd");
        try
        {
            await File.WriteAllTextAsync(passwordScript, "@echo off\r\necho disposable-encryption-password\r\n", Encoding.ASCII);
            var passwordCommand = $"\"{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe")}\" /d /q /c \"{passwordScript}\"";
            await File.WriteAllTextAsync(config, """
                [cloud]
                type = webdav
                url = https://example.test/nextcloud/remote.php/dav/files/user/
                vendor = nextcloud
                user = test-user
                pass = YWFhYWFhYWFhYWFhYWFhYXMaGgIlEQ
                pacer_min_sleep = 100ms

                [managed]
                type = webdav
                url = https://example.test/nextcloud/remote.php/dav/files/user/
                vendor = nextcloud
                user = test-user
                pass = YWFhYWFhYWFhYWFhYWFhYXMaGgIlEQ

                [alias]
                type = alias
                remote = managed:docs

                [other]
                type = sftp
                host = example.test
                user = unchanged-user
                pass = YmJiYmJiYmJiYmJiYmJiYp3gcEWbAw
                port = 2222
                """);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase) ||
                key == "_RCLONE_CONFIG_KEY_FILE").ToArray()) start.Environment.Remove(key);
            foreach (var argument in new[] { "--config", config, "--password-command", passwordCommand, "config", "encryption", "set" })
                start.ArgumentList.Add(argument);
            using (var process = Process.Start(start)!)
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync();
                    }
                }
                await Task.WhenAll(output, error);
                Assert.Equal(0, process.ExitCode);
            }
            var originalHash = SHA256.HashData(await File.ReadAllBytesAsync(config));
            var access = new RcloneRemoteConfigurationAccess();
            // Mount preflight pins the encrypted file against replacement while
            // the isolated rclone process reads its selected remotes.
            using var configurationLease = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.Read);
            var before = await access.ReadAsync(executable, config, passwordCommand, ["cloud", "managed", "other", "missing"], default);
            Assert.Equal(3, before.Count);
            Assert.Equal("potato", RcloneObscuredSecret.Reveal(before["cloud"]["pass"]));
            Assert.Equal("nextcloud", before["cloud"]["vendor"]);
            Assert.Equal("unchanged-user", before["other"]["user"]);
            Assert.Equal("2222", before["other"]["port"]);
            Assert.Equal("potato", RcloneObscuredSecret.Reveal(before["other"]["pass"]));
            var originalIdentity = MountCacheConfiguration.FromProtectedRemote(before["managed"], false);
            var rotated = before["managed"].ToDictionary();
            rotated["pass"] = before["other"]["pass"];
            var rotatedIdentity = MountCacheConfiguration.FromProtectedRemote(rotated, false);
            Assert.NotNull(originalIdentity.CredentialScope);
            Assert.NotEqual(originalIdentity.Exact, rotatedIdentity.Exact);
            Assert.Equal(originalIdentity.CredentialScope, rotatedIdentity.CredentialScope);
            var chain = await access.ReadMountAsync(executable, config, passwordCommand, "alias", default);
            Assert.Equal(["alias", "managed"], chain.Keys);
            var scope = MountStorageScope.Resolve("alias", "reports", chain);
            Assert.NotNull(scope);
            Assert.Equal("managed/docs/reports", scope.CachePath);
            var rotatedChain = chain.ToDictionary();
            rotatedChain["managed"] = rotated;
            Assert.NotEqual(MountCacheConfiguration.FingerprintAlias(chain), MountCacheConfiguration.FingerprintAlias(rotatedChain));
            Assert.Equal(originalHash, SHA256.HashData(await File.ReadAllBytesAsync(config)));
            Assert.StartsWith("# Encrypted rclone configuration File", await File.ReadAllTextAsync(config), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [RcloneFixtureFact]
    public async Task RealRclone_MetadataIncludesTheSelectedServerAndPortWithoutChangingConfig()
    {
        var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), $"rdrive-metadata-{Guid.NewGuid():N}"));
        paths.EnsureCreated();
        try
        {
            await File.WriteAllTextAsync(paths.ConfigFile, """
                [cloud]
                type = webdav
                url = https://example.test:8443/remote.php/dav/files/test-user
                user = test-user
                [other]
                type = sftp
                host = files.example.test
                port = 2222
                """);
            var original = await File.ReadAllBytesAsync(paths.ConfigFile);
            var executable = Environment.GetEnvironmentVariable("RDRIVE_TEST_RCLONE")!;
            var selected = await RcloneConnectionMetadataService.ReadAsync(executable, paths, remoteName: "cloud");
            Assert.True(selected.Succeeded);
            var connection = Assert.Single(selected.Value!);
            Assert.Equal("cloud", connection.Key);
            Assert.Equal("example.test", connection.Value.Host);
            Assert.Equal("https://example.test:8443", connection.Value.Address);
            var all = await RcloneConnectionMetadataService.ReadAsync(executable, paths);
            Assert.True(all.Succeeded);
            Assert.Equal("sftp://files.example.test:2222", all.Value!["other"].Address);
            Assert.Equal(original, await File.ReadAllBytesAsync(paths.ConfigFile));
        }
        finally
        {
            Directory.Delete(paths.Root, recursive: true);
        }
    }

    private sealed class RcloneFixtureFactAttribute : FactAttribute
    {
        public RcloneFixtureFactAttribute()
        {
            if (!File.Exists(Environment.GetEnvironmentVariable("RDRIVE_TEST_RCLONE")))
                Skip = "Set RDRIVE_TEST_RCLONE to a trusted rclone executable to run the disposable config-only RC test.";
        }
    }
}
