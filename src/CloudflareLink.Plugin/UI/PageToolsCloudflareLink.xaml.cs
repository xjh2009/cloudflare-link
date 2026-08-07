using System.Windows;
using System.Windows.Input;
using PCL;
using CloudflareLink.Plugin.Mixins;
using CloudflareLink.Plugin.Models;
using CloudflareLink.Plugin.Services;

namespace CloudflareLink.Plugin.UI;

public partial class PageToolsCloudflareLink : MyPageRight
{
    private bool _subscribed;
    private bool _worldsLoaded;
    private bool _refreshingWorlds;

    public PageToolsCloudflareLink()
    {
        InitializeComponent();
        BtnJoin.Click += BtnJoin_Click;
        BtnPasteCode.Click += BtnPasteCode_Click;
        BtnClearCode.Click += (_, _) => TextGuestCode.Text = string.Empty;
        BtnCreate.Click += BtnCreate_Click;
        BtnRefreshWorlds.Click += BtnRefreshWorlds_Click;
        BtnManualPort.Click += BtnManualPort_Click;
        BtnActiveCopy.Click += BtnActiveCopy_Click;
        BtnActiveStop.Click += BtnActiveStop_Click;
        Loaded += Page_Loaded;
        Unloaded += (_, _) => Unsubscribe();
    }

