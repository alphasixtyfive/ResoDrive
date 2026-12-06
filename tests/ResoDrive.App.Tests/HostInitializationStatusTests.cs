using System.IO.Pipes;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ResoDrive.Core.Domain;
using ResoDrive.Core.Settings;
using ResoDrive.Host;
using ResoDrive.Windows;

namespace ResoDrive.App.Tests;

public sealed class HostInitializationStatusTests : IDisposable
{
    private readonly ApplicationPaths _paths = new(Path.Combine(
        Path.GetTempPath(), "resodrive-startup-status-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public async Task OlderHostStatusWithoutInitializationFieldsRemainsUsable()
    {
        await using var message = new MemoryStream();
        await HostProtocol.WriteAsync(message,
            new { succeeded = true, mounts = Array.Empty<object>(), syncJobs = Array.Empty<object>() },
            CancellationToken.None);
        message.Position = 0;

        var response = await HostProtocol.ReadAsync<HostResponse>(message, CancellationToken.None);

        Assert.NotNull(response);
        Assert.Null(response.InitializationErrorCode);
        Assert.True(HostStatusPresentation.HasUsableMountStatus(response));
    }

    [Fact]
    public async Task ReconciledAutomaticDriveIsNotExposedAsStoppedBeforeItsStartIsQueued()
    {
        _paths.EnsureCreated();
        var mount = new MountSettings
        {
            Id = Guid.NewGuid(), DisplayName = "Disposable drive", RemoteName = "cloud",
            Target = new MountTargetSettings { DriveLetter = 'R' },
            AutoMount = AutoMountPolicy.OnApplicationStart.ToString(),
        };
        using (var store = new AtomicSettingsStore(_paths))
            Assert.True((await store.SaveAsync(new ManagerSettings { Mounts = [mount] }, 0)).Succeeded);

        var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new NoNetworkHandler());
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance,
            new TestLifetime(), new RemoteWipeClient(http),
            beforeFirstAutoMountQueue: async token =>
            {
                reconciled.TrySetResult();
                await releaseQueue.Task.WaitAsync(token);
            });

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await reconciled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var beforeQueue = await SendAsync("status", CancellationToken.None);
            Assert.True(beforeQueue.Succeeded, beforeQueue.ErrorMessage);
            Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<HostMountStatus>>(beforeQueue.Mounts));

