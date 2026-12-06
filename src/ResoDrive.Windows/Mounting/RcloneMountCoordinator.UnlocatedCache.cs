using ResoDrive.Core.Domain;

namespace ResoDrive.Windows;

public sealed partial class RcloneMountCoordinator
{
    // The filesystem walk holds this drive's operation gate only. Active
    // ownership and the watched cache are rechecked before committing.
    private async Task<UnlocatedCacheProof?> InspectUnlocatedCacheAsync(MountDefinition definition, MountRecoveryEntry entry,
        MountCacheConfiguration expected, CancellationToken inspection)
    {
        if (entry.MetadataPath is not null || _sessions.ContainsKey(definition.Id) ||
            HasUnverifiedMountConflict(definition, expected.StorageScope)) return Reject("The current drive or its cache may still be in use.");

        var separator = entry.Source.IndexOf(':');
        if (separator <= 0) return Reject("The previous drive source is incomplete.");
        var historical = definition with { RemoteName = entry.Source[..separator], RemotePath = entry.Source[(separator + 1)..] };
        if (HasUnverifiedMountConflict(historical, entry.StorageScope)) return Reject("The previous drive or its cache may still be in use.");

        try
        {
            var owned = await _ownership.LoadAsync(inspection).ConfigureAwait(false);
            var live = owned.Where(item => !MountOwnershipStore.IsDefinitelyGone(item)).ToArray();
            // A process that is still being adopted or has no verified owner
            // is uncertain. Commit also checks for newly launched processes.
            if (_sessions.Values.Any(session => !ProcessTermination.HasExitedOrUnavailable(session.Process) &&
                    !live.Any(item => item.MountId == session.Definition.Id.Value))) return Reject("A live drive has no matching ownership record.");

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
                    session.Control is null || session.LastTransfers is not { } observed)
                    return Reject("A live drive's cache could not be verified as separate.");
                if (!observed.UsesDiskCache) continue;

                var recorded = _recovery.Find(session.Definition.Id);
                if (recorded is null || observed.MetadataPath is not { } path || recorded.MetadataPath != path ||
                    !MountRecoveryStore.Matches(recorded, session.Definition))
                    return Reject("A live drive does not have a matching cache location.");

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
                    !IsPlainCacheNamespace(definition.RemoteName)) return Reject("The current drive's cache namespace is ambiguous.");
                var targetNamespace = RcloneCacheScope.GetPaths(
                    Path.Combine(_paths.Cache, "vfsMeta", definition.RemoteName), _paths.Cache).Metadata;
                if (metadataScopes.Any(scope => CachePathsMayOverlap(scope, targetNamespace)))
                    return Reject("The current drive shares a cache namespace with a live drive.");
            }

            var ownedScopes = metadataScopes.Concat(dataScopes).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var isCurrent = _recordedCacheInspection.WatchRecoveryScope(entry, ownedScopes);
                if (isCurrent is null) return Reject("Windows could not watch the cache during inspection.");
                if (RcloneCacheScope.HasUnverifiedFiles(Path.Combine(_paths.Cache, "vfsMeta"), null, inspection, metadataScopes) ||
                    RcloneCacheScope.HasUnverifiedFiles(Path.Combine(_paths.Cache, "vfs"), null, inspection, dataScopes))
                    return Reject("The cache contains files that could not be assigned to a verified drive.");
                if (isCurrent()) return new(entry, historical, live, isCurrent);
            }
            return Reject("The cache changed during inspection.");
        }
        catch (Exception exception) when (Expected(exception))
        {
            _diagnostics.Exception("cache.unlocated_inspection_failed", exception);
            return null;
        }

        UnlocatedCacheProof? Reject(string reason)
        {
            _diagnostics.Information("cache.unlocated_inspection_blocked", reason);
            return null;
        }
    }

    // The caller holds the account write lease and launch gate at commit.
    private async Task<bool> RetireUnlocatedCacheAsync(UnlocatedCacheProof proof, CancellationToken token)
    {
        var owned = await _ownership.LoadAsync(token).ConfigureAwait(false);
        var live = owned.Where(item => !MountOwnershipStore.IsDefinitelyGone(item));
        if (!proof.LiveOwners.ToHashSet().SetEquals(live) ||
            HasUnverifiedMountConflict(proof.Historical, proof.Entry.StorageScope) ||
            _recovery.Find(proof.Historical.Id) != proof.Entry || !proof.IsCurrent()) return false;

        // Retain the latest retired record for each drive for support.
        var retired = Path.Combine(_paths.Cache, "retired-records");
        ManagedDataPath.ValidateAncestors(retired);
        Directory.CreateDirectory(retired);
        await CacheRecoveryManifest.WriteAsync(Path.Combine(retired, $"{proof.Entry.MountId:N}.json"), proof.Entry, token)
            .ConfigureAwait(false);
        await _recovery.RemoveAsync(proof.Historical.Id, token).ConfigureAwait(false);
        _recordedCacheInspection.Forget(proof.Historical.Id);
        return true;
    }

    private sealed record UnlocatedCacheProof(MountRecoveryEntry Entry, MountDefinition Historical,
        OwnedMount[] LiveOwners, Func<bool> IsCurrent);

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
