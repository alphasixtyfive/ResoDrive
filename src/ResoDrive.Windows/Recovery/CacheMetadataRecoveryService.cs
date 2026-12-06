using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ResoDrive.Windows;

public sealed class CacheMetadataRecoveryService(ApplicationPaths paths, AccountDataGuard? accountData = null)
{
    private readonly AccountDataGuard _accountData = accountData ?? new(paths);

    public async Task<CacheRecoveryResult> RecoverAsync(Guid mountId, IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            var token = deadline.Token;
            if (_accountData.IsBlocked) return new(false, null, "Account cleanup is in progress. Recovery is unavailable.");
            using var ownership = new MountOwnershipStore(paths);
            var owned = (await ownership.LoadAsync(token).ConfigureAwait(false)).SingleOrDefault(item => item.MountId == mountId);
            if (owned is null) return new(false, null, "Reconnect the original drive before recovering its cache.");
            if (!MountOwnershipStore.IsSameExecutablePath(owned.ExecutablePath, paths.RcloneExecutable))
                return new(false, null, "The configured rclone executable differs from the executable in the ownership record.");
            using var process = MountOwnershipStore.TryOpenVerified(owned, out var identityIssue);
            if (process is null) return new(false, null, identityIssue!);
            var (control, controlIssue) = await new MountControlStore(paths).ReadAsync(owned, token).ConfigureAwait(false);
            if (control is null) return new(false, null, controlIssue!);
            var observation = await VfsStatusReader.ObserveAsync(control.Address, control.User, control.Password,
                paths.Cache, owned.ProcessId, token).ConfigureAwait(false);
            if (observation.MetadataError is not { } issue)
                return new(false, null, observation.Status is null
                    ? "Upload status is unavailable. Check the connection and retry; the cache was left unchanged."
                    : "No damaged metadata was found. ResoDrive will refresh the upload status automatically.");

            var result = await RecoverEntryAsync(issue, owned.Target,
                (relative, destination, cancellation) => DownloadAsync(control, owned.Source, relative, destination, cancellation),
                () => !ProcessTermination.HasExitedOrUnavailable(process), progress, token).ConfigureAwait(false);
            if (result.Failure is { } failure)
                new ProcessDiagnosticLog(paths.UiLogFile, accountData: _accountData).Exception("cache.recovery_failed", failure);
            return deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                ? result with { Message = "Recovery took too long. Any backup files already created were kept; no cache files were deleted. Check the connection and try again." }
                : result;
        }
        catch (OperationCanceledException)
        {
            return new(false, null, "Recovery was cancelled before the cache could be checked. Your cache was left unchanged.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or System.Security.Cryptography.CryptographicException)
        {
            return new(false, null, "The drive could not be checked safely. Reconnect its original configuration and try again; your cache was left unchanged.");
        }
    }

    internal async Task<CacheRecoveryResult> RecoverEntryAsync(CacheMetadataException issue, string target,
        Func<string, string, CancellationToken, Task> download, Func<bool> processVerified,
        IProgress<string>? progress, CancellationToken token)
    {
        // Keep wipe and recovery writes ordered, including the comparison
        // download that rclone creates on behalf of this process.
        using var lease = await _accountData.AcquireAsync(token).ConfigureAwait(false);
        return await CacheEntryRecovery.RecoverAsync(issue, paths.Cache, target, paths.RecoveryBackups,
            download, () => !_accountData.IsBlocked && processVerified(),
            readMounted: null, progress, token).ConfigureAwait(false);
    }

    private static async Task DownloadAsync(PersistedMountControl control, string source, string relative,
        string destination, CancellationToken token)
    {
        using var handler = RcloneLoopbackTransport.CreateHandler(control.ProcessId);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"http://{control.Address}/operations/copyfile"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{control.User}:{control.Password}")));
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            srcFs = source, srcRemote = relative,
            dstFs = Path.GetDirectoryName(destination), dstRemote = Path.GetFileName(destination)
        }), Encoding.UTF8, "application/json");
        // Read from the remote directly, never through the mounted drive's cache.
        // Only the independent recovery folder is a destination; no upload runs.
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
