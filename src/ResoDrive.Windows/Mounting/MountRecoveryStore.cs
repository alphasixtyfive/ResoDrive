using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Validation;

namespace ResoDrive.Windows;

internal sealed record MountRecoveryEntry(Guid MountId, string Source, string[] Arguments, string DisplayName, string? MetadataPath,
    string? ConfigFingerprint = null, bool ArgumentsKnown = true, string? CredentialScope = null, MountStorageScope? StorageScope = null);

/// <summary>A launch intent remains until a verified clean disconnect. A crash
/// before the next health poll therefore cannot erase recovery information.</summary>
internal sealed class MountRecoveryStore : IDisposable
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HashSet<string> ReplayTuningOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--bwlimit", "--timeout", "--contimeout", "--retries", "--low-level-retries", "--retries-sleep"
    };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, MountRecoveryEntry> _entries;
    private bool _recoveredFromBackup;
    public MountRecoveryStore(ApplicationPaths paths)
    {
        _path = Path.Combine(paths.Root, "mount-upload-recovery.json");
        _entries = Load(_path, out _recoveredFromBackup).ToDictionary(x => x.MountId);
    }
    public IReadOnlyList<MountRecoveryEntry> GetEntries()
    {
        lock (_entries) return _entries.Values.ToArray();
    }
    public MountRecoveryEntry? Find(MountId id)
    {
        lock (_entries) return _entries.GetValueOrDefault(id.Value);
    }
    public async Task RecordAsync(MountDefinition definition, string? metadataPath, CancellationToken token,
        string? configFingerprint = null, string? credentialScope = null, MountStorageScope? storageScope = null)
    {
        var previousEntry = Find(definition.Id);
        if (previousEntry is not null && Matches(previousEntry, definition))
        {
            if (configFingerprint is null)
            {
                configFingerprint = previousEntry.ConfigFingerprint;
                credentialScope = previousEntry.CredentialScope;
                storageScope = previousEntry.StorageScope;
            }
            metadataPath ??= previousEntry.MetadataPath;
            if (previousEntry.MetadataPath == metadataPath && previousEntry.DisplayName == definition.DisplayName &&
                previousEntry.ConfigFingerprint == configFingerprint && previousEntry.CredentialScope == credentialScope &&
                previousEntry.StorageScope == storageScope)
                return;
        }
        var entry = new MountRecoveryEntry(definition.Id.Value, Source(definition), definition.Arguments.ToArray(),
            definition.DisplayName, metadataPath, configFingerprint, CredentialScope: credentialScope, StorageScope: storageScope);
        await UpdateAsync(entry, definition.Id.Value, token).ConfigureAwait(false);
    }
    public Task RemoveAsync(MountId id, CancellationToken token) => UpdateAsync(null, id.Value, token);
    public Task RecordOrphanAsync(OwnedMount owned, CancellationToken token) =>
        Find(new MountId(owned.MountId)) is not null ? Task.CompletedTask :
            UpdateAsync(new(owned.MountId, owned.Source, [], "Recovered drive", null, ArgumentsKnown: false), owned.MountId, token);
    public static bool Matches(MountRecoveryEntry entry, MountDefinition definition) =>
        entry.Source == Source(definition) && (!entry.ArgumentsKnown || entry.Arguments.SequenceEqual(definition.Arguments, StringComparer.Ordinal));

    internal static bool MatchesRecordedConfiguration(MountRecoveryEntry entry, MountDefinition definition, MountCacheConfiguration current) =>
        entry.ArgumentsKnown && entry.ConfigFingerprint is not null &&
        Matches(entry, definition) && entry.ConfigFingerprint == current.Exact &&
        (entry.CredentialScope is null || entry.CredentialScope == current.CredentialScope) &&
        (entry.StorageScope is null || entry.StorageScope == current.StorageScope);

    // Keep Matches strict for an already-running process. This predicate only
    // selects an offline recovery candidate, whose current remote still needs proof.
    internal static bool MayReplay(MountRecoveryEntry entry, MountDefinition definition) =>
        Matches(entry, definition) || (entry.ArgumentsKnown && entry.MetadataPath is not null &&
            (entry.CredentialScope is not null || entry.StorageScope is not null) && entry.Source == Source(definition) &&
            RcloneArgumentPolicy.ValidateMount(entry.Arguments).IsValid &&
            WithoutReplayTuning(entry.Arguments).SequenceEqual(WithoutReplayTuning(definition.Arguments), StringComparer.Ordinal));

    internal static bool CanReplayWithChanges(MountRecoveryEntry entry, MountDefinition definition, MountCacheConfiguration current) =>
        entry.ArgumentsKnown && entry.MetadataPath is not null && entry.ConfigFingerprint is not null &&
        (current.CredentialScope is not null && entry.CredentialScope == current.CredentialScope ||
            current.StorageScope is not null && entry.StorageScope == current.StorageScope && entry.ConfigFingerprint == current.Exact) &&
        MayReplay(entry, definition);

    private static IEnumerable<string> WithoutReplayTuning(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            var separator = argument.IndexOf('=');
            var name = separator < 0 ? argument : argument[..separator];
            if (!ReplayTuningOptions.Contains(name))
            {
                yield return argument;
                continue;
            }
            if (separator < 0 && i + 1 < arguments.Count && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal))
                i++;
        }
    }

    private static string Source(MountDefinition definition) => RemotePathUtility.FormatSource(definition.RemoteName, definition.RemotePath);
    private async Task UpdateAsync(MountRecoveryEntry? entry, Guid id, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Dictionary<Guid, MountRecoveryEntry> updated;
            lock (_entries) updated = new(_entries);
            if (entry is null) updated.Remove(id); else updated[id] = entry;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, updated.Values.ToArray(), Options, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(true);
            }
            // A corrupt primary must never replace the backup that recovered us.
            await RcloneFileAccess.CommitJournalAsync(() =>
            {
                if (File.Exists(_path)) File.Replace(temporary, _path, _recoveredFromBackup ? null : _path + ".bak", true);
                else File.Move(temporary, _path);
            }, token).ConfigureAwait(false);
            _recoveredFromBackup = false;
            lock (_entries)
            {
                _entries.Clear();
                foreach (var item in updated) _entries.Add(item.Key, item.Value);
            }
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { _gate.Release(); }
        }
    }
    private static MountRecoveryEntry[] Load(string path, out bool recoveredFromBackup)
    {
        recoveredFromBackup = false;
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 1024 * 1024) throw new IOException("Upload recovery records exceed the inspection limit.");
                var entries = JsonSerializer.Deserialize<MountRecoveryEntry[]>(stream, Options) ?? throw new JsonException();
                if (entries.Any(x => x is null || x.MountId == Guid.Empty || string.IsNullOrWhiteSpace(x.Source) ||
                    x.Arguments is null || x.DisplayName is null || x.StorageScope is { IsValid: false }) ||
                    entries.Select(x => x.MountId).Distinct().Count() != entries.Length)
                    throw new JsonException("Invalid upload recovery records.");
                recoveredFromBackup = candidate != path;
                return entries;
            }
            catch (Exception exception) when (!RcloneFileAccess.IsLocked(exception) &&
                exception is JsonException or IOException or UnauthorizedAccessException) { }
        }
        if (File.Exists(path) || File.Exists(path + ".bak"))
            throw new IOException("Upload recovery records are unreadable. Preserve the cache and repair the recovery records before continuing.");
        return [];
    }
    public void Dispose() => _gate.Dispose();
}