            releaseQueue.TrySetResult();
            HostMountStatus visible;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                do
                {
                    var status = await SendAsync("status", deadline.Token);
                    var snapshot = status.Mounts?.SingleOrDefault(item => item.MountId == mount.Id);
                    if (snapshot is not null)
                    {
                        visible = snapshot;
                        break;
                    }
                    await Task.Delay(25, deadline.Token);
                } while (true);
            }
            Assert.NotEqual(MountLifecycle.Stopped.ToString(), visible.Lifecycle);
        }
        finally
        {
            releaseQueue.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task InFlightCacheRecoveryDoesNotDelayAnotherAutomaticDrive()
    {
        var recovering = new MountDefinition
        {
            Id = MountId.New(), DisplayName = "Recovering drive", RemoteName = "recovering",
            Target = new MountTarget.Drive('R'),
        };
        var other = new MountDefinition
        {
            Id = MountId.New(), DisplayName = "Independent drive", RemoteName = "independent",
            Target = new MountTarget.Drive('S'), AutoMount = AutoMountPolicy.OnApplicationStart,
        };
        _paths.EnsureCreated();
        using (var settings = new AtomicSettingsStore(_paths))
        {
            var saved = await settings.SaveAsync(new ManagerSettings
            {
                Mounts = [MountDefinitionMapper.ToSettings(recovering), MountDefinitionMapper.ToSettings(other)]
            }, 0);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }
        var metadata = Path.Combine(_paths.Cache, "vfsMeta", recovering.RemoteName);
        Directory.CreateDirectory(metadata);
        await File.WriteAllTextAsync(Path.Combine(metadata, "pending.txt"), """{"Dirty":true,"Size":10}""");
        await File.WriteAllTextAsync(_paths.RcloneExecutable, "Preflight fixture; never launched.");
        await File.WriteAllTextAsync(_paths.ConfigFile, """
            [recovering]
            type = webdav
            url = https://recovering.example/

            [independent]
            type = webdav
            url = https://independent.example/
            """);
        var fingerprint = "file:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(_paths.ConfigFile)));
        using (var recovery = new MountRecoveryStore(_paths))
            await recovery.RecordAsync(recovering, metadata, CancellationToken.None, fingerprint);
        var recoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RcloneMountCoordinator(_paths.RcloneExecutable, _paths.ConfigFile,
            _paths, new MountTargetInventory())
        {
            DirectConnectionProbeAllowed = _ => true,
            ConnectionProbe = async (endpoint, token) =>
            {
                if (endpoint.Host == "recovering.example")
                {
                    recoveryEntered.TrySetResult();
                    await releaseRecovery.Task.WaitAsync(token);
                }
                return false;
            }
        };
        using var http = new HttpClient(new NoNetworkHandler());
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance,
            new TestLifetime(), new RemoteWipeClient(http));
        typeof(Worker).GetField("_mounts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(worker, coordinator);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await recoveryEntered.Task.WaitAsync(deadline.Token);
            HostResponse status;
            do
            {
                status = await SendAsync("status", deadline.Token);
                if (status.Mounts?.Any(item => item.MountId == other.Id.Value &&
                    item.Lifecycle == MountLifecycle.WaitingForConnection.ToString()) == true)
                    break;
                await Task.Delay(25, deadline.Token);
            } while (true);

            Assert.False(releaseRecovery.Task.IsCompleted);
            Assert.Null(status.InitializationErrorCode);
            Assert.Equal(MountLifecycle.Starting.ToString(),
                Assert.Single(status.Mounts!, item => item.MountId == recovering.Id.Value).Lifecycle);

            // A later authenticated reload must also remain responsive while a
            // separately queued cache recovery is waiting on its connection.
            Assert.True((await SendAsync("reload", deadline.Token)).Succeeded);
        }
        finally
        {
            releaseRecovery.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FailedFirstLoadReportsErrorAndCanBeRetriedWithoutRestartingHost()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(_paths.SettingsFile, "{invalid settings");
        using var http = new HttpClient(new NoNetworkHandler());
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance,
            new TestLifetime(), new RemoteWipeClient(http));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            HostResponse failed;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                do
                {
                    failed = await SendAsync("status", deadline.Token);
                    if (failed.InitializationErrorCode is not null)
                        break;
                    await Task.Delay(25, deadline.Token);
                } while (true);
            }
            Assert.True(failed.Succeeded);
            Assert.False(HostStatusPresentation.HasUsableMountStatus(failed));
            Assert.Equal("settings.corrupt", failed.InitializationErrorCode);
            Assert.Contains("unreadable or invalid", failed.InitializationErrorMessage, StringComparison.Ordinal);
            Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<HostMountStatus>>(failed.Mounts));
            Assert.True(HostProtocol.IsSameBaseDirectory(
                failed.HostBaseDirectory, AppContext.BaseDirectory));

            await File.WriteAllTextAsync(_paths.SettingsFile,
                JsonSerializer.Serialize(new ManagerSettings()));
            var reload = await SendAsync("reload", CancellationToken.None);
            Assert.True(reload.Succeeded, reload.ErrorMessage);

            var ready = await SendAsync("status", CancellationToken.None);
            Assert.True(ready.Succeeded, ready.ErrorMessage);
            Assert.True(HostStatusPresentation.HasUsableMountStatus(ready));
            Assert.Null(ready.InitializationErrorCode);
            Assert.NotNull(ready.Mounts);
            Assert.Empty(ready.Mounts);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FailedFirstLoadStillAllowsAuthenticatedIdleHostShutdown()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(_paths.SettingsFile, "{invalid settings");
        using var http = new HttpClient(new NoNetworkHandler());
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance,
            new TestLifetime(), new RemoteWipeClient(http));

        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            HostResponse status;
            do
            {
                status = await SendAsync("status", deadline.Token);
                if (status.InitializationErrorCode is not null)
                    break;
                await Task.Delay(25, deadline.Token);
            } while (true);

            Assert.True(status.Succeeded);
            Assert.Equal("settings.corrupt", status.InitializationErrorCode);
            var shutdown = await SendAsync("shutdown", deadline.Token);
            Assert.True(shutdown.Succeeded, shutdown.ErrorMessage);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task UnreadableDriveRecoveryKeepsTheHostAliveAndProtectsUploadsUntilReload()
    {
        _paths.EnsureCreated();
        var journal = Path.Combine(_paths.Root, "mount-upload-recovery.json");
        await File.WriteAllTextAsync(journal, "unreadable primary");
        await File.WriteAllTextAsync(journal + ".bak", "unreadable backup");
        using var http = new HttpClient(new NoNetworkHandler());
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance,
            new TestLifetime(), new RemoteWipeClient(http));
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            HostResponse status;
            do
            {
                status = await SendAsync("status", deadline.Token);
                if (status.InitializationErrorCode is not null) break;
                await Task.Delay(25, deadline.Token);
            } while (true);

            Assert.True(status.Succeeded);
            Assert.Equal("mount.recovery_unavailable", status.InitializationErrorCode);
            Assert.False(HostStatusPresentation.HasUsableMountStatus(status));
            Assert.Equal("mount.upload_status_unknown",
                (await SendRequestAsync(new HostRequest("shutdown", Confirmed: true), deadline.Token)).ErrorCode);
            Assert.Equal("unreadable primary", await File.ReadAllTextAsync(journal, deadline.Token));
            Assert.Equal("unreadable backup", await File.ReadAllTextAsync(journal + ".bak", deadline.Token));

            await File.WriteAllTextAsync(journal, "[]", deadline.Token);
            var reloaded = await SendAsync("reload", deadline.Token);
            Assert.True(reloaded.Succeeded, reloaded.ErrorMessage);
            Assert.True(HostStatusPresentation.HasUsableMountStatus(await SendAsync("status", deadline.Token)));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task InvalidDriveDoesNotHideHealthyDriveOrRemoveItOnAPartialReload()
    {
        _paths.EnsureCreated();
        var goodId = Guid.NewGuid();
        var badId = Guid.NewGuid();
        var settings = new ManagerSettings
        {
            Mounts = [
                new MountSettings
                {
                    Id = goodId, DisplayName = "Independent drive", RemoteName = "good",
                    Target = new MountTargetSettings { DriveLetter = 'R' },
                },
                new MountSettings { Id = badId, DisplayName = "Broken drive", RemoteName = "broken" },
            ],
        };
        await File.WriteAllTextAsync(_paths.SettingsFile, JsonSerializer.Serialize(settings));
        using var http = new HttpClient(new NoNetworkHandler());
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance,
            new TestLifetime(), new RemoteWipeClient(http));
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            HostResponse status;
            do
            {
                status = await SendAsync("status", deadline.Token);
                if (HostStatusPresentation.HasUsableMountStatus(status) && status.Mounts?.Count > 0) break;
                Assert.Null(status.InitializationErrorCode);
                await Task.Delay(25, deadline.Token);
            } while (true);
            Assert.Equal(goodId, Assert.Single(status.Mounts!).MountId);

            var invalidReplacement = settings with
            {
                Mounts = [settings.Mounts[0] with { Target = new MountTargetSettings() }, settings.Mounts[1]],
            };
            await File.WriteAllTextAsync(_paths.SettingsFile, JsonSerializer.Serialize(invalidReplacement), deadline.Token);
            var reloaded = await SendAsync("reload", deadline.Token);

            Assert.Equal("settings.drive_repair_required", reloaded.ErrorCode);
            Assert.Equal(goodId, Assert.Single((await SendAsync("status", deadline.Token)).Mounts!).MountId);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task PendingRecoveryAllowsExplicitUserExitWhileInstallerShutdownStaysStrict()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(_paths.SettingsFile, "{invalid settings");
        var definition = new MountDefinition { Id = MountId.New(), DisplayName = "Disposable drive", RemoteName = "remote", Target = new MountTarget.Drive('R') };
        var metadata = Path.Combine(_paths.Cache, "vfsMeta", definition.RemoteName);
        Directory.CreateDirectory(metadata);
        await File.WriteAllTextAsync(Path.Combine(metadata, "pending.txt"), """{"Dirty":true,"Size":10}""");
        using (var recovery = new MountRecoveryStore(_paths))
            await recovery.RecordAsync(definition, metadata, CancellationToken.None);
        using var http = new HttpClient(new NoNetworkHandler());
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance, new TestLifetime(), new RemoteWipeClient(http));
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while ((await SendAsync("status", deadline.Token)).InitializationErrorCode is null)
                await Task.Delay(25, deadline.Token);
            Assert.False((await SendRequestAsync(new HostRequest("shutdown", Confirmed: true), deadline.Token)).Succeeded);
            Assert.False((await SendRequestAsync(new HostRequest("exit", Confirmed: true), deadline.Token)).Succeeded);
            var invalid = await SendRequestAsync(new HostRequest("shutdown", Confirmed: true, AllowPendingUploads: true), deadline.Token);
            Assert.Equal("host.invalid_override", invalid.ErrorCode);
            invalid = await SendRequestAsync(new HostRequest("exit", AllowPendingUploads: true), deadline.Token);
            Assert.Equal("host.invalid_override", invalid.ErrorCode);
            Assert.True((await SendRequestAsync(new HostRequest("exit", Confirmed: true, AllowPendingUploads: true), deadline.Token)).Succeeded);
            using var preserved = new MountRecoveryStore(_paths);
            Assert.Single(preserved.GetEntries());
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private Task<HostResponse> SendAsync(string command, CancellationToken token) =>
        SendRequestAsync(new HostRequest(command), token);

    [Fact]
    public async Task AcceptedShutdownStopsHostWhenClientDisconnectsBeforeReply()
    {
        _paths.EnsureCreated();
        using var http = new HttpClient(new NoNetworkHandler());
        var lifetime = new TestLifetime();
        using var worker = new Worker(_paths, NullLogger<Worker>.Instance, lifetime, new RemoteWipeClient(http));
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!HostStatusPresentation.HasUsableMountStatus(await SendAsync("status", deadline.Token)))
                await Task.Delay(25, deadline.Token);

            // Keep the handler waiting after it reads the complete request, then
            // disconnect before releasing it to accept shutdown and write its reply.
            var gate = (SemaphoreSlim)typeof(Worker).GetField("_reloadGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker)!;
            await gate.WaitAsync(deadline.Token);
            try
            {
                using var pipe = new NamedPipeClientStream(".", HostProtocol.GetPipeName(_paths),
                    PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(deadline.Token);
                await HostProtocol.WriteAsync(pipe, new HostRequest("shutdown", Confirmed: true,
                    ExpectedHostBaseDirectory: AppContext.BaseDirectory), deadline.Token);
                var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Pipe drain blocks; use a dedicated thread so a one-CPU worker
                // pool remains free to read and process the server request.
                new Thread(() =>
                {
                    try { pipe.WaitForPipeDrain(); drained.TrySetResult(); }
                    catch (Exception exception) { drained.TrySetException(exception); }
                }) { IsBackground = true }.Start();
                await drained.Task.WaitAsync(deadline.Token);
            }
            finally { gate.Release(); }
            await lifetime.Stopping.Task.WaitAsync(deadline.Token);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private async Task<HostResponse> SendRequestAsync(HostRequest request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var pipe = new NamedPipeClientStream(".", HostProtocol.GetPipeName(_paths),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token);
        await HostProtocol.WriteAsync(pipe,
            request with { ExpectedHostBaseDirectory = AppContext.BaseDirectory },
            timeout.Token);
        return (await HostProtocol.ReadAsync<HostResponse>(pipe, timeout.Token))!;
    }

    public void Dispose()
    {
        if (Directory.Exists(_paths.Root))
            Directory.Delete(_paths.Root, recursive: true);
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopping.TrySetResult();
    }
}
