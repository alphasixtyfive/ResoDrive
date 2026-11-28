using System.Security.Cryptography;
using System.Text.Json;

namespace ResoDrive.Windows;

public sealed record CacheRecoveryResult(bool Recovered, string? BackupDirectory, string Message)
{
    internal Exception? Failure { get; init; }
}

// Recovery never edits metadata, deletes cache files, or marks uploads as clean.
// Only rclone may rewrite its cache, through an ordinary read of a verified copy.
internal static class CacheEntryRecovery
{
    private static readonly JsonSerializerOptions ManifestOptions = new() { WriteIndented = true };
    internal static async Task<CacheRecoveryResult> RecoverAsync(CacheMetadataException issue, string cacheRoot,
        string mountedRoot, string backupRoot, Func<string, string, CancellationToken, Task> download,
        Func<bool> canRecover, Func<string, CancellationToken, Task>? readMounted,
        IProgress<string>? progress, CancellationToken token)
    {
        string? backup = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var metadataRoot = DirtyCacheReader.ValidatePath(issue.MetadataRoot, cacheRoot);
            var metadata = DirtyCacheReader.ValidatePath(issue.MetadataFile, cacheRoot);
            var relative = VfsTransferStatus.ValidateRelativeName(Path.GetRelativePath(metadataRoot, metadata));
            var cacheRelative = Path.GetRelativePath(Path.Combine(cacheRoot, "vfsMeta"), metadata);
            var cachedFile = Path.Combine(cacheRoot, "vfs", cacheRelative);
            ValidateOrdinaryPath(metadata, cacheRoot);
            ValidateOrdinaryPath(cachedFile, cacheRoot);
            var recoveryRoot = Path.GetFullPath(backupRoot);
            if (Overlaps(recoveryRoot, cacheRoot)) throw new IOException("Choose a recovery folder outside the cache.");
            ValidateOrdinaryPath(recoveryRoot);
            if (!canRecover()) throw new IOException("The drive changed or account cleanup is in progress. Reconnect the original drive before recovery.");

            backup = Path.Combine(recoveryRoot, $"entry-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(backup);
            progress?.Report("Backing up the cached file and metadata…");
            var metadataCopy = Path.Combine(backup, "metadata.original.bin");
            var dataCopy = Path.Combine(backup, "cached-file.original.bin");
            string metadataHash;
            string dataHash;
            // Deny writers/deletion while taking the pair, then release the handles
            // before contacting the server or allowing rclone to read the mount.
            await using (var meta = OpenStable(metadata))
            await using (var data = OpenStable(cachedFile))
            {
                metadataHash = await BackupAsync(meta, metadataCopy, token).ConfigureAwait(false);
                dataHash = await BackupAsync(data, dataCopy, token).ConfigureAwait(false);
            }
            await File.WriteAllTextAsync(Path.Combine(backup, "manifest.json"), JsonSerializer.Serialize(new
            {
                RelativePath = relative, MetadataSha256 = metadataHash, CachedFileSha256 = dataHash,
                CreatedUtc = DateTimeOffset.UtcNow,
                Instructions = "Keep these originals. Recovery does not upload, delete, or overwrite your files."
            }, ManifestOptions), token).ConfigureAwait(false);

            progress?.Report("Comparing the cached file with the server…");
            var serverCopy = Path.Combine(backup, "server-file.bin");
            await download(relative, serverCopy, token).ConfigureAwait(false);
            if (await HashAsync(serverCopy, token).ConfigureAwait(false) != dataHash)
                return new(false, backup, "The cached file differs from the server. Both copies were saved for review; the cache was left unchanged.");

            ValidateOrdinaryPath(metadata, cacheRoot);
            ValidateOrdinaryPath(cachedFile, cacheRoot);
            if (await HashAsync(metadata, token).ConfigureAwait(false) != metadataHash ||
                await HashAsync(cachedFile, token).ConfigureAwait(false) != dataHash)
                return new(false, backup, "The cache changed during the check. Close applications using this drive and try again. Your backup was kept.");
            token.ThrowIfCancellationRequested();
            if (!canRecover()) return new(false, backup, "The drive changed or account cleanup started. Your backup was kept; recovery was stopped.");

            progress?.Report("Asking rclone to recheck the matching file…");
            var mountedFile = Path.Combine(Path.GetFullPath(mountedRoot), relative.Replace('/', Path.DirectorySeparatorChar));
            // The optional reader is the test boundary for an actual rclone mount.
            // Production always opens the mounted file read-only and consumes it fully.
            if (readMounted is not null) await readMounted(mountedFile, token).ConfigureAwait(false);
            var mountedHash = await HashAsync(mountedFile, token).ConfigureAwait(false);
            if (mountedHash != dataHash)
                return new(false, backup, "The drive changed while rclone rechecked it. Your originals and server copy remain in the backup; review them before continuing.");

            if (!await WaitForMetadataAsync(metadata, new FileInfo(dataCopy).Length, token).ConfigureAwait(false))
                return new(false, backup, "The file was backed up, but its cache still needs attention. Keep the backup for manual recovery.");
            return new(true, backup, "Rclone refreshed this entry's metadata. ResoDrive will check the drive's uploads again. Your originals and server copy were kept.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(false, backup, "Recovery was cancelled. Any backup files already created were kept; no cache files were deleted.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or System.Net.Http.HttpRequestException)
        {
            return new(false, backup, "Recovery could not finish. Close open files and check the connection and available disk space, then try again. Any backup files already created were kept; no cache files were deleted.") { Failure = exception };
        }
    }

    private static FileStream OpenStable(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<bool> WaitForMetadataAsync(string metadata, long expectedSize, CancellationToken token)
    {
        // Rclone may defer its final cache close/write for the default five-second
        // write-back interval. Wait for valid metadata; elapsed time never proves clean.
        var deadline = Environment.TickCount64 + 6_000;
        do
        {
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(metadata, token).ConfigureAwait(false));
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("Dirty", out var dirty))
                {
                    if (dirty.ValueKind == JsonValueKind.True) return false;
                    if (dirty.ValueKind == JsonValueKind.False && VfsTransferStatus.Count(document.RootElement, "Size") == expectedSize)
                        return true;
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(100, token).ConfigureAwait(false);
        } while (true);
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = OpenStable(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    private static async Task<string> BackupAsync(FileStream source, string destination, CancellationToken token)
    {
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                         64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await source.CopyToAsync(output, token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        source.Position = 0;
        var expected = Convert.ToHexString(await SHA256.HashDataAsync(source, token).ConfigureAwait(false));
        if (await HashAsync(destination, token).ConfigureAwait(false) != expected)
            throw new IOException("The recovery backup could not be verified.");
        return expected;
    }

    internal static void ValidateOrdinaryPath(string path, string? boundary = null)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Recovery cannot follow linked cache or backup paths.");
            if (boundary is not null && current.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(boundary)), StringComparison.OrdinalIgnoreCase)) break;
        }
    }

    private static bool Overlaps(string first, string second) =>
        Within(first, second) || Within(second, first);

    internal static bool Within(string path, string parent) =>
        path.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)), StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