    private CloudflareSessionService Service => PluginRuntime.Service;

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        Subscribe();
        if (!_worldsLoaded && Service.Snapshot.Phase == SessionPhase.Stopped)
            await RefreshLocalWorldsAsync();
    }

    private void Subscribe()
    {
        if (_subscribed)
            return;

        _subscribed = true;
        Service.SnapshotChanged += OnSnapshotChanged;
        RefreshSnapshot(Service.Snapshot);
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
            return;

        _subscribed = false;
        Service.SnapshotChanged -= OnSnapshotChanged;
    }

    private async void BtnRefreshWorlds_Click(object sender, MouseButtonEventArgs e)
    {
        await RefreshLocalWorldsAsync();
    }

    private async Task RefreshLocalWorldsAsync()
    {
        if (_refreshingWorlds)
            return;

        _refreshingWorlds = true;
        BtnRefreshWorlds.IsEnabled = false;
        BtnCreate.IsEnabled = false;
        ComboWorldList.IsEnabled = false;
        ComboWorldList.Items.Clear();
        ComboWorldList.Items.Add("正在检测 Minecraft 世界...");
        ComboWorldList.SelectedIndex = 0;
        try
        {
            var worlds = await MinecraftServerDetector.FindAsync();
            ComboWorldList.Items.Clear();
            foreach (var world in worlds)
                ComboWorldList.Items.Add(new WorldChoice(world.Port, world.DisplayName));

            if (worlds.Count == 0)
            {
                ComboWorldList.Items.Add("未检测到已开放的世界");
                ComboWorldList.SelectedIndex = 0;
                ComboWorldList.IsEnabled = false;
            }
            else
            {
                ComboWorldList.SelectedIndex = 0;
                ComboWorldList.IsEnabled = true;
            }

            _worldsLoaded = true;
            Service.Log.Info($"本地 Minecraft 世界检测完成，共发现 {worlds.Count} 个世界。");
        }
        catch (Exception exception)
        {
            ComboWorldList.Items.Clear();
            ComboWorldList.Items.Add("检测失败，请手动输入端口");
            ComboWorldList.SelectedIndex = 0;
            Service.Log.Error("检测本地 Minecraft 世界失败", exception);
            HintService.Hint("自动检测 Minecraft 世界失败，请手动输入端口。", HintType.Error);
        }
        finally
        {
            _refreshingWorlds = false;
            BtnRefreshWorlds.IsEnabled = Service.Snapshot.Phase == SessionPhase.Stopped;
            BtnCreate.IsEnabled = Service.Snapshot.Phase == SessionPhase.Stopped;
        }
    }

    private async void BtnCreate_Click(object sender, MouseButtonEventArgs e)
    {
        if (ComboWorldList.SelectedItem is not WorldChoice world)
        {
            await StartHostFromManualPortAsync();
            return;
        }

        await StartHostAsync(world.Port);
    }

    private async void BtnManualPort_Click(object sender, MouseButtonEventArgs e)
    {
        await StartHostFromManualPortAsync();
    }

    private async Task StartHostFromManualPortAsync()
    {
        var defaultPort = ComboWorldList.SelectedItem is WorldChoice world ? world.Port.ToString() : "25565";
        var input = ModMain.MyMsgBoxInput(
            "手动输入端口",
            "请输入 Minecraft 对局域网开放后显示的端口。",
            defaultPort,
            hintText: "1 - 65535");
        if (string.IsNullOrWhiteSpace(input))
            return;

        if (!int.TryParse(input.Trim(), out var port) || port is <= 0 or > 65535)
        {
            HintService.Hint("请输入 1 到 65535 之间的 Minecraft 端口。", HintType.Error);
            return;
        }

        await StartHostAsync(port);
    }

    private async Task StartHostAsync(int port)
    {
        try
        {
            await Service.StartHostAsync(port);
            HintService.Hint("联机已创建，联机码已就绪。", HintType.Success);
        }
        catch (Exception exception)
        {
            HintService.Hint($"创建联机失败：{exception.Message}", HintType.Error);
        }
    }

    private async void BtnJoin_Click(object sender, MouseButtonEventArgs e)
    {
        try
        {
            await Service.StartGuestAsync(TextGuestCode.Text);
            HintService.Hint("已加入联机，本地入口已广播到 Minecraft。", HintType.Success);
        }
        catch (Exception exception)
        {
            HintService.Hint($"加入联机失败：{exception.Message}", HintType.Error);
        }
    }

    private async void BtnPasteCode_Click(object sender, MouseButtonEventArgs e)
    {
        Exception? lastException = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                var text = Clipboard.GetText().Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    HintService.Hint("剪贴板中没有可用的联机码。", HintType.Warning);
                    return;
                }

                TextGuestCode.Text = text;
                HintService.Hint("已粘贴联机码。", HintType.Success);
                return;
            }
            catch (Exception exception)
            {
                lastException = exception;
                if (attempt < 5)
                    await Task.Delay(50 * (attempt + 1));
            }
        }

        Service.Log.Error("读取剪贴板失败", lastException);
        HintService.Hint("剪贴板正被其他程序占用，请稍后重试。", HintType.Error);
    }

    private async void BtnActiveCopy_Click(object sender, ModBase.RouteEventArgs e)
    {
        var snapshot = Service.Snapshot;
        string? text = null;
        if (snapshot.Role == SessionRole.Host && !string.IsNullOrWhiteSpace(snapshot.Code))
            text = snapshot.Code;
        else if (snapshot.Role == SessionRole.Guest && snapshot.LocalPort is { } port)
            text = $"127.0.0.1:{port}";

        if (string.IsNullOrWhiteSpace(text))
        {
            HintService.Hint("当前没有可复制的联机信息。", HintType.Warning);
            return;
        }

        await CopyToClipboardAsync(text);
    }

    private async void BtnActiveStop_Click(object sender, ModBase.RouteEventArgs e)
    {
        try
        {
            await Service.StopAsync();
            HintService.Hint("联机已断开。", HintType.Success);
        }
        catch (Exception exception)
        {
            HintService.Hint($"断开联机失败：{exception.Message}", HintType.Error);
        }
    }

    private async Task CopyToClipboardAsync(string text)
    {
        Exception? lastException = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                HintService.Hint("联机信息已复制。", HintType.Success);
                return;
            }
            catch (Exception exception)
            {
                lastException = exception;
                if (attempt < 5)
                    await Task.Delay(50 * (attempt + 1));
            }
        }

        Service.Log.Error("复制联机信息失败", lastException);
        HintService.Hint("剪贴板正被其他程序占用，请稍后重试。", HintType.Error);
    }

    private void OnSnapshotChanged(SessionSnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() => RefreshSnapshot(snapshot));
    }

    private void RefreshSnapshot(SessionSnapshot snapshot)
    {
        LabSessionStatus.Text = snapshot.Message;
        IconSessionStatus.Icon = snapshot.Phase switch
        {
            SessionPhase.Error => "lucide/circle-alert",
            SessionPhase.Preparing or SessionPhase.Stopping => "lucide/loader-circle",
            SessionPhase.Running => "lucide/circle-check",
            _ => "lucide/circle-dot"
        };

        var stopped = snapshot.Phase == SessionPhase.Stopped;
        var active = snapshot.Role != SessionRole.None && !stopped;
        PanSelect.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        PanActive.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        BtnJoin.IsEnabled = stopped;
        BtnPasteCode.IsEnabled = stopped;
        BtnClearCode.IsEnabled = stopped;
        TextGuestCode.IsEnabled = stopped;
        BtnCreate.IsEnabled = stopped && !_refreshingWorlds;
        BtnRefreshWorlds.IsEnabled = stopped && !_refreshingWorlds;
        BtnManualPort.IsEnabled = stopped;
        ComboWorldList.IsEnabled = stopped && !_refreshingWorlds && ComboWorldList.Items.OfType<WorldChoice>().Any();

        if (!active)
            return;

        var isHost = snapshot.Role == SessionRole.Host;
        CardActive.Title = isHost ? "已创建联机" : "已加入联机";
        LabActiveRole.Text = isHost ? "房主 · Cloudflare 临时隧道" : "加入者 · 本地 Minecraft 入口";
        LabActiveEndpoint.Text = isHost
            ? snapshot.Code ?? "正在申请联机码..."
            : snapshot.LocalPort is { } localPort ? $"127.0.0.1:{localPort}" : "正在建立本地入口...";
        LabActiveMinecraft.Text = isHost
            ? snapshot.HostPort is { } hostPort ? $"Minecraft 端口 {hostPort}" : "正在检测 Minecraft 端口..."
            : "已广播到 Minecraft 局域网服务器列表";
        LabActiveState.Text = snapshot.Message;
        BtnActiveCopy.Text = isHost ? "复制联机码" : "复制本地地址";
        BtnActiveCopy.IsEnabled = isHost ? !string.IsNullOrWhiteSpace(snapshot.Code) : snapshot.LocalPort is not null;
        BtnActiveStop.IsEnabled = snapshot.Phase is SessionPhase.Running or SessionPhase.Error;
    }

    private sealed record WorldChoice(int Port, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }
}
