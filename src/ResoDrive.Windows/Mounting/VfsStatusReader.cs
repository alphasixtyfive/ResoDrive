using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ResoDrive.Windows;

internal sealed record VfsStatusObservation(VfsTransferStatus? Status, CacheMetadataException? MetadataError = null, string? Issue = null);

internal static class VfsStatusReader
{
    // Never send control credentials through a proxy or follow a redirect.
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(3) };

    internal static async Task<VfsTransferStatus?> ReadAsync(string address, string user, string password,
        string managedCacheRoot, CancellationToken cancellationToken)
        => (await ObserveAsync(address, user, password, managedCacheRoot, cancellationToken).ConfigureAwait(false)).Status;

    internal static async Task<VfsStatusObservation> ObserveAsync(string address, string user, string password,
        string managedCacheRoot, CancellationToken cancellationToken)
    {
        var uri = ControlEndpoint(address);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var statisticsTask = ReadControlReplyAsync(uri, "vfs/stats", user, password, timeout.Token);
            var queueTask = ReadControlReplyAsync(uri, "vfs/queue", user, password, timeout.Token);
            var coreTask = ReadControlReplyAsync(uri, "core/stats", user, password, timeout.Token);
            await Task.WhenAll(statisticsTask, queueTask, coreTask).ConfigureAwait(false);
            if (statisticsTask.Result.Body is not { } statistics)
                return new(null, Issue: "rclone could not supply cache statistics. " + statisticsTask.Result.Issue);
            if (queueTask.Result.Body is not { } queue)
                return new(null, Issue: "rclone could not supply the upload queue. " + queueTask.Result.Issue);
            if (coreTask.Result.Body is not { } core)
                return new(null, Issue: "rclone could not supply transfer statistics. " + coreTask.Result.Issue);
            var dirty = await Task.Run(() => DirtyCacheReader.ReadFromStatistics(statistics, managedCacheRoot, timeout.Token), timeout.Token)
                .ConfigureAwait(false);
            return new(VfsTransferStatus.ParseComplete(statistics, queue, core, dirty));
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

    internal static async Task<string?> VerifyControlProcessAsync(PersistedMountControl control, CancellationToken cancellationToken)
    {
        var reply = await SendRecoveryCommandAsync(control.Address, "core/pid", control.User, control.Password, cancellationToken).ConfigureAwait(false);
        // A recovering rclone can briefly refuse or lose a connection. Retry
        // only this read-only probe, with the same overall recovery budget.
        if (reply.MayBeTemporary)
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            reply = await SendRecoveryCommandAsync(control.Address, "core/pid", control.User, control.Password, cancellationToken).ConfigureAwait(false);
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

    internal static async Task<bool> RequestQuitAsync(string address, string user, string password,
        CancellationToken cancellationToken) =>
        (await SendRecoveryCommandAsync(ControlEndpoint(address), "core/quit", user, password, cancellationToken).ConfigureAwait(false)).Issue is null;

    internal static async Task<(string? Issue, bool MayHaveReachedProcess)> RequestRecoveryQuitAsync(
        PersistedMountControl control, CancellationToken cancellationToken)
    {
        var reply = await SendRecoveryCommandAsync(control.Address, "core/quit", control.User, control.Password, cancellationToken).ConfigureAwait(false);
        return (reply.Issue, reply.MayHaveReachedProcess);
    }

    private readonly record struct ControlReply(string? Body, string? Issue, bool MayBeTemporary = false, bool MayHaveReachedProcess = false);

    private static Task<ControlReply> SendRecoveryCommandAsync(string address, string method, string user, string password,
        CancellationToken cancellationToken) => TryControlEndpoint(address, out var endpoint)
        ? SendRecoveryCommandAsync(endpoint, method, user, password, cancellationToken)
        : Task.FromResult(new ControlReply(null, "The saved rclone control address is invalid."));

    private static async Task<ControlReply> SendRecoveryCommandAsync(Uri endpoint, string method, string user, string password,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            return await ReadControlReplyAsync(endpoint, method, user, password, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(null, "The rclone control request timed out.", MayBeTemporary: true, MayHaveReachedProcess: true);
        }
        catch (HttpRequestException exception)
        {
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
        $"The rclone control connection failed ({(exception.InnerException as SocketException)?.SocketErrorCode.ToString() ?? exception.HttpRequestError.ToString()}).";

    private static Uri ControlEndpoint(string address) => TryControlEndpoint(address, out var endpoint)
        ? endpoint : throw new ArgumentException("The control endpoint must be IPv4 loopback.", nameof(address));

    internal static bool TryControlEndpoint(string address, [NotNullWhen(true)] out Uri? endpoint) =>
        Uri.TryCreate($"http://{address}/", UriKind.Absolute, out endpoint) &&
        endpoint.IsLoopback && endpoint.Host == "127.0.0.1" && endpoint.UserInfo.Length == 0 &&
        endpoint.AbsolutePath == "/" && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;

    private static async Task<ControlReply> ReadControlReplyAsync(Uri endpoint, string method, string user, string password, CancellationToken token)
    {
        using var request = ControlRequest(endpoint, method, user, password);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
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
        return new(body, body is null ? "The rclone control response exceeded the size limit." : null, MayHaveReachedProcess: true);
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
