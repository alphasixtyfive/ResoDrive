namespace ResoDrive.Windows;

internal static class RcloneCacheScope
{
    internal static (string Metadata, string Data) GetPaths(string metadataPath, string cacheRoot)
    {
        var metadata = DirtyCacheReader.ValidatePath(metadataPath, cacheRoot);
        var relative = Path.GetRelativePath(Path.Combine(cacheRoot, "vfsMeta"), metadata);
        var data = Path.Combine(cacheRoot, "vfs", relative);
        ManagedDataPath.ValidateAncestors(metadata);
        ManagedDataPath.ValidateAncestors(data);
        return (metadata, data);
    }

    internal static bool HasUnverifiedFiles(string data, string? metadata, CancellationToken token,
        HashSet<string>? independentlyOwnedDirectories = null)
    {
        token.ThrowIfCancellationRequested();
        ManagedDataPath.ValidateAncestors(data);
        if (ManagedDataPath.Attributes(data) is null) return false;
        var directories = new Stack<(string Data, string? Metadata)>();
        directories.Push((data, metadata));
        while (directories.TryPop(out var scope))
        {
            token.ThrowIfCancellationRequested();
            ManagedDataPath.ValidateAncestors(scope.Data);
            using var entries = ManagedDataPath.Entries(scope.Data).GetEnumerator();
            if (!entries.MoveNext()) continue;
            // File attributes are available from directory enumeration. Build only
            // this directory's set when data exists, avoiding a second disk lookup
            // for each normally matching data file.
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (scope.Metadata is not null) ManagedDataPath.ValidateAncestors(scope.Metadata);
            if (scope.Metadata is { } counterpart && ManagedDataPath.Attributes(counterpart) is { } attributes &&
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
            {
                foreach (var (path, flags) in ManagedDataPath.Entries(counterpart))
                {
                    token.ThrowIfCancellationRequested();
                    if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0) names.Add(Path.GetFileName(path));
                }
            }
            do
            {
                token.ThrowIfCancellationRequested();
                var (entry, flags) = entries.Current;
                if ((flags & FileAttributes.ReparsePoint) != 0) throw new IOException("Cache data contains a linked path.");
                var name = Path.GetFileName(entry);
                var metadataEntry = scope.Metadata is null ? null : Path.Combine(scope.Metadata, name);
                if ((flags & FileAttributes.Directory) != 0)
                {
                    if (independentlyOwnedDirectories?.Contains(entry) != true) directories.Push((entry, metadataEntry));
                }
                else if (!names.Contains(name) && (metadataEntry is null || ManagedDataPath.Attributes(metadataEntry) is not { } matching ||
                    (matching & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)) return true;
            } while (entries.MoveNext());
        }
        return false;
    }
}
