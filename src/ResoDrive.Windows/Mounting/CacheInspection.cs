using System.Diagnostics;

namespace ResoDrive.Windows;

internal sealed record CacheInspectionResult<T>(T Value, DateTimeOffset ObservedAt, long Timestamp)
{
    internal bool IsFresh => IsTimestampFresh(Timestamp);

    internal static bool IsTimestampFresh(long timestamp) => Stopwatch.GetElapsedTime(timestamp) < TimeSpan.FromSeconds(8);
}

/// <summary>One interruptible disk inspection, independent of a caller's response deadline.</summary>
internal sealed class CacheInspection<TKey, TResult> : IDisposable where TKey : notnull
{
    private readonly object _gate = new();
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(4);
    private Job? _job;
    private Task<CacheInspectionResult<TResult>>? _previous;
    private bool _disposed;

    internal Task<CacheInspectionResult<TResult>>? GetOrStart(TKey key, Func<CancellationToken, TResult> inspect)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_job is { } job)
            {
                if (EqualityComparer<TKey>.Default.Equals(job.Key, key) && !job.Cancellation.IsCancellationRequested && !job.Task.IsCanceled)
                {
                    if (!job.Task.IsCompleted) return RecentOr(job.Task);
                    if (job.Task.IsFaulted || Stopwatch.GetElapsedTime(job.Task.Result.Timestamp) < RefreshAfter) return job.Task;
                    _previous = job.Task;
                }
                else _previous = null;
                if (!job.Task.IsCompleted)
                {
                    job.Cancellation.Cancel();
                    return null;
                }
                job.Cancellation.Dispose();
            }

            var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var task = Task.Run(() => new CacheInspectionResult<TResult>(inspect(token), DateTimeOffset.UtcNow, Stopwatch.GetTimestamp()), token);
            // A request can finish before its disk work reports an error.
            _ = task.ContinueWith(failed => { _ = failed.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _job = new(key, cancellation, task);
            return RecentOr(task);
        }
    }

    private Task<CacheInspectionResult<TResult>> RecentOr(Task<CacheInspectionResult<TResult>> running) =>
        _previous is { } previous && previous.Result.IsFresh ? previous : running;

    internal void ReleaseFailure(Task<CacheInspectionResult<TResult>> result)
    {
        lock (_gate)
        {
            if (_job is not { } job || !ReferenceEquals(job.Task, result) || !result.IsFaulted) return;
            job.Cancellation.Dispose();
            _job = null;
            _previous = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_job is not { } job) return;
            job.Cancellation.Cancel();
            job.Cancellation.Dispose();
            _job = null;
            _previous = null;
        }
    }

    private sealed record Job(TKey Key, CancellationTokenSource Cancellation, Task<CacheInspectionResult<TResult>> Task);
}
