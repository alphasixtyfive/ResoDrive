using System.Buffers;
using System.IO.Enumeration;
using System.Text.Json;
using ResoDrive.Core.Domain;

namespace ResoDrive.Windows;

internal sealed class CacheMetadataException(string metadataRoot, string metadataFile, JsonException innerException)
    : JsonException("Cache metadata could not be read. Back up the cached file before attempting recovery.", innerException)
{
    internal string MetadataRoot { get; } = metadataRoot;
    internal string MetadataFile { get; } = metadataFile;
}

internal sealed record DirtyCacheStatus(string? MetadataPath, IReadOnlyList<MountUploadFile> Files)
{
    internal static DirtyCacheStatus Empty { get; } = new(null, []);
    internal bool SawMetadata { get; init; }
}

internal static class DirtyCacheReader
{
    private const int MaximumMetadataBytes = 1024 * 1024;
    private static readonly EnumerationOptions CacheEnumeration = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        BufferSize = 64 * 1024,
    };

    internal static (string? MetadataPath, long EngineFiles) GetStatisticsScope(string statistics, string cacheRoot)
    {
        using var document = JsonDocument.Parse(statistics);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("opt", out var options))
            throw new JsonException("Missing cache mode.");
        if (VfsTransferStatus.Count(options, "CacheMode") == 0)
            return (null, 0);
        if (!document.RootElement.TryGetProperty("diskCache", out var cache) || cache.ValueKind != JsonValueKind.Object ||
            !cache.TryGetProperty("pathMeta", out var metadata) || metadata.ValueKind != JsonValueKind.String)
            throw new JsonException("Missing cache metadata location.");
        return (ValidatePath(metadata.GetString()!, cacheRoot), VfsTransferStatus.Count(cache, "files"));
    }

    internal static DirtyCacheStatus ReadScope(string path, long engineFiles, string cacheRoot, CancellationToken token)
    {
        if (ManagedDataPath.Attributes(path) is null)
        {
            if (engineFiles != 0)
                throw new IOException("Cache metadata is unavailable.");
            return new(path, []);
        }
        return Read(path, cacheRoot, token);
    }

    internal static IEnumerable<(string Path, FileAttributes Attributes)> Entries(string directory) =>
        new FileSystemEnumerable<(string, FileAttributes)>(directory,
            (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Attributes), CacheEnumeration);

    internal static DirtyCacheStatus Read(string metadataPath, string cacheRoot, CancellationToken token,
        Action<CacheMetadataException>? reportMalformed = null, bool stopAtFirstDirty = false)
    {
        var root = ValidatePath(metadataPath, cacheRoot);
        var directories = new Stack<string>();
        directories.Push(root);
        var files = new List<MountUploadFile>();
        var sawMetadata = false;
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            RejectReparsePoints(directory, cacheRoot);
            foreach (var (entry, attributes) in Entries(directory))
            {
                token.ThrowIfCancellationRequested();
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cache metadata contains a linked path.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    directories.Push(entry);
                    continue;
                }
                try
                {
                    sawMetadata = true;
                    if (ReadFile(root, entry, token) is not { } dirty) continue;
                    files.Add(dirty);
                    if (stopAtFirstDirty) return new(root, files) { SawMetadata = true };
                }
                catch (JsonException exception)
                {
                    var issue = new CacheMetadataException(root, entry, exception);
                    if (reportMalformed is null) throw issue;
                    reportMalformed(issue);
                }
            }
        }
        return new(root, files) { SawMetadata = sawMetadata };
    }

    private static MountUploadFile? ReadFile(string root, string entry, CancellationToken token)
    {
        using var stream = File.OpenHandle(entry, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = RandomAccess.GetLength(stream);
        if (length > MaximumMetadataBytes) throw new IOException("A cache metadata file is too large to inspect.");
        var bufferLength = (int)length + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferLength);
        try
        {
            var count = 0;
            do
            {
                token.ThrowIfCancellationRequested();
                var read = RandomAccess.Read(stream, buffer.AsSpan(count, bufferLength - count), count);
                if (read == 0) break;
                count += read;
            } while (count < length);
            if (count != length) throw new IOException("Cache metadata changed during inspection.");
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("Dirty", out var dirty) || dirty.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("Incomplete cache metadata.");
            return dirty.GetBoolean() ? new MountUploadFile
            {
                RelativePath = VfsTransferStatus.ValidateRelativeName(Path.GetRelativePath(root, entry).Replace('\\', '/')),
                State = MountUploadState.WaitingForClose,
                TotalBytes = VfsTransferStatus.Count(document.RootElement, "Size"),
            } : null;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static string ValidatePath(string metadataPath, string cacheRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataPath);
        var normalized = metadataPath.StartsWith("\\\\?\\", StringComparison.Ordinal) ? metadataPath[4..] : metadataPath;
        if (!Path.IsPathFullyQualified(normalized) || normalized.StartsWith("\\\\", StringComparison.Ordinal))
            throw new IOException("Cache metadata must be a managed local path.");
        normalized = Path.GetFullPath(normalized);
        var allowed = Path.GetFullPath(Path.Combine(cacheRoot, "vfsMeta")) + Path.DirectorySeparatorChar;
        if (!normalized.StartsWith(allowed, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cache metadata is outside the managed cache.");
        RejectReparsePoints(normalized, cacheRoot);
        return normalized;
    }

    private static void RejectReparsePoints(string path, string cacheRoot)
    {
        var boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot));
        for (var current = path; current.Length >= boundary.Length; current = Path.GetDirectoryName(current) ?? string.Empty)
        {
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cache metadata contains a linked path.");
            if (current.Equals(boundary, StringComparison.OrdinalIgnoreCase))
                break;
        }
    }
}
