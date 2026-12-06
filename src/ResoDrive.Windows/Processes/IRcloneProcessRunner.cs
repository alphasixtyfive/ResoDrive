namespace ResoDrive.Windows;

internal interface IRcloneProcessRunner
{
    Task<ProcessRunResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<string>? standardErrorLineReceived = null);
}

internal sealed class RcloneProcessRunner(bool ownJob = false) : IRcloneProcessRunner
{
    public Task<ProcessRunResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<string>? standardErrorLineReceived = null) =>
        ownJob ? ProcessRunner.RunInJobAsync(executablePath, arguments, timeout, standardErrorLineReceived, cancellationToken)
        : ProcessRunner.RunAsync(
            executablePath,
            arguments,
            timeout,
            standardInput: null,
            environment: null,
            standardErrorLineReceived: standardErrorLineReceived,
            cancellationToken);
}
