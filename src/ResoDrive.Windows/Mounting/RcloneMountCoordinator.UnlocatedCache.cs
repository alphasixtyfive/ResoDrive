using System.Text.Json;
using ResoDrive.Core.Domain;

namespace ResoDrive.Windows;

public sealed partial class RcloneMountCoordinator
{
    // The caller holds the operation gate, launch gate, and account write lease.
    // Recovery only retires this drive's record. Other sessions keep their files
    // and durable recovery records even when their known scopes contain uploads.
    private async Task<bool> TryRetireUnlocatedCacheAsync(MountDefinition definition, MountRecoveryEntry entry,
        MountCacheConfiguration expected, CancellationToken inspection)
    {
        if (entry.MetadataPath is not null || _sessions.ContainsKey(definition.Id) ||
            HasUnverifiedMountConflict(definition, expected.StorageScope)) return false;

        var separator = entry.Source.IndexOf(':');
        if (separator <= 0) return false;
        var historical = definition with { RemoteName = entry.Source[..separator], RemotePath = entry.Source[(separator + 1)..] };
        if (HasUnverifiedMountConflict(historical, entry.StorageScope)) return false;

        try
        {
            var currentConfiguration = await ReadMountConfigurationAsync(definition, inspection).ConfigureAwait(false);
            if (currentConfiguration.Exact != expected.Exact || currentConfiguration.StorageScope != expected.StorageScope) return false;
            var owned = await _ownership.LoadAsync(inspection).ConfigureAwait(false);
            var live = owned.Where(item => !MountOwnershipStore.IsDefinitelyGone(item)).ToArray();
            // The launcher cannot start a new process while we inspect. A process
            // that is still being adopted or has no verified owner is uncertain.
            if (_sessions.Values.Any(session => !ProcessTermination.HasExitedOrUnavailable(session.Process) &&
                    !live.Any(item => item.MountId == session.Definition.Id.Value))) return false;

            var metadataScopes = new HashSet<string>(StringComparer.Ordinal);
            var dataScopes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var owner in live)
            {
                inspection.ThrowIfCancellationRequested();
                if (owner.MountId == definition.Id.Value || MountTargetMayOverlap(owner.Target, Target(definition.Target)) ||
                    CacheSourceMayOverlap(owner.Source, definition) || CacheSourceMayOverlap(owner.Source, historical) ||
                    OwnedStorageMayOverlap(new MountId(owner.MountId), owner.Source, expected.StorageScope) ||
                    OwnedStorageMayOverlap(new MountId(owner.MountId), owner.Source, entry.StorageScope) ||
                    !_sessions.TryGetValue(new MountId(owner.MountId), out var session) || session.Stopping ||
                    ProcessTermination.HasExitedOrUnavailable(session.Process) || Owned(session) != owner ||
                    session.Control is null || session.LastTransfers is not { } observed) return false;
                if (!observed.UsesDiskCache) continue;

                var recorded = _recovery.Find(session.Definition.Id);
                if (recorded is null || observed.MetadataPath is not { } path || recorded.MetadataPath != path ||
                    !MountRecoveryStore.Matches(recorded, session.Definition)) return false;

                // rclone reported the physical cache path on the original session.
                // Keep its durable record and never traverse or change its tree.
                var scope = GetArchiveSourcePaths(recorded, path);
                metadataScopes.Add(scope.Metadata);
                dataScopes.Add(scope.Data);
            }

            if (metadataScopes.Count > 0)
            {
                // For a direct WebDAV remote, rclone uses the remote name as the
                // first segment of its VFS cache path. Limit inference to names
                // whose Windows spelling is unambiguous. Check the whole namespace
                // so every possible subdirectory of this drive is proven empty.
                if (!_connectionEndpoints.TryGetValue(definition.Id, out var endpoint) || !endpoint.IsDirectWebDav ||
                    !IsPlainCacheNamespace(definition.RemoteName)) return false;
                var targetNamespace = GetRecordedRecoveryCachePaths(
                    Path.Combine(_paths.Cache, "vfsMeta", definition.RemoteName), _paths.Cache).Metadata;
                if (metadataScopes.Any(scope => CachePathsMayOverlap(scope, targetNamespace))) return false;
            }

            if (HasUnverifiedCacheFiles(Path.Combine(_paths.Cache, "vfsMeta"), null, inspection, metadataScopes) ||
                HasUnverifiedCacheFiles(Path.Combine(_paths.Cache, "vfs"), null, inspection, dataScopes)) return false;

            // Keep the older record for support without manufacturing file
            // backups or allowing its configuration to affect another drive.
            var retired = Path.Combine(_paths.Cache, "retired-records");
            ManagedDataPath.ValidateAncestors(retired);
            Directory.CreateDirectory(retired);
            var record = Path.Combine(retired, $"{entry.MountId:N}-{Guid.NewGuid():N}.json");
            await using (var stream = new FileStream(record, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, entry, cancellationToken: inspection).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            await _recovery.RemoveAsync(definition.Id, inspection).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (Expected(exception)) { return false; }
    }

    private static bool IsPlainCacheNamespace(string name)
    {
        if (name.Length == 0 || name.Trim() != name || name.EndsWith('.') ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not (' ' or '-' or '_' or '.')))
            return false;
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is not ("AUX" or "CON" or "NUL" or "PRN") &&
            !(stem.Length == 4 && char.IsAsciiDigit(stem[3]) && stem[..3] is "COM" or "LPT");
    }
}
