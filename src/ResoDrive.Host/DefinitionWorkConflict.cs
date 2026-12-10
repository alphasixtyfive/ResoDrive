using ResoDrive.Core.Settings;

namespace ResoDrive.Host;

internal sealed class DefinitionWorkConflict
{
    private readonly HashSet<Guid> _changedMountIds;
    private readonly HashSet<Guid> _changedSyncIds;
    private readonly HashSet<Guid> _launchChangedMountIds;

    public DefinitionWorkConflict(
        IReadOnlyList<MountSettings> current,
        IReadOnlyList<MountSettings> incoming)
    {
        var currentById = current.ToDictionary(mount => mount.Id);
        var incomingById = incoming.ToDictionary(mount => mount.Id);
        _changedMountIds = currentById.Keys
            .Union(incomingById.Keys)
            .Where(id =>
                !currentById.TryGetValue(id, out var existing) ||
                !incomingById.TryGetValue(id, out var replacement) ||
                !SameSettings(existing, replacement))
            .ToHashSet();

        SettingsChanged = _changedMountIds.Count != 0 ||
            !current.Select(mount => mount.Id).SequenceEqual(incoming.Select(mount => mount.Id));
        _changedSyncIds = currentById.Values
            .Concat(incomingById.Values)
            .Where(mount => _changedMountIds.Contains(mount.Id))
            .SelectMany(mount => mount.SyncJobs)
            .Select(job => job.Id)
            .ToHashSet();
        _launchChangedMountIds = _changedMountIds
            .Where(id =>
                !currentById.TryGetValue(id, out var existing) ||
                !incomingById.TryGetValue(id, out var replacement) ||
                LaunchChanged(existing, replacement))
            .ToHashSet();
    }

    public bool SettingsChanged { get; }

    public DefinitionWorkAnalysis FindActiveWork(
        IEnumerable<Guid> activeMountIds,
        IEnumerable<Guid> activeSyncIds,
        IEnumerable<HostOperationKey> operationKeys) =>
        new(activeMountIds.Where(_launchChangedMountIds.Contains).ToHashSet(),
            activeSyncIds.Any(_changedSyncIds.Contains) ||
            operationKeys.Any(key => (key.IsSync ? _changedSyncIds : _changedMountIds).Contains(key.Id)));

    // Records compare array references. Compare their contents after comparing the scalar settings.
    private static bool SameSettings(MountSettings current, MountSettings replacement) =>
        (current with { Arguments = replacement.Arguments, SyncJobs = replacement.SyncJobs }) == replacement &&
        current.Arguments.SequenceEqual(replacement.Arguments) &&
        current.SyncJobs.Length == replacement.SyncJobs.Length &&
        current.SyncJobs.Zip(replacement.SyncJobs).All(static pair =>
            (pair.First with { Arguments = pair.Second.Arguments }) == pair.Second &&
            pair.First.Arguments.SequenceEqual(pair.Second.Arguments));

    private static bool LaunchChanged(MountSettings current, MountSettings replacement) =>
        current.DisplayName != replacement.DisplayName ||
        current.RemoteName != replacement.RemoteName ||
        current.ConnectionHost != replacement.ConnectionHost ||
        current.RemotePath != replacement.RemotePath ||
        current.Target != replacement.Target ||
        current.Enabled != replacement.Enabled ||
        !current.Arguments.SequenceEqual(replacement.Arguments);
}

internal sealed record DefinitionWorkAnalysis(
    IReadOnlySet<Guid> ActiveChangedMountIds,
    bool HasBlockingWork);
