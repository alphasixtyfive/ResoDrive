using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ResoDrive.Windows;

internal sealed record VfsStatusObservation(VfsTransferStatus? Status, CacheMetadataException? MetadataError = null,
    string? Issue = null, bool Checking = false, long? CacheScanTimestamp = null);

internal readonly record struct CacheInspectionKey(string MetadataPath, long EngineFiles, long Generation, long? WatcherEpoch);

internal static class VfsStatusReader
{
    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan InspectionReplyWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StandaloneInspectionTimeout = TimeSpan.FromSeconds(12);

    // Never send control credentials through a proxy or follow a redirect.
    internal static HttpClient CreateClient(int processId) =>
        new(RcloneLoopbackTransport.CreateHandler(processId)) { Timeout = ControlTimeout };

    internal static async Task<VfsTransferStatus?> ReadAsync(string address, string user, string password,
        string managedCacheRoot, int processId, CancellationToken cancellationToken)
        => (await ObserveAsync(address, user, password, managedCacheRoot, processId, cancellationToken).ConfigureAwait(false)).Status;

    internal static async Task<VfsStatusObservation> ObserveAsync(string address, string user, string password,
        string managedCacheRoot, int processId, CancellationToken cancellationToken)
    {
        using var client = CreateClient(processId);
        return await ObserveAsync(address, user, password, managedCacheRoot, client, inspection: null,
            generation: 0, watcherEpoch: null, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<VfsStatusObservation> ObserveAsync(string address, string user, string password,
        string managedCacheRoot, HttpClient client, CacheInspection<CacheInspectionKey, DirtyCacheStatus>? inspection,
        long generation, long? watcherEpoch, CancellationToken cancellationToken, string? verifiedMetadataPath = null)
    {
        var uri = ControlEndpoint(address);
        try
        {
            var replies = await ReadTransferRepliesAsync(client, uri, user, password, cancellationToken).ConfigureAwait(false);
            if (replies.Issue is { } initialIssue) return new(null, Issue: initialIssue);
            var scope = DirtyCacheReader.GetStatisticsScope(replies.Statistics!, managedCacheRoot);
            if (verifiedMetadataPath is not null)
            {
                // The previous-process caller holds an independent, watched
                // metadata and data inspection and revalidates it before quit.
                return string.Equals(verifiedMetadataPath, scope.MetadataPath, StringComparison.OrdinalIgnoreCase)
                    ? new(replies.Parse(new(scope.MetadataPath, [])))
                    : new(null, Issue: "The previous drive reports a different cache location from its recovery record.");
            }
            if (scope.MetadataPath is not { } path) return new(replies.Parse(DirtyCacheStatus.Empty));

            DirtyCacheStatus Inspect(CancellationToken token) => DirtyCacheReader.ReadScope(path, scope.EngineFiles,
                managedCacheRoot, token);
            DirtyCacheStatus dirty;
            DateTimeOffset observedAt;
            long timestamp;
            if (inspection is null)
            {
                using var diskTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                diskTimeout.CancelAfter(StandaloneInspectionTimeout);
                dirty = await Task.Run(() => Inspect(diskTimeout.Token), diskTimeout.Token).ConfigureAwait(false);
                observedAt = DateTimeOffset.UtcNow;
                timestamp = Stopwatch.GetTimestamp();
            }
            else
            {
                var scan = inspection.GetOrStart(new(path, scope.EngineFiles, generation, watcherEpoch), Inspect);
                if (scan is null) return replies.Checking(path);
                try
                {
                    var completed = await scan.WaitAsync(InspectionReplyWait, cancellationToken).ConfigureAwait(false);
                    dirty = completed.Value;
                    observedAt = completed.ObservedAt;
                    timestamp = completed.Timestamp;
                }
                catch (TimeoutException) { return replies.Checking(path); }
                finally { inspection.ReleaseFailure(scan); }
            }
            // The metadata task time is independent of RC. Read a current engine
            // sample after the scan, and never apply a result to a different scope.
            replies = await ReadTransferRepliesAsync(client, uri, user, password, cancellationToken).ConfigureAwait(false);
            if (replies.Issue is { } finalIssue) return new(null, Issue: finalIssue);
            var currentScope = DirtyCacheReader.GetStatisticsScope(replies.Statistics!, managedCacheRoot);
            return scope == currentScope && CacheInspectionResult<DirtyCacheStatus>.IsTimestampFresh(timestamp)
                ? new(replies.Parse(dirty) with { ObservedAt = observedAt }, CacheScanTimestamp: timestamp)
                : replies.Checking(currentScope.MetadataPath);
        }
        catch (CacheMetadataException exception) { return new(null, exception); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new(null, Issue: "The rclone cache status check timed out."); }
        catch (HttpRequestException exception)
        { return new(null, Issue: ControlConnectionIssue(exception)); }
        catch (JsonException)
        { return new(null, Issue: "The rclone cache status response was invalid or incomplete."); }
        catch (UnauthorizedAccessException)
        { return new(null, Issue: "Windows denied access while checking the rclone cache."); }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or
            ArgumentException or NotSupportedException)
        {
            return new(null, Issue: "The rclone cache status could not be read.");
        }
    }

    private sealed record TransferReplies(string? Statistics, string? Queue, string? Core, string? Issue = null)
    {
        internal VfsTransferStatus Parse(DirtyCacheStatus dirty) => VfsTransferStatus.ParseComplete(Statistics!, Queue, Core, dirty);
        internal VfsStatusObservation Checking(string? metadataPath)
        {
            var status = Parse(new(metadataPath, []));
            return new(status with { VerificationIncomplete = true }, Checking: !status.VerificationIncomplete);
        }
    }

    private static async Task<TransferReplies> ReadTransferRepliesAsync(HttpClient client, Uri uri, string user, string password,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ControlTimeout);
        var statisticsTask = ReadControlReplyAsync(client, uri, "vfs/stats", user, password, timeout.Token);
        var queueTask = ReadControlReplyAsync(client, uri, "vfs/queue", user, password, timeout.Token);
        var coreTask = ReadControlReplyAsync(client, uri, "core/stats", user, password, timeout.Token);
        await Task.WhenAll(statisticsTask, queueTask, coreTask).ConfigureAwait(false);
        if (statisticsTask.Result.Body is not { } statistics)
            return new(null, null, null, "rclone could not supply cache statistics. " + statisticsTask.Result.Issue);
        var queue = queueTask.Result.Body;
        if (queue is null && !queueTask.Result.Oversized)
            return new(statistics, null, null, "rclone could not supply the upload queue. " + queueTask.Result.Issue);
        var core = coreTask.Result.Body;
        if (core is null && !coreTask.Result.Oversized)
            return new(statistics, queue, null, "rclone could not supply transfer statistics. " + coreTask.Result.Issue);
        return new(statistics, queue, core);
    }

