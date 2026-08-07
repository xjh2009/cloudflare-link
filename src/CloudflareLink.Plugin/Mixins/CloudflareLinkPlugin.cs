using System.Windows;
using System.Windows.Controls;
using PCL;
using PCL.Mixin;
using CloudflareLink.Plugin.Services;
using CloudflareLink.Plugin.UI;

namespace CloudflareLink.Plugin.Mixins;

[Mixin("PCL.PageToolsLeft", Priority = 1000)]
internal static class PageToolsLeftMixin
{
    [Inject(".ctor", At = MixinAt.Return)]
    private static void AttachCloudflareEntry([This] PageToolsLeft page)
    {
        PluginRuntime.Initialize();
        PluginNavigation.Attach(page);
    }

    [Inject("PageGet", At = MixinAt.Head, Cancellable = true)]
    private static void ResolveCloudflarePage(
        [This] PageToolsLeft page,
        [Arg(0)] FormMain.PageSubType? id,
        CallbackInfo<object> callback)
    {
        if ((id ?? page.pageID) == PluginNavigation.CloudflareLinkPage)
            callback.SetReturnValue(PluginRuntime.Page);
    }
}

internal static class PluginRuntime
{
    private static readonly object SyncRoot = new();
    private static bool _initialized;
    private static PageToolsCloudflareLink? _page;

    public static CloudflareSessionService Service { get; private set; } = null!;

    public static PageToolsCloudflareLink Page => _page ??= new PageToolsCloudflareLink();

    public static void Initialize()
    {
        lock (SyncRoot)
        {
            if (_initialized)
                return;

            var dataDirectory = Path.Combine(PCL.Core.App.Paths.Plugins, "data", "xjh2009.cloudflare.link");
            Service = new CloudflareSessionService(dataDirectory);
            if (System.Windows.Application.Current is not null)
                System.Windows.Application.Current.Exit += (_, _) => Service.Dispose();
            _initialized = true;
        }
    }
}

internal static class PluginNavigation
{
    public const FormMain.PageSubType CloudflareLinkPage = (FormMain.PageSubType)41;
    private const string CategoryName = "TextCloudflareLinkCategory";
    private const string ItemName = "ItemCloudflareLink";

    public static void Attach(PageToolsLeft page)
    {
        if (page.FindName(ItemName) is MyListItem)
            return;

        var panel = page.FindName("PanItem") as StackPanel
                    ?? throw new InvalidOperationException("PageToolsLeft.PanItem 不存在。");
        var item = new MyListItem
        {
            Name = ItemName,
            IsScaleAnimationEnabled = false,
            Type = MyListItem.CheckType.RadioBox,
            Tag = ((int)CloudflareLinkPage).ToString(),
            MinPaddingRight = 35,
            Height = 36,
            VerticalAlignment = VerticalAlignment.Top,
            Title = "Cloudflare 中转",
            LogoScale = 0.9,
            SvgIcon = "lucide/network"
        };
        item.Check += (_, _) => page.PageChange(CloudflareLinkPage);

        if (page.FindName("TextGameLinkCategory") is UIElement
            && page.FindName("ItemGameLink") is UIElement existingLobbyItem)
        {
            var existingIndex = panel.Children.IndexOf(existingLobbyItem);
            panel.Children.Insert(existingIndex + 1, item);
            page.RegisterName(ItemName, item);
            return;
        }

        var category = new TextBlock
        {
            Name = CategoryName,
            Text = "联机",
            Margin = new Thickness(13, 5, 5, 3),
            Opacity = 0.6,
            FontSize = 12
        };
        panel.Children.Insert(0, category);
        panel.Children.Insert(1, item);
        page.RegisterName(CategoryName, category);
        page.RegisterName(ItemName, item);
    }
}
