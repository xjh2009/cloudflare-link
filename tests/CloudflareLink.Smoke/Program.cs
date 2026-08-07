using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL;
using PCL.Core.App.Configuration;
using PCL.Core.App.IoC;
using PCL.Core.Logging;
using PCL.Mixin;
using CloudflareLink.Plugin.Infrastructure;
using CloudflareLink.Plugin.Models;
using CloudflareLink.Plugin.Services;
using CloudflareLink.Plugin.UI;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        TestTunnelAddress();
        TestVarInt();
        TestPackageContract();
        TestCloudflaredMetricsClientAsync().GetAwaiter().GetResult();
        TestIntegratedLogging();
        if (args.Contains("--network", StringComparer.OrdinalIgnoreCase))
            RunNetworkSmokeAsync().GetAwaiter().GetResult();
        TestUiAndMixin(GetOptionValue(args, "--screenshots"));
        Console.WriteLine("ALL_SMOKE_TESTS=OK");
    }

    private static async Task RunNetworkSmokeAsync()
    {
        await using var minecraftServer = new FakeMinecraftServer();
        var temporaryRoot = Path.Combine(Path.GetTempPath(), $"cloudflare-link-smoke-{Guid.NewGuid():N}");
        var hostData = Path.Combine(temporaryRoot, "host");
        var guestData = Path.Combine(temporaryRoot, "guest");
        Directory.CreateDirectory(hostData);
        Directory.CreateDirectory(guestData);

        var capturedLogs = new ConcurrentQueue<string>();
        LogHandler logHandler = (level, message, module, exception) =>
        {
            if (module == PluginLog.ModuleName)
                capturedLogs.Enqueue($"[{level}] {message}{(exception is null ? string.Empty : $": {exception.Message}")}");
        };
        LogWrapper.OnLog += logHandler;
        using var hostService = new CloudflareSessionService(hostData);
        using var guestService = new CloudflareSessionService(guestData);
        try
        {
            await hostService.StartHostAsync(minecraftServer.Port);
            var code = hostService.Snapshot.Code ?? throw new InvalidOperationException("Host code was not created.");
            await guestService.StartGuestAsync(code);
            var localPort = guestService.Snapshot.LocalPort ?? throw new InvalidOperationException("Guest local port was not created.");
            MinecraftServerStatus? status = null;
            Exception? lastException = null;
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                try
                {
                    status = await MinecraftStatusClient.QueryAsync("127.0.0.1", localPort, TimeSpan.FromSeconds(15));
                    break;
                }
                catch (Exception exception)
                {
                    lastException = exception;
                    await Task.Delay(TimeSpan.FromSeconds(attempt));
                }
            }

            if (status is null)
            {
                Console.WriteLine("CLOUDFLARE_LOG_BEGIN");
                Console.WriteLine(string.Join(Environment.NewLine, capturedLogs));
                Console.WriteLine("CLOUDFLARE_LOG_END");
                throw new InvalidOperationException("Cloudflare TCP round trip did not become ready.", lastException);
            }
            Assert(status.Version == "CloudflareLinkSmoke", "Cloudflare TCP round trip returned the wrong Minecraft status.");
            Console.WriteLine($"NETWORK_ROUNDTRIP=OK ({code} -> 127.0.0.1:{localPort})");
        }
        finally
        {
            await guestService.StopAsync();
            await hostService.StopAsync();
            LogWrapper.OnLog -= logHandler;
            if (Directory.Exists(temporaryRoot))
                Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    private static void TestTunnelAddress()
    {
        Assert(TunnelAddress.Parse("alpha-beta").Hostname == "alpha-beta.trycloudflare.com", "Short code parsing failed.");
        Assert(TunnelAddress.Parse("https://Alpha-Beta.trycloudflare.com/path").Code == "alpha-beta", "URL parsing failed.");
        Assert(TunnelAddress.Parse("alpha-beta.trycloudflare.com").Code == "alpha-beta", "Hostname parsing failed.");
        Assert(!TunnelAddress.TryParse("bad_host", out _), "Invalid short code was accepted.");
        Console.WriteLine("TUNNEL_ADDRESS=OK");
    }

    private static void TestVarInt()
    {
        foreach (var value in new[] { 0, 1, 127, 128, 25565, int.MaxValue, -1 })
        {
            var encoded = MinecraftProtocol.EncodeVarInt(value);
            var decoded = MinecraftProtocol.DecodeVarInt(encoded, out var bytesRead);
            Assert(decoded == value, $"VarInt round trip failed for {value}.");
            Assert(bytesRead == encoded.Length, "VarInt byte count is wrong.");
        }
        Console.WriteLine("MINECRAFT_VARINT=OK");
    }

    private static void TestPackageContract()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        using var pluginJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "plugin.json")));
        Assert(pluginJson.RootElement.GetProperty("entryAssembly").GetString() == "lib/PCL.CloudflareLinkPlugin.dll", "entryAssembly is invalid.");
        Assert(pluginJson.RootElement.GetProperty("pclCoreVersion").GetString() == "2026.07.1", "pclCoreVersion is invalid.");

        using var mixinJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "mixins", "xjh2009.cloudflare.link.mixins.json")));
        Assert(mixinJson.RootElement.GetProperty("package").GetString() == "CloudflareLink.Plugin.Mixins", "Mixin package is invalid.");
        Console.WriteLine("PACKAGE_CONTRACT=OK");
    }

    private static async Task TestCloudflaredMetricsClientAsync()
    {
        await using var server = new FakeMetricsServer("metrics-smoke.trycloudflare.com");
        using var client = new CloudflaredMetricsClient(server.Port);
        var hostname = await client.GetQuickTunnelHostnameAsync(CancellationToken.None);
        Assert(hostname == "metrics-smoke.trycloudflare.com", "Quick Tunnel metrics hostname parsing failed.");
        Assert(await client.IsReadyAsync(CancellationToken.None), "Quick Tunnel readiness endpoint failed.");
        Console.WriteLine("CLOUDFLARED_METRICS_API=OK");
    }

    private static void TestIntegratedLogging()
    {
        LogLevel? receivedLevel = null;
        string? receivedMessage = null;
        string? receivedModule = null;
        LogHandler handler = (level, message, module, _) =>
        {
            if (module != PluginLog.ModuleName)
                return;
            receivedLevel = level;
            receivedMessage = message;
            receivedModule = module;
        };

        LogWrapper.OnLog += handler;
        try
        {
            new PluginLog().Info("integrated-log-smoke");
        }
        finally
        {
            LogWrapper.OnLog -= handler;
        }

        Assert(receivedLevel == LogLevel.Info, "Integrated log level is invalid.");
        Assert(receivedModule == PluginLog.ModuleName, "Integrated log module is invalid.");
        Assert(receivedMessage == "integrated-log-smoke", "Integrated log message is invalid.");
        Console.WriteLine("PCL_INTEGRATED_LOGGING=OK");
    }

    private static void TestUiAndMixin(string? screenshotDirectory)
    {
        Environment.SetEnvironmentVariable(
            "windir",
            Environment.GetEnvironmentVariable("windir")
                ?? Environment.GetEnvironmentVariable("SystemRoot")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        typeof(System.Windows.Application)
            .GetField("_resourceAssembly", BindingFlags.Static | BindingFlags.NonPublic)!
            .SetValue(null, typeof(PCL.Application).Assembly);
        var application = System.Windows.Application.Current as PCL.Application ?? new PCL.Application();
        application.InitializeComponent();
        var configService = (ILifecycleService)Activator.CreateInstance(typeof(ConfigService), nonPublic: true)!;
        configService.StartAsync().GetAwaiter().GetResult();
        Assert(ConfigService.IsInitialized, "Nex ConfigService did not initialize.");
        try
        {
            var page = new PageToolsCloudflareLink();
            Assert(page.FindName("TextGuestCode") is MyTextBox, "Guest code input is missing.");
            Assert(page.FindName("ComboWorldList") is MyComboBox, "Minecraft world selector is missing.");
            Assert(page.FindName("BtnJoin") is MyButton, "Join action is missing.");
            Assert(page.FindName("BtnCreate") is MyButton, "Create action is missing.");
            Assert(page.FindName("PanActive") is StackPanel, "Active session panel is missing.");
            Assert(page.FindName("BtnActiveCopy") is MyIconTextButton, "Active copy action is missing.");
            Assert(page.FindName("LabSessionStatus") is TextBlock, "Session status text is missing.");
            Assert(page.FindName("IconSessionStatus") is PCL.Core.UI.Controls.SvgIcon.SvgIcon, "Session status icon is missing.");

            var toolsLeft = new PageToolsLeft();
            var pluginAssembly = typeof(PageToolsCloudflareLink).Assembly;
            var navigationType = pluginAssembly.GetType("CloudflareLink.Plugin.Mixins.PluginNavigation")
                                 ?? throw new InvalidOperationException("PluginNavigation is missing.");
            navigationType.GetMethod("Attach", BindingFlags.Static | BindingFlags.Public)!.Invoke(null, [toolsLeft]);
            var panel = (StackPanel)toolsLeft.FindName("PanItem");
            Assert(panel.Children[0] is TextBlock { Text: "联机" }, "Injected category is not first.");
            var item = panel.Children[1] as MyListItem;
            Assert(item is { Title: "Cloudflare 中转", SvgIcon: "lucide/network" }, "Injected item is invalid.");
            var iconLoader = typeof(PCL.Core.UI.Controls.SvgIcon.SvgIconLoader)
                .GetMethod("Load", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("SvgIconLoader.Load is missing.");
            Assert(iconLoader.Invoke(null, [item!.SvgIcon, null]) is not null, "Navigation SVG resource is missing.");

            var mixinType = pluginAssembly.GetType("CloudflareLink.Plugin.Mixins.PageToolsLeftMixin")
                            ?? throw new InvalidOperationException("PageToolsLeftMixin is missing.");
            Assert(mixinType.GetCustomAttribute<MixinAttribute>()?.TargetName == "PCL.PageToolsLeft", "Mixin target is invalid.");

            if (!string.IsNullOrWhiteSpace(screenshotDirectory))
                CaptureUiScreenshots(page, screenshotDirectory);
        }
        finally
        {
            application.Shutdown();
        }
        Console.WriteLine("UI_AND_MIXIN=OK");
    }

    private static void CaptureUiScreenshots(PageToolsCloudflareLink page, string screenshotDirectory)
    {
        Directory.CreateDirectory(screenshotDirectory);
        var worldList = (MyComboBox)page.FindName("ComboWorldList");
        worldList.Items.Add("25565 · Minecraft 1.21.8 · 1/8");
        worldList.SelectedIndex = 0;
        worldList.IsEnabled = true;
        ArrangeForScreenshot(page);
        SaveElementScreenshot(page, Path.Combine(screenshotDirectory, "cloudflare-link-select.png"));

        var refreshSnapshot = typeof(PageToolsCloudflareLink)
            .GetMethod("RefreshSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PageToolsCloudflareLink.RefreshSnapshot is missing.");
        refreshSnapshot.Invoke(page,
        [
            new SessionSnapshot(
                SessionRole.Host,
                SessionPhase.Running,
                "临时隧道已连接，正在转发本地端口 25565。",
                "sample-cloudflare-code",
                HostPort: 25565)
        ]);
        ArrangeForScreenshot(page);
        SaveElementScreenshot(page, Path.Combine(screenshotDirectory, "cloudflare-link-active.png"));
        Console.WriteLine($"UI_SCREENSHOTS={Path.GetFullPath(screenshotDirectory)}");
    }

    private static void ArrangeForScreenshot(FrameworkElement element)
    {
        var size = new Size(920, 720);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    private static void SaveElementScreenshot(FrameworkElement element, string path)
    {
        var width = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static string? GetOptionValue(IReadOnlyList<string> args, string option)
    {
        for (var index = 0; index < args.Count - 1; index++)
        {
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        }

        return null;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class FakeMetricsServer : IAsyncDisposable
    {
        private readonly string _hostname;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _acceptTask;

        public FakeMetricsServer(string hostname)
        {
            _hostname = hostname;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = AcceptLoopAsync(_cancellation.Token);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                    _ = HandleClientAsync(client, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                using var requestBuffer = new MemoryStream();
                var singleByte = new byte[1];
                while (requestBuffer.Length < 8192)
                {
                    var read = await stream.ReadAsync(singleByte, cancellationToken);
                    if (read == 0)
                        return;
                    requestBuffer.WriteByte(singleByte[0]);
                    if (requestBuffer.Length >= 4)
                    {
                        var bytes = requestBuffer.GetBuffer();
                        var length = (int)requestBuffer.Length;
                        if (bytes[length - 4] == '\r' && bytes[length - 3] == '\n'
                            && bytes[length - 2] == '\r' && bytes[length - 1] == '\n')
                            break;
                    }
                }

                var request = Encoding.ASCII.GetString(requestBuffer.ToArray());
                var path = request.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
                var body = path == "/quicktunnel"
                    ? $"{{\"hostname\":\"{_hostname}\"}}"
                    : string.Empty;
                var bodyBytes = Encoding.UTF8.GetBytes(body);
                var headers = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, cancellationToken);
                await stream.WriteAsync(bodyBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cancellation.Cancel();
            _listener.Stop();
            try
            {
                await _acceptTask;
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            _cancellation.Dispose();
        }
    }

    private sealed class FakeMinecraftServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _acceptTask;

        public FakeMinecraftServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = AcceptLoopAsync(_cancellation.Token);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                    _ = HandleClientAsync(client, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private static async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var input = new byte[1024];
                var read = await stream.ReadAsync(input, cancellationToken);
                if (read == 0)
                    return;

                const string json = "{\"version\":{\"name\":\"CloudflareLinkSmoke\",\"protocol\":760},\"players\":{\"max\":8,\"online\":1},\"description\":{\"text\":\"Smoke\"}}";
                var jsonBytes = Encoding.UTF8.GetBytes(json);
                using var payload = new MemoryStream();
                MinecraftProtocol.WriteVarInt(payload, 0);
                MinecraftProtocol.WriteVarInt(payload, jsonBytes.Length);
                payload.Write(jsonBytes);
                var payloadBytes = payload.ToArray();
                var packetLength = MinecraftProtocol.EncodeVarInt(payloadBytes.Length);
                await stream.WriteAsync(packetLength, cancellationToken);
                await stream.WriteAsync(payloadBytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cancellation.Cancel();
            _listener.Stop();
            try
            {
                await _acceptTask;
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            _cancellation.Dispose();
        }
    }
}
