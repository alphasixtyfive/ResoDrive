using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ResoDrive.Windows;

namespace ResoDrive.Windows.Tests;

public sealed class PreviousProcessControlTests
{
    [Theory]
    [InlineData(503, "self", 2, null)]
    [InlineData(503, "different", 2, "different process ID")]
    [InlineData(401, "server detail with credentials", 1, "HTTP 401")]
    [InlineData(200, "invalid JSON with credentials", 1, "invalid JSON")]
    public async Task ProcessIdProbeRetriesTemporaryHttpFailureOnly(int firstStatus, string body, int attempts, string? expected)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var control = new PersistedMountControl(Environment.ProcessId, DateTime.UtcNow, listener.LocalEndpoint.ToString()!, "fixture", "test-secret");
        body = body switch
        {
            "self" => string.Create(CultureInfo.InvariantCulture, $$"""{"pid":{{Environment.ProcessId}}}"""),
            "different" => string.Create(CultureInfo.InvariantCulture, $$"""{"pid":{{Environment.ProcessId + 1}}}"""),
            _ => body,
        };
        var server = RespondAsync(listener, "/core/pid", firstStatus, body, incompleteResponse: false, cancellation.Token);
        var issue = await VfsStatusReader.VerifyControlProcessAsync(control, cancellation.Token);
        await cancellation.CancelAsync();
        Assert.Equal(attempts, await server);
        if (expected is null) Assert.Null(issue);
        else
        {
            Assert.Contains(expected, issue, StringComparison.Ordinal);
            Assert.DoesNotContain(body, issue, StringComparison.Ordinal);
            Assert.DoesNotContain("test-secret", issue, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InterruptedQuitResponseRemainsUncertainAndDoesNotRepeatTheRequest()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var control = new PersistedMountControl(Environment.ProcessId, DateTime.UtcNow, listener.LocalEndpoint.ToString()!, "fixture", "test-secret");
        var server = RespondAsync(listener, "/core/quit", 200, "{}", incompleteResponse: true, cancellation.Token);
        var (issue, mayHaveReachedProcess) = await VfsStatusReader.RequestRecoveryQuitAsync(control, cancellation.Token);
        await cancellation.CancelAsync();

        Assert.Equal(1, await server);
        Assert.NotNull(issue);
        Assert.True(mayHaveReachedProcess);
    }

    [Fact]
    public async Task CredentialsAreNotSentToAConnectionOwnedByAnotherProcess()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var control = new PersistedMountControl(Environment.ProcessId + 1, DateTime.UtcNow,
            listener.LocalEndpoint.ToString()!, "fixture", "test-secret");
        var checking = VfsStatusReader.RequestRecoveryQuitAsync(control, timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);

        Assert.Equal(0, await connection.GetStream().ReadAsync(new byte[256], timeout.Token));
        var response = await checking;
        Assert.Contains("different process ID", response.Issue, StringComparison.Ordinal);
        Assert.False(response.MayHaveReachedProcess);
    }

    private static async Task<int> RespondAsync(TcpListener listener, string path, int firstStatus, string body,
        bool incompleteResponse, CancellationToken token)
    {
        var count = 0;
        try
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(token);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                Assert.Equal($"POST {path} HTTP/1.1", await reader.ReadLineAsync(token));
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
                Assert.Equal(2, await reader.ReadBlockAsync(new char[2], token));
                var status = count++ == 0 ? firstStatus : 200;
                var length = Encoding.UTF8.GetByteCount(body) + (incompleteResponse ? 1 : 0);
                var header = string.Create(CultureInfo.InvariantCulture,
                    $"HTTP/1.1 {status} Response\r\nConnection: close\r\nContent-Length: {length}\r\n\r\n");
                await stream.WriteAsync(Encoding.UTF8.GetBytes(header + body), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return count; }
    }
}
