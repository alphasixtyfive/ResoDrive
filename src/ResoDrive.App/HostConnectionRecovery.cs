using ResoDrive.Windows;

namespace ResoDrive.App;

// Used on the window's dispatcher: suspend before a deliberate host shutdown so
// an older probe cannot mistake it for a crash and launch another host.
internal sealed class HostConnectionRecovery(CancellationToken lifetime, TimeProvider? timeProvider = null) : IDisposable
{
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private CancellationTokenSource _attempts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    private long _lastFailure;
    private TimeSpan _retryDelay;

    public bool IsSuspended { get; private set; }
    public CancellationToken Token => _attempts.Token;

    internal bool ShouldAttemptRecovery => !IsSuspended && !lifetime.IsCancellationRequested &&
        (_retryDelay == TimeSpan.Zero || _clock.GetElapsedTime(_lastFailure) >= _retryDelay);

    internal void RecordRecoveryFailure()
    {
        _lastFailure = _clock.GetTimestamp();
        _retryDelay = _retryDelay == TimeSpan.Zero
            ? TimeSpan.FromSeconds(2)
            : TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, MaximumRetryDelay.Ticks));
    }

    internal void ResetRecoveryBackoff() => _retryDelay = TimeSpan.Zero;

    internal static bool IsTransientFailure(HostResponse response) =>
        response.ErrorCode is "host.unavailable" or "host.connection_lost" or "host.response_timeout";

    public void Suspend()
    {
        IsSuspended = true;
        _attempts.Cancel();
    }

    public void Resume()
    {
        if (!IsSuspended || lifetime.IsCancellationRequested) return;
        _attempts.Dispose();
        _attempts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        IsSuspended = false;
    }

    public async Task<HostResponse> EnsureAsync(
        Func<TimeSpan, CancellationToken, Task<HostResponse>> probe,
        Func<HostResponse?> launch)
    {
        var token = _attempts.Token;
        token.ThrowIfCancellationRequested();
        var response = await probe(TimeSpan.FromMilliseconds(250), token);
        token.ThrowIfCancellationRequested();
        if (response.Succeeded ||
            !string.Equals(response.ErrorCode, "host.unavailable", StringComparison.OrdinalIgnoreCase))
            return response;

        var launchError = launch();
        if (launchError is not null) return launchError;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(350, token);
            response = await probe(TimeSpan.FromMilliseconds(750), token);
            token.ThrowIfCancellationRequested();
            if (response.Succeeded || !IsTransientFailure(response)) return response;
        }
        return response;
    }

    public void Dispose()
    {
        Suspend();
        _attempts.Dispose();
    }
}
