using System.ComponentModel;

namespace ResoDrive.Windows;

internal static class RcloneFileAccess
{
    // Five seconds in total. Retry sharing/lock violations only; permissions,
    // invalid packages and security-policy refusals need their own resolution.
    private static readonly int[] RetryDelays = [200, 400, 800, 1600, 2000];
    // Mount journals are updated under gates shared by active drives.
    private static readonly int[] JournalRetryDelays = [40, 80, 160];

    internal static bool IsLocked(Exception exception) => exception switch
    {
        Win32Exception native => native.NativeErrorCode is 32 or 33,
        IOException io => (io.HResult & 0xFFFF) is 32 or 33,
        _ => false,
    };

    internal static string DescribeLock(string file) =>
        $"{file} is still locked by another program after several retries. " +
        "Close programs using it, wait for security scanning to finish, then try again. " +
        "If it stays locked, restart Windows.";

    internal static Task<T> RunAsync<T>(Func<Task<T>> action,
        CancellationToken token, Action? retrying = null) =>
        RetryAsync(action, RetryDelays, retrying, token);

    internal static Task<T> ReadJournalAsync<T>(Func<Task<T>> action, CancellationToken token) =>
        RetryAsync(action, JournalRetryDelays, retrying: null, token);

    internal static Task CommitJournalAsync(Action action, CancellationToken token) =>
        RetryAsync(() => { action(); return Task.FromResult(true); }, JournalRetryDelays, retrying: null, token);

    private static async Task<T> RetryAsync<T>(Func<Task<T>> action, int[] delays, Action? retrying, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await action().ConfigureAwait(false); }
            catch (Exception exception) when (IsLocked(exception) && attempt < delays.Length)
            {
                if (attempt == 0) retrying?.Invoke();
                await Task.Delay(delays[attempt], token).ConfigureAwait(false);
            }
        }
    }

    internal static Task<T> OpenAsync<T>(Func<T> action, CancellationToken token, Action? retrying = null) =>
        RunAsync(() => Task.FromResult(action()), token, retrying);

    internal static Task ChangeAsync(Action action, CancellationToken token, Action? retrying = null) =>
        OpenAsync(() => { action(); return true; }, token, retrying);
}