    internal static async Task<string?> VerifyControlProcessAsync(PersistedMountControl control, CancellationToken cancellationToken)
    {
        var reply = await SendRecoveryCommandAsync(control, "core/pid", cancellationToken).ConfigureAwait(false);
        // A recovering rclone can briefly refuse or lose a connection. Retry
        // only this read-only probe, with the same overall recovery budget.
        if (reply.MayBeTemporary)
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            reply = await SendRecoveryCommandAsync(control, "core/pid", cancellationToken).ConfigureAwait(false);
        }
        if (reply.Issue is not null) return "The rclone process ID request failed. " + reply.Issue;
        try
        {
            using var document = JsonDocument.Parse(reply.Body!);
            var result = document.RootElement;
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("pid", out var pid) ||
                pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out var value) || value <= 0)
                return "The rclone control response did not include a valid process ID.";
            return value == control.ProcessId ? null : "The rclone control endpoint reported a different process ID.";
        }
        catch (JsonException) { return "The rclone process ID response was invalid JSON."; }
    }

    internal static async Task<bool> RequestQuitAsync(string address, string user, string password, int processId,
        CancellationToken cancellationToken) => (await SendRecoveryCommandAsync(
            ControlEndpoint(address), "core/quit", user, password, processId, cancellationToken).ConfigureAwait(false)).Issue is null;

    internal static async Task<(string? Issue, bool MayHaveReachedProcess)> RequestRecoveryQuitAsync(
        PersistedMountControl control, CancellationToken cancellationToken)
    {
        var reply = await SendRecoveryCommandAsync(control, "core/quit", cancellationToken).ConfigureAwait(false);
        return (reply.Issue, reply.MayHaveReachedProcess);
    }

    private readonly record struct ControlReply(string? Body, string? Issue, bool MayBeTemporary = false,
        bool MayHaveReachedProcess = false, bool Oversized = false);

    private static Task<ControlReply> SendRecoveryCommandAsync(PersistedMountControl control, string method,
        CancellationToken cancellationToken) => TryControlEndpoint(control.Address, out var endpoint)
        ? SendRecoveryCommandAsync(endpoint, method, control.User, control.Password, control.ProcessId, cancellationToken)
        : Task.FromResult(new ControlReply(null, "The saved rclone control address is invalid."));

    private static async Task<ControlReply> SendRecoveryCommandAsync(Uri endpoint, string method, string user, string password,
        int processId, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var client = CreateClient(processId);
            return await ReadControlReplyAsync(client, endpoint, method, user, password, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(null, "The rclone control request timed out.", MayBeTemporary: true, MayHaveReachedProcess: true);
        }
        catch (HttpRequestException exception)
        {
            if (exception.InnerException is RcloneControlIdentityException identity)
                return new(null, identity.Message);
            var socketError = (exception.InnerException as SocketException)?.SocketErrorCode;
            return new(null, ControlConnectionIssue(exception),
                MayBeTemporary: exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded,
                MayHaveReachedProcess: socketError is not (SocketError.ConnectionRefused or SocketError.HostUnreachable or
                    SocketError.NetworkUnreachable or SocketError.AddressNotAvailable));
        }
        catch (IOException)
        {
            return new(null, "The rclone control connection ended before the response was read.", MayBeTemporary: true, MayHaveReachedProcess: true);
        }
    }

    private static string ControlConnectionIssue(HttpRequestException exception) =>
        exception.InnerException is RcloneControlIdentityException identity ? identity.Message :
            $"The rclone control connection failed ({(exception.InnerException as SocketException)?.SocketErrorCode.ToString() ?? exception.HttpRequestError.ToString()}).";

    private static Uri ControlEndpoint(string address) => TryControlEndpoint(address, out var endpoint)
        ? endpoint : throw new ArgumentException("The control endpoint must be IPv4 loopback.", nameof(address));

    internal static bool TryControlEndpoint(string address, [NotNullWhen(true)] out Uri? endpoint) =>
        Uri.TryCreate($"http://{address}/", UriKind.Absolute, out endpoint) &&
        endpoint.IsLoopback && endpoint.Host == "127.0.0.1" && endpoint.UserInfo.Length == 0 &&
        endpoint.AbsolutePath == "/" && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;

    private static async Task<ControlReply> ReadControlReplyAsync(HttpClient client, Uri endpoint, string method, string user,
        string password, CancellationToken token)
    {
        using var request = ControlRequest(endpoint, method, user, password);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            var reason = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "The rclone control endpoint rejected the saved credentials."
                : "The rclone control endpoint rejected the request.";
            return new(null, string.Create(CultureInfo.InvariantCulture, $"{reason} HTTP {code}."),
                MayBeTemporary: code is 408 or 429 or 502 or 503 or 504);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var body = await ReadResponseAsync(stream, token).ConfigureAwait(false);
        return new(body, body is null ? "The rclone control response exceeded the size limit." : null,
            MayHaveReachedProcess: true, Oversized: body is null);
    }

    private static HttpRequestMessage ControlRequest(Uri endpoint, string method, string user, string password) =>
        new(HttpMethod.Post, new Uri(endpoint, method))
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"))) },
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };

    internal static async Task<string?> ReadResponseAsync(Stream stream, CancellationToken token,
        ArrayPool<byte>? buffers = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        buffers ??= ArrayPool<byte>.Shared;
        // Most control responses are small. Rent larger buffers only when their
        // contents require it; clearing three maximum-size rentals on each health
        // poll otherwise touches megabytes even for a few hundred bytes of JSON.
        const int limit = 1024 * 1024 + 1;
        var buffer = buffers.Rent(8 * 1024);
        try
        {
            var count = 0;
            while (count < limit)
            {
                token.ThrowIfCancellationRequested();
                var capacity = Math.Min(buffer.Length, limit);
                if (count == capacity)
                {
                    var larger = buffers.Rent(Math.Min(capacity * 2, limit));
                    buffer.AsSpan(0, count).CopyTo(larger);
                    buffers.Return(buffer, clearArray: true);
                    buffer = larger;
                    capacity = Math.Min(buffer.Length, limit);
                }
                var read = await stream.ReadAsync(buffer.AsMemory(count, capacity - count), token).ConfigureAwait(false);
                if (read == 0) return Encoding.UTF8.GetString(buffer, 0, count);
                count += read;
            }
            // One byte beyond the maximum proves this response is too large.
            return null;
        }
        finally { buffers.Return(buffer, clearArray: true); }
    }
}
