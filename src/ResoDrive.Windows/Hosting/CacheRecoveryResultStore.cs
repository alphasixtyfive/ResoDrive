using System.Text.Json;
using ResoDrive.Core.Domain;

namespace ResoDrive.Windows;

/// <summary>Stores the latest completed recovery per drive alongside the managed cache.</summary>
public sealed class CacheRecoveryResultStore(ApplicationPaths paths)
{
    private readonly AccountDataGuard _accountData = new(paths);
    private string Root => Path.Combine(paths.Cache, "recovery-results");
    private string ResultPath(MountId id) => Path.Combine(Root, $"{id.Value:N}.json");

    public HostCacheRecovery? Find(MountId id, Guid recoveryId)
    {
        try
        {
            // Check the path before opening a persisted record or returning any
            // backup directory to the UI.
            var path = ResultPath(id);
            if (ManagedDataPath.Attributes(path) is not { } flags ||
                (flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
            ManagedDataPath.ValidateAncestors(Root);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 64 * 1024 ||
                JsonSerializer.Deserialize<HostCacheRecovery>(stream) is not { Completed: true } result ||
                result.Id != recoveryId || string.IsNullOrWhiteSpace(result.Message)) return null;
            if (result.SavedDirectory is not { } saved) return result;
            var archive = RcloneMountCoordinator.GetCacheArchiveDirectory(paths, id.Value);
            var parent = Path.GetDirectoryName(saved);
            if (!string.Equals(archive, parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(saved), "N", out _) || !Directory.Exists(saved))
                return result with { SavedDirectory = null };
            ManagedDataPath.ValidateAncestors(saved);
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return null; }
    }

    public async Task SaveAsync(MountId id, HostCacheRecovery result, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        using var lease = await _accountData.AcquireAsync(deadline.Token).ConfigureAwait(false);
        ManagedDataPath.ValidateAncestors(Root);
        Directory.CreateDirectory(Root);
        await CacheRecoveryManifest.WriteAsync(ResultPath(id), result, deadline.Token).ConfigureAwait(false);
    }
}
