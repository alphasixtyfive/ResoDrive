using ResoDrive.Windows;

namespace ResoDrive.App.Tests;

public sealed class PendingCacheWaitTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("mount.uploads_pending")]
    [InlineData("mount.upload_status_unknown")]
    public async Task WaitRetriesAnActiveScanAndReturnsItsFinalVerdict(string? code)
    {
        var final = new HostResponse(code is null, code);
        var requests = 0;
        var result = await MainWindow.WaitForCacheCheckAsync(_ => Task.FromResult(++requests == 1
            ? new HostResponse(false, "mount.cache_checking")
            : final), CancellationToken.None);

        Assert.Same(final, result);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ClosingTheWindowCancelsTheWaitBeforeAnotherRequest()
    {
        using var closing = new CancellationTokenSource();
        var requests = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MainWindow.WaitForCacheCheckAsync(_ =>
        {
            requests++;
            closing.Cancel();
            return Task.FromResult(new HostResponse(false, "mount.cache_checking"));
        }, closing.Token));

        Assert.Equal(1, requests);
    }
}
