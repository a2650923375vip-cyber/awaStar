using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

/// <summary>
/// 一个标签页的全部状态。TabView 只负责"把 Host 挂上去/摘下来"，
/// 真正的浏览器实例与状态都留在这个对象里，切换标签不会重建。
/// </summary>
internal sealed class BrowserTab
{
    private static int _nextId;

    /// <summary>进程内唯一编号，供探针/灵动岛记账用。</summary>
    public int Id { get; } = System.Threading.Interlocked.Increment(ref _nextId);

    /// <summary>所属标签页组的 Id；null 表示不在任何组里。</summary>
    public string? GroupId { get; set; }

    public BrowserTab()
    {
        View = new WebView2
        {
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
        };

        Host = new Grid();
        Host.Children.Add(View);

        HeaderText = new TextBlock
        {
            Text = "新标签页",
            TextTrimming = Microsoft.UI.Xaml.TextTrimming.CharacterEllipsis,
            MaxWidth = 190,
        };
    }

    /// <summary>标签内容根元素，交给 TabViewItem.Content。</summary>
    public Grid Host { get; }

    /// <summary>本标签独占的 WebView2 控件，全程不销毁、不重建。</summary>
    public WebView2 View { get; }

    /// <summary>标签标题控件（直接复用，避免每次改标题重建 Header）。</summary>
    public TextBlock HeaderText { get; }

    public TabViewItem Item { get; set; } = null!;

    /// <summary>CoreWebView2 在 EnsureCoreWebView2Async 之后才有值。</summary>
    public CoreWebView2? Core { get; set; }

    /// <summary>初始化还没完成时用户就要求跳转，先存这里。</summary>
    public string? PendingUrl { get; set; }

    public string Title { get; set; } = "新标签页";

    public string Address { get; set; } = string.Empty;

    public bool IsLoading { get; set; }

    /// <summary>
    /// 无痕标签：跑在单独的 OTR profile 上（cookie/缓存只落内存），
    /// 而且我们自己的历史、密码库、会话快照都不接收它的写入。
    /// </summary>
    public bool IsInPrivate { get; set; }

    /// <summary>已加载过的 favicon 对应的 URL，用于去重。</summary>
    public string? FaviconUrl { get; set; }

    /// <summary>本标签是否静音（对应 CoreWebView2.IsMuted）。</summary>
    public bool Muted { get; set; }

    /// <summary>当前标签的缩放百分比（100 = 原始大小）。</summary>
    public int ZoomPercent { get; set; } = 100;

    /// <summary>原生 ZoomFactor 不可用时，用 CSS zoom 兜底；导航后需要重新套用。</summary>
    public bool ZoomUsesFallback { get; set; }

    /// <summary>下一次导航失败不要弹错误页（比如我们主动取消了外部协议跳转）。</summary>
    public bool SuppressNavError { get; set; }

    /// <summary>下载触发的中断不算网络错误，在这个时间点之前忽略错误页（UTC）。</summary>
    public DateTime SuppressNetworkErrorUntil { get; set; }

    /// <summary>最近一次拿到的 favicon，取消静音时用来还原图标。</summary>
    public ImageSource? LastFavicon { get; set; }

    /// <summary>
    /// 当前标签正在显示我们自己的错误页时，这里存着"用户真正想去的 URL"。
    /// 为 null 表示正常页面；地址栏用 Address 显示它，重新加载/重试也导航回它。
    /// </summary>
    public string? ErrorUrl { get; set; }

    public bool IsReady => Core is not null;

    // ── 以下方法都必须在 UI 线程上调用 ──

    public void SetTitle(string? title)
    {
        Title = string.IsNullOrWhiteSpace(title) ? "新标签页" : title;
        HeaderText.Text = Title;
    }

    public void SetFavicon(ImageSource source)
    {
        LastFavicon = source;
        Item.IconSource = new ImageIconSource { ImageSource = source };
    }

    public void ResetFavicon()
    {
        Item.IconSource = new SymbolIconSource { Symbol = Symbol.Globe };
    }

    /// <summary>静音时把图标换成喇叭斜杠，取消静音还原 favicon。</summary>
    public void ApplyMuteLook()
    {
        if (Muted)
        {
            Item.IconSource = new FontIconSource { Glyph = "\uE74F", FontSize = 12 };
        }
        else if (LastFavicon is not null)
        {
            Item.IconSource = new ImageIconSource { ImageSource = LastFavicon };
        }
        else
        {
            ResetFavicon();
        }
    }

    /// <summary>无痕标签的固定外观：锁形图标 + 悬停说明。</summary>
    public void ApplyPrivateLook()
    {
        Item.IconSource = new FontIconSource { Glyph = "\uE72E", FontSize = 12 };
        ToolTipService.SetToolTip(HeaderText, "无痕标签：不写历史、不存密码、不进会话恢复");
    }
}
