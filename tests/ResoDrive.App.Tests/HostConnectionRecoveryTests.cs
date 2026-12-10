using ResoDrive.Windows;

namespace ResoDrive.App.Tests;

public sealed class HostConnectionRecoveryTests
{
    [Fact]
    public void AutomaticRecoveryKeepsRetryingAndCapsItsDelay()
    {
        var clock = new RecoveryClock();
        using var recovery = new HostConnectionRecovery(CancellationToken.None, clock);
        foreach (var seconds in new[] { 2, 4, 8, 16, 32, 64, 128, 256, 300, 300, 300 })
        {
            Assert.True(recovery.ShouldAttemptRecovery);
            recovery.RecordRecoveryFailure();
            clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            Assert.False(recovery.ShouldAttemptRecovery);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.True(recovery.ShouldAttemptRecovery);
        recovery.RecordRecoveryFailure();
        recovery.ResetRecoveryBackoff();
        Assert.True(recovery.ShouldAttemptRecovery);
        recovery.Suspend();
        Assert.False(recovery.ShouldAttemptRecovery);
    }

    private sealed class RecoveryClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan duration) => _timestamp += duration.Ticks;
    }

    [Fact]
    public async Task DelayedUnavailableProbeCannotLaunchHostAfterShutdownBegins()
    {
        using var recovery = new HostConnectionRecovery(CancellationToken.None);
        var probe = new TaskCompletionSource<HostResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        var connecting = recovery.EnsureAsync((_, _) => probe.Task, () => { launches++; return null; });

        recovery.Suspend();
        probe.SetResult(new(false, "host.unavailable", "Host unavailable"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Equal(0, launches);
    }

    [Fact]
    public async Task CancelledExitCanReconnectWithoutRevivingItsOlderProbe()
    {
        using var recovery = new HostConnectionRecovery(CancellationToken.None);
        var probe = new TaskCompletionSource<HostResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        var oldAttempt = recovery.EnsureAsync((_, _) => probe.Task, () => { launches++; return null; });
        recovery.Suspend();
        recovery.Resume();
        probe.SetResult(new(false, "host.unavailable", "Host unavailable"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldAttempt);
        var fresh = await recovery.EnsureAsync((_, _) => Task.FromResult(new HostResponse(true)),
            () => { launches++; return null; });
        Assert.True(fresh.Succeeded);
        Assert.Equal(0, launches);
    }

    [Fact]
    public async Task ClosingWindowCancelsStartupRetryBeforeAnotherProbe()
    {
        using var lifetime = new CancellationTokenSource();
        using var recovery = new HostConnectionRecovery(lifetime.Token);
        var probes = 0;
        var connecting = recovery.EnsureAsync((_, _) =>
        {
            probes++;
            return Task.FromResult(new HostResponse(false, "host.unavailable", "Host unavailable"));
        }, () => { lifetime.Cancel(); return null; });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Equal(1, probes);
    }

    [Fact]
    public async Task AHostIdentityConflictEndsStartupProbing()
    {
        using var recovery = new HostConnectionRecovery(CancellationToken.None);
        var responses = new Queue<HostResponse>([
            new(false, "host.unavailable", "Host unavailable"),
            new(false, "host.response_timeout", "Still starting"),
            new(false, "host.different_installation", "Another installation is managing this account.")
        ]);

        var result = await recovery.EnsureAsync((_, _) => Task.FromResult(responses.Dequeue()), () => null);

        Assert.Equal("host.different_installation", result.ErrorCode);
        Assert.Empty(responses);
    }
}
