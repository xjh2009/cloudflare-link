using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using CloudflareLink.Plugin.Infrastructure;
using CloudflareLink.Plugin.Models;

namespace CloudflareLink.Plugin.Services;

internal sealed class CloudflareSessionService : IDisposable
{
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly object _snapshotLock = new();
    private readonly CloudflaredBinaryProvider _binaryProvider;
    private readonly ProcessJob _processJob;
    private Process? _process;
    private LanBroadcaster? _broadcaster;
    private SessionSnapshot _snapshot = SessionSnapshot.Initial;
    private bool _disposed;

    public CloudflareSessionService(string dataDirectory)
    {
        Log = new PluginLog();
        _binaryProvider = new CloudflaredBinaryProvider(dataDirectory, Log);
        _processJob = new ProcessJob(Log);
        Log.Info("Cloudflare 联机插件已初始化。");
    }

    public PluginLog Log { get; }

    public SessionSnapshot Snapshot
    {
        get
        {
            lock (_snapshotLock)
                return _snapshot;
        }
    }

    public event Action<SessionSnapshot>? SnapshotChanged;

    public async Task StartHostAsync(int port, CancellationToken cancellationToken = default)
    {
        if (port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Minecraft 端口必须在 1 到 65535 之间。");

        await EnsureLocalPortIsListeningAsync(port, cancellationToken).ConfigureAwait(false);
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfActive();
            await CleanupInactiveSessionAsync().ConfigureAwait(false);
            SetSnapshot(new SessionSnapshot(SessionRole.Host, SessionPhase.Preparing, "正在准备 cloudflared...", HostPort: port));

            Process? process = null;
            try
            {
                var binaryPath = await _binaryProvider.EnsureAsync(
                    status => SetSnapshot(new SessionSnapshot(SessionRole.Host, SessionPhase.Preparing, status, HostPort: port)),
                    cancellationToken).ConfigureAwait(false);

                SetSnapshot(new SessionSnapshot(SessionRole.Host, SessionPhase.Preparing, "正在向 TryCloudflare 申请临时隧道...", HostPort: port));
                var exitSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var metricsPort = AllocateLoopbackPort();

                process = StartProcess(
                    binaryPath,
                    [
                        "tunnel",
                        "--url", $"tcp://127.0.0.1:{port}",
                        "--metrics", $"127.0.0.1:{metricsPort}",
                        "--no-autoupdate",
                        "--loglevel", "info"
                    ],
                    exitSource);
                _process = process;

                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(TimeSpan.FromSeconds(60));
                using var metricsClient = new CloudflaredMetricsClient(metricsPort);
                var hostname = await WaitForQuickTunnelHostnameAsync(
                    metricsClient,
                    exitSource.Task,
                    process,
                    timeoutSource.Token).ConfigureAwait(false);
                await WaitForTunnelReadyAsync(
                    metricsClient,
                    exitSource.Task,
                    process,
                    timeoutSource.Token).ConfigureAwait(false);
                var code = TunnelAddress.Parse(hostname).Code;
                if (process.HasExited)
                    throw new InvalidOperationException($"cloudflared 在隧道建立后立即退出（代码 {process.ExitCode}）。");

                AttachUnexpectedExitHandler(process, SessionRole.Host);
                SetSnapshot(new SessionSnapshot(
                    SessionRole.Host,
                    SessionPhase.Running,
                    $"临时隧道已连接，正在转发本地端口 {port}。",
                    code,
                    HostPort: port));
                Log.Info($"房主隧道已建立: {code}.trycloudflare.com -> 127.0.0.1:{port}");
            }
            catch (Exception exception)
            {
                await StopProcessAsync(process).ConfigureAwait(false);
                if (ReferenceEquals(_process, process))
                    _process = null;
                SetSnapshot(new SessionSnapshot(SessionRole.Host, SessionPhase.Error, FriendlyExceptionMessage(exception), HostPort: port));
                Log.Error("创建房主隧道失败", exception);
                throw;
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task StartGuestAsync(string rawCode, CancellationToken cancellationToken = default)
    {
        var address = TunnelAddress.Parse(rawCode);
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfActive();
            await CleanupInactiveSessionAsync().ConfigureAwait(false);
            SetSnapshot(new SessionSnapshot(SessionRole.Guest, SessionPhase.Preparing, "正在准备 cloudflared...", address.Code));

            Process? process = null;
            try
            {
                var binaryPath = await _binaryProvider.EnsureAsync(
                    status => SetSnapshot(new SessionSnapshot(SessionRole.Guest, SessionPhase.Preparing, status, address.Code)),
                    cancellationToken).ConfigureAwait(false);
                var localPort = AllocateLoopbackPort();
                SetSnapshot(new SessionSnapshot(SessionRole.Guest, SessionPhase.Preparing, "正在建立本地 Minecraft 入口...", address.Code, LocalPort: localPort));

                var exitSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                process = StartProcess(
                    binaryPath,
                    [
                        "access", "tcp",
                        "--hostname", address.Hostname,
                        "--connect-to", $"{address.Hostname}:443:trycloudflare.com",
                        "--url", $"127.0.0.1:{localPort}",
                        "--loglevel", "info"
                    ],
                    exitSource);
                _process = process;

                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(TimeSpan.FromSeconds(30));
                await WaitForLoopbackListenerAsync(
                    localPort,
                    exitSource.Task,
                    process,
                    timeoutSource.Token).ConfigureAwait(false);
                if (process.HasExited)
                    throw new InvalidOperationException($"cloudflared 在本地入口建立后立即退出（代码 {process.ExitCode}）。");

                _broadcaster = new LanBroadcaster($"Cloudflare 联机 · {address.Code}", localPort);
                AttachUnexpectedExitHandler(process, SessionRole.Guest);
                SetSnapshot(new SessionSnapshot(
                    SessionRole.Guest,
                    SessionPhase.Running,
                    "本地入口已建立，并已广播到 Minecraft 局域网列表。",
                    address.Code,
                    LocalPort: localPort));
                Log.Info($"加入端本地入口已建立: 127.0.0.1:{localPort} -> {address.Hostname}");
                _ = ValidateGuestConnectionAsync(process, address, localPort);
            }
            catch (Exception exception)
            {
                await DisposeBroadcasterAsync().ConfigureAwait(false);
                await StopProcessAsync(process).ConfigureAwait(false);
                if (ReferenceEquals(_process, process))
                    _process = null;
                SetSnapshot(new SessionSnapshot(SessionRole.Guest, SessionPhase.Error, FriendlyExceptionMessage(exception), address.Code));
                Log.Error("加入 Cloudflare 联机失败", exception);
                throw;
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _operationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_process is null && _broadcaster is null && Snapshot.Phase == SessionPhase.Stopped)
                return;

            var previous = Snapshot;
            SetSnapshot(previous with { Phase = SessionPhase.Stopping, Message = "正在断开联机连接..." });
            var process = _process;
            _process = null;
            await DisposeBroadcasterAsync().ConfigureAwait(false);
            await StopProcessAsync(process).ConfigureAwait(false);
            SetSnapshot(SessionSnapshot.Initial);
            Log.Info("Cloudflare 联机连接已断开。");
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void Shutdown()
    {
        try
        {
            StopAsync().Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception)
        {
            Log.Error("退出时清理 cloudflared 失败", exception);
        }
    }

    private Process StartProcess(
        string binaryPath,
        IReadOnlyList<string> arguments,
        TaskCompletionSource<int> exitSource)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = binaryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(binaryPath)!
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, eventArgs) => HandleProcessLine("OUT", eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => HandleProcessLine("CF", eventArgs.Data);
        process.Exited += (_, _) =>
        {
            try
            {
                exitSource.TrySetResult(process.ExitCode);
            }
            catch
            {
                exitSource.TrySetResult(-1);
            }
        };

        if (!process.Start())
            throw new InvalidOperationException("cloudflared 进程启动失败。");
        _processJob.TryAssign(process, Log);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private void HandleProcessLine(string stream, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        Log.ProcessLine(stream, line);
    }

    private void AttachUnexpectedExitHandler(Process process, SessionRole role)
    {
        process.Exited += (_, _) => _ = Task.Run(async () =>
        {
            await _operationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_process, process))
                    return;

                _process = null;
                await DisposeBroadcasterAsync().ConfigureAwait(false);
                var exitCode = TryGetExitCode(process);
                SetSnapshot(new SessionSnapshot(
                    role,
                    SessionPhase.Error,
                    $"cloudflared 已意外退出（代码 {exitCode}）。"));
                Log.Warning($"cloudflared 已意外退出，代码 {exitCode}。");
            }
            finally
            {
                _operationLock.Release();
            }
        });
    }

    private async Task ValidateGuestConnectionAsync(Process process, TunnelAddress address, int localPort)
    {
        var retryDelays = new[] { 1, 2, 4, 8, 12, 15 };
        for (var attempt = 1; attempt <= retryDelays.Length; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(retryDelays[attempt - 1]), CancellationToken.None).ConfigureAwait(false);
            if (!ReferenceEquals(_process, process))
                return;

            try
            {
                var status = await MinecraftStatusClient.QueryAsync(
                    "127.0.0.1",
                    localPort,
                    TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                if (!ReferenceEquals(_process, process))
                    return;

                SetSnapshot(new SessionSnapshot(
                    SessionRole.Guest,
                    SessionPhase.Running,
                    $"已连接到 {status.Version}，局域网入口为 127.0.0.1:{localPort}。",
                    address.Code,
                    LocalPort: localPort));
                Log.Info($"已验证房主 Minecraft 世界: {status.DisplayName}");
                return;
            }
            catch (Exception exception)
            {
                Log.Warning($"第 {attempt} 次验证房主世界失败: {exception.Message}");
            }
        }

        if (ReferenceEquals(_process, process))
        {
            SetSnapshot(new SessionSnapshot(
                SessionRole.Guest,
                SessionPhase.Running,
                "本地入口已建立，但尚未验证房主世界；请确认联机码和房主端口。",
                address.Code,
                LocalPort: localPort));
        }
    }

    private static async Task EnsureLocalPortIsListeningAsync(int port, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(2));
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeoutSource.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            throw new InvalidOperationException($"本地端口 {port} 没有可连接的 Minecraft 世界。", exception);
        }
    }

    private static int AllocateLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<string> WaitForQuickTunnelHostnameAsync(
        CloudflaredMetricsClient metricsClient,
        Task<int> exitTask,
        Process process,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hostname = await metricsClient.GetQuickTunnelHostnameAsync(cancellationToken).ConfigureAwait(false);
            if (TunnelAddress.TryParse(hostname, out var address))
                return address.Hostname;

            await DelayOrThrowIfExitedAsync(exitTask, process, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WaitForTunnelReadyAsync(
        CloudflaredMetricsClient metricsClient,
        Task<int> exitTask,
        Process process,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await metricsClient.IsReadyAsync(cancellationToken).ConfigureAwait(false))
                return;

            await DelayOrThrowIfExitedAsync(exitTask, process, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WaitForLoopbackListenerAsync(
        int port,
        Task<int> exitTask,
        Process process,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var attemptSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptSource.CancelAfter(TimeSpan.FromMilliseconds(500));
            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port, attemptSource.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (
                exception is SocketException
                || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                await DelayOrThrowIfExitedAsync(exitTask, process, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task DelayOrThrowIfExitedAsync(
        Task<int> exitTask,
        Process process,
        CancellationToken cancellationToken)
    {
        var delayTask = Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        var completed = await Task.WhenAny(exitTask, delayTask).ConfigureAwait(false);
        if (completed == exitTask)
            throw new InvalidOperationException($"cloudflared 在连接建立前退出（代码 {await exitTask.ConfigureAwait(false)}）。");

        await delayTask.ConfigureAwait(false);
        if (process.HasExited)
            throw new InvalidOperationException($"cloudflared 在连接建立前退出（代码 {TryGetExitCode(process)}）。");
    }

    private void ThrowIfActive()
    {
        if (_process is not null || Snapshot.Phase is SessionPhase.Preparing or SessionPhase.Running or SessionPhase.Stopping)
            throw new InvalidOperationException("当前已有联机连接，请先断开。");
    }

    private async Task CleanupInactiveSessionAsync()
    {
        var process = _process;
        _process = null;
        await DisposeBroadcasterAsync().ConfigureAwait(false);
        await StopProcessAsync(process).ConfigureAwait(false);
    }

    private async Task DisposeBroadcasterAsync()
    {
        var broadcaster = _broadcaster;
        _broadcaster = null;
        if (broadcaster is not null)
            await broadcaster.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task StopProcessAsync(Process? process)
    {
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
        {
            // The process already exited or did not acknowledge shutdown in time.
        }
        finally
        {
            process.Dispose();
        }
    }

    private static int TryGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static string FriendlyExceptionMessage(Exception exception)
    {
        if (exception is OperationCanceledException)
            return "操作已取消或等待 cloudflared 超时。";
        return exception.Message;
    }

    private void SetSnapshot(SessionSnapshot snapshot)
    {
        lock (_snapshotLock)
            _snapshot = snapshot;
        SnapshotChanged?.Invoke(snapshot);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Shutdown();
        _processJob.Dispose();
        _operationLock.Dispose();
    }
}
