using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ResoDrive.Windows.Tests;

/// <summary>Real VFS/RC interoperability using only a disposable local directory; no WinFsp or remote account.</summary>
[Collection(MountRecoveryInspectionGroup.Name)]
public sealed class VfsControlIntegrationTests
{
    [RcloneTheory]
    [InlineData("off", false)]
    [InlineData("full", false)]
    [InlineData("full", true)]
    public async Task RealEngineReportsIdleAndAcceptsAuthenticatedQuit(string cacheMode, bool recoverMetadata)
    {
        var root = Path.Combine(Path.GetTempPath(), "resodrive-vfs-interop", Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(cache);
        var config = Path.Combine(root, "rclone.conf");
        await File.WriteAllTextAsync(config, "");
        await File.WriteAllTextAsync(Path.Combine(data, "sentinel.txt"), "disposable local data");
        var password = Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("RDRIVE_TEST_RCLONE")!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase) ||
                     key == "_RCLONE_CONFIG_KEY_FILE").ToArray()) start.Environment.Remove(key);
        start.Environment["RCLONE_RC_USER"] = "fixture";
        start.Environment["RCLONE_RC_PASS"] = password;
        foreach (var argument in new[] { "serve", "webdav", data, "--addr", "127.0.0.1:0",
                     "--rc", "--rc-addr", "127.0.0.1:0", "--config", config,
                     "--cache-dir", cache, "--vfs-cache-mode", cacheMode, "--log-level", "INFO" })
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        Task? output = null;
        Task? error = null;
        var started = false;
        try
        {
            started = process.Start();
            Assert.True(started);
            var address = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var webDavAddress = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            output = process.StandardOutput.ReadToEndAsync();
            error = ProcessRunner.ReadBoundedLinesAsync(process.StandardError, line =>
            {
                var match = Regex.Match(line, @"http://(127\.0\.0\.1:\d+)/");
                if (!match.Success) return;
                if (line.Contains("Serving remote control on", StringComparison.Ordinal)) address.TrySetResult(match.Groups[1].Value);
                if (line.Contains("WebDav Server started", StringComparison.OrdinalIgnoreCase)) webDavAddress.TrySetResult(match.Groups[1].Value);
            }, CancellationToken.None);
            var endpoint = await address.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            VfsTransferStatus? status;
            do
            {
                status = await VfsStatusReader.ReadAsync(endpoint, "fixture", password, cache, process.Id, deadline.Token);
                if (status is null) await Task.Delay(100, deadline.Token);
            } while (status is null);

            Assert.False(status.NeedsAttention);
            Assert.Equal(cacheMode != "off", status.UsesDiskCache);
            var control = new PersistedMountControl(process.Id, process.StartTime.ToUniversalTime(), endpoint, "fixture", password);
            Assert.Null(await VfsStatusReader.VerifyControlProcessAsync(control, deadline.Token));
            var rejected = await VfsStatusReader.VerifyControlProcessAsync(control with { Password = "wrong-password" }, deadline.Token);
            Assert.Contains("HTTP 401", rejected, StringComparison.Ordinal);
            Assert.Contains("different process ID",
                await VfsStatusReader.VerifyControlProcessAsync(control with { ProcessId = process.Id + 1 }, deadline.Token), StringComparison.Ordinal);
            if (cacheMode == "full" && !recoverMetadata)
            {
                using var handler = new System.Net.Http.SocketsHttpHandler { UseProxy = false };
                using var client = new System.Net.Http.HttpClient(handler);
                var webDav = await webDavAddress.Task.WaitAsync(deadline.Token);
                const string filename = "pending upload.txt";
                const string contents = "real rclone queued writeback";
                using var payload = new System.Net.Http.StringContent(contents);
                using var response = await client.PutAsync($"http://{webDav}/{Uri.EscapeDataString(filename)}", payload, deadline.Token);
                response.EnsureSuccessStatusCode();

                var queued = await VfsStatusReader.ReadAsync(endpoint, "fixture", password, cache, process.Id, deadline.Token);
                Assert.NotNull(queued);
                Assert.True(queued.NeedsAttention);
                Assert.Contains(queued.Files, file => file.RelativePath == filename);
                do
                {
                    await Task.Delay(100, deadline.Token);
                    status = await VfsStatusReader.ReadAsync(endpoint, "fixture", password, cache, process.Id, deadline.Token);
                } while (status is null || status.NeedsAttention);
                Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(data, filename), deadline.Token));
            }
            if (recoverMetadata)
            {
                using var handler = new System.Net.Http.SocketsHttpHandler { UseProxy = false };
                using var client = new System.Net.Http.HttpClient(handler);
                var webDav = await webDavAddress.Task.WaitAsync(deadline.Token);
                var fileUri = new Uri($"http://{webDav}/sentinel.txt");
                Assert.Equal("disposable local data", await client.GetStringAsync(fileUri, deadline.Token));
                var metadata = Path.Combine(status.MetadataPath!, "sentinel.txt");
                var cached = Path.Combine(cache, "vfs", Path.GetRelativePath(Path.Combine(cache, "vfsMeta"), metadata));
                // Wait for the initial HTTP read's deferred cache handle to close
                // before creating a stable corrupt-entry fixture.
                while (true)
                {
                    try { using var stable = new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.Read); break; }
                    catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
                    { await Task.Delay(50, deadline.Token); }
                }
                await File.AppendAllTextAsync(metadata, ",\n\"Dirty\":false\n}", deadline.Token);
                var observation = await VfsStatusReader.ObserveAsync(endpoint, "fixture", password, cache, process.Id, deadline.Token);
                Assert.Null(observation.Status);
                Assert.NotNull(observation.MetadataError);
                var result = await CacheEntryRecovery.RecoverAsync(observation.MetadataError, cache, data, Path.Combine(root, "recovery"),
                    (relative, destination, _) => { File.Copy(Path.Combine(data, relative), destination); return Task.CompletedTask; },
                    () => !process.HasExited,
                    async (_, token) => Assert.Equal("disposable local data", await client.GetStringAsync(fileUri, token)),
                    null, deadline.Token);
                Assert.True(result.Recovered, result.Failure?.ToString() ?? result.Message);
                var repaired = await VfsStatusReader.ObserveAsync(endpoint, "fixture", password, cache, process.Id, deadline.Token);
                Assert.Null(repaired.MetadataError);
                Assert.NotNull(repaired.Status);
                Assert.False(repaired.Status.NeedsAttention);
                Assert.Contains("\"Dirty\":false", await File.ReadAllTextAsync(Path.Combine(result.BackupDirectory!, "metadata.original.bin")), StringComparison.Ordinal);

                // A surviving data file can contain local edits even when its metadata is gone.
                var repairedMetadata = await File.ReadAllBytesAsync(metadata, deadline.Token);
                File.Delete(metadata);
                var unpaired = await VfsStatusReader.ReadAsync(endpoint, "fixture", password, cache, process.Id, deadline.Token);
                Assert.NotNull(unpaired);
                Assert.True(unpaired.HasUnpairedCacheData);
                Assert.True(unpaired.NeedsAttention, "The live upload check must protect cached data without metadata.");
                Assert.Null(unpaired.BytesRemaining);
                await using (var stream = new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                    Assert.Equal("disposable local data", await reader.ReadToEndAsync(deadline.Token));
                await File.WriteAllBytesAsync(metadata, repairedMetadata, deadline.Token);
                var paired = await VfsStatusReader.ReadAsync(endpoint, "fixture", password, cache, process.Id, deadline.Token);
                Assert.NotNull(paired);
                Assert.False(paired.NeedsAttention);
            }
            Assert.False(await VfsStatusReader.RequestQuitAsync(endpoint, "fixture", "wrong-password", process.Id, deadline.Token));
            Assert.False(process.HasExited);
            Assert.True(await VfsStatusReader.RequestQuitAsync(endpoint, "fixture", password, process.Id, deadline.Token));
            await process.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("disposable local data", await File.ReadAllTextAsync(Path.Combine(data, "sentinel.txt")));
        }
        finally
        {
            if (started && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (output is not null && error is not null) await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RcloneTheoryAttribute : TheoryAttribute
    {
        public RcloneTheoryAttribute()
        {
            if (!File.Exists(Environment.GetEnvironmentVariable("RDRIVE_TEST_RCLONE")))
                Skip = "Set RDRIVE_TEST_RCLONE to a trusted rclone executable for disposable local VFS/RC checks.";
        }
    }
}