internal sealed record PersistedMountControl(int ProcessId, DateTime StartTimeUtc, string Address, string User, string Password);

internal sealed class MountControlStore(ApplicationPaths paths)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private string FilePath(Guid id) => Path.Combine(paths.Root, "mount-controls", id.ToString("N") + ".dpapi");
    public async Task SaveAsync(OwnedMount mount, string address, string user, string password, CancellationToken token)
    {
        var path = FilePath(mount.MountId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var value = new PersistedMountControl(mount.ProcessId, mount.StartTimeUtc, address, user, password);
            await new DpapiSecretStore(paths).SaveProtectedFileAsync(JsonSerializer.Serialize(value, Options), temporary, token).ConfigureAwait(false);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public async Task<(PersistedMountControl? Control, string? Issue)> ReadAsync(OwnedMount mount, CancellationToken token)
    {
        try
        {
            var path = FilePath(mount.MountId);
            token.ThrowIfCancellationRequested();
            // File.Exists suppresses access errors, which would incorrectly
            // report missing credentials when Windows denied the read.
            _ = File.GetAttributes(path);
            var json = await new DpapiSecretStore(paths).LoadProtectedFileAsync(path, token).ConfigureAwait(false);
            var value = JsonSerializer.Deserialize<PersistedMountControl>(json, Options);
            if (value is null || string.IsNullOrWhiteSpace(value.User) || string.IsNullOrWhiteSpace(value.Password))
                return (null, "The saved rclone control record is incomplete.");
            if (value.ProcessId != mount.ProcessId || value.StartTimeUtc != mount.StartTimeUtc)
                return (null, "The saved rclone control record belongs to a different process.");
            if (!VfsStatusReader.TryControlEndpoint(value.Address, out _))
                return (null, "The saved rclone control address is invalid.");
            return (value, null);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        { return (null, "There is no saved rclone control record for this drive."); }
        catch (UnauthorizedAccessException)
        { return (null, "Windows denied access to the saved rclone control record."); }
        catch (Win32Exception exception)
        { return (null, MountOwnershipStore.WindowsFailure("decrypt the saved rclone control record", exception.NativeErrorCode)); }
        catch (CryptographicException)
        { return (null, "The saved rclone control record could not be decrypted or contains invalid protected data."); }
        catch (Exception exception) when (exception is JsonException or FormatException)
        { return (null, "The saved rclone control record is malformed."); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        { return (null, "The saved rclone control record could not be read."); }
    }
    public void Remove(Guid id)
    {
        try { File.Delete(FilePath(id)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
