using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace MiniBrowser;

/// <summary>
/// 灵动岛：一个浮在网页顶部的胶囊，用来显示"正在发生"的即时状态。
///
/// 现在接了四类：
///   1. 下载（环形进度 + 百分比，完成后打勾）
///   2. 当前标签静音
///   3. 网页请求唤起外部应用（QQ / 微信 / mailto 之类）
///   4. 通用提示（扩展安装等预留）
///
/// 原则：只报"有时效"的状态，历史记录仍然去各自的中心看。
/// </summary>
public sealed partial class MainWindow
{
    private enum IslandKind { None, Download, Muted, External, Info, Music, Zoom }

    // ── 音乐岛状态 ───────────────────────────────────────────────
    private BrowserTab? _musicTab;             // 正在放音乐的那个标签
    private bool _musicPlaying;
    private string _musicTitle = "";
    private string _musicArtist = "";
    private string _musicKey = "";             // 用来判断"换歌了"
    private bool _musicDismissed;              // 用户手动关掉后，本首歌不再自己弹
    private bool _specReal;                    // 网页那边给的是真频谱
    private readonly double[] _specTarget = new double[6];
    private LoopbackSpectrum? _loopback;       // 系统回环采集（页面拿不到 PCM 时用）
    private readonly float[] _loopbackArr = new float[6];
    private readonly double[] _specLevel = new double[6];
    private double _specPhase;
    private DispatcherQueueTimer? _specTimer;
    private Rectangle[]? _specBars;

    private IslandKind _islandKind = IslandKind.None;
    private bool _islandExpanded;
    private DispatcherQueueTimer? _islandHideTimer;
    private DispatcherQueueTimer? _islandAnim;
    private Vector3KeyFrameAnimation? _islandScaleAnim;
    private Vector3KeyFrameAnimation? _islandTranslateAnim;
    private ScalarKeyFrameAnimation? _islandOpacityAnim;
    private bool _islandAnimRunning;
    private double _islandAnimFromOpacity, _islandAnimToOpacity;
    private double _islandAnimFromY, _islandAnimToY;
    private DateTime _islandAnimStart;
    private int _islandAnimMs = 200;

    // 外部应用唤起的当前请求（允许按钮用）
    private string? _islandExternalUri;

    private bool IslandEnabled => BrowserStore.Settings.ShowIsland;

    /// <summary>音乐灵动岛是实验功能：必须先在设置里打开「测试功能」总开关 + 音乐子开关。</summary>
    private bool MusicIslandEnabled
        => IslandEnabled
           && BrowserStore.Settings.LabEnabled
           && BrowserStore.Settings.LabMusicIsland;

    /// <summary>按设置摆放灵动岛：悬浮 / 标题栏 / 工具栏下方。</summary>
    private void ApplyIslandSettings()
    {
        if (IslandHost is null)
        {
            return;
        }

        var pos = (BrowserStore.Settings.IslandPosition ?? "float").Trim().ToLowerInvariant();
        switch (pos)
        {
            case "titlebar":
                Grid.SetRow(IslandHost, 0);
                IslandHost.HorizontalAlignment = HorizontalAlignment.Center;
                IslandHost.VerticalAlignment = VerticalAlignment.Center;
                IslandHost.Margin = new Thickness(0);
                IslandBorder.CornerRadius = new CornerRadius(13);
                IslandBorder.Padding = new Thickness(9, 3, 9, 3);
                break;

            case "toolbar":
                Grid.SetRow(IslandHost, 1);
                IslandHost.HorizontalAlignment = HorizontalAlignment.Right;
                IslandHost.VerticalAlignment = VerticalAlignment.Top;
                IslandHost.Margin = new Thickness(0, 96, 18, 0);
                IslandBorder.CornerRadius = new CornerRadius(16);
                IslandBorder.Padding = new Thickness(10, 7, 10, 7);
                break;

            default: // float
                Grid.SetRow(IslandHost, 1);
                IslandHost.HorizontalAlignment = HorizontalAlignment.Center;
                IslandHost.VerticalAlignment = VerticalAlignment.Top;
                IslandHost.Margin = new Thickness(0, 10, 0, 0);
                IslandBorder.CornerRadius = new CornerRadius(16);
                IslandBorder.Padding = new Thickness(10, 7, 10, 7);
                break;
        }

        if (!IslandEnabled)
        {
            HideIsland();
        }
    }

    // ── 对外：下载 ────────────────────────────────────────────────

    /// <summary>
    /// 下载播报：单个显示文件名，多个显示「N 个文件正在下载」+ 总进度。
    /// 只在数量/总百分比变化时重绘，避免事件风暴导致岛闪烁。
    /// </summary>
    private void IslandRefreshDownloads()
    {
        if (!IslandEnabled)
        {
            return;
        }

        // 外部协议提示正在等用户确认时，别被下载刷新顶掉
        if (_islandKind == IslandKind.External && _islandStickyExternal)
        {
            return;
        }

        var running = _downloads.Where(d => d.Status == DownloadStatus.InProgress).ToList();
        if (running.Count == 0)
        {
            if (_islandKind == IslandKind.Download)
            {
                _islandDownloadActive = false;
                HideIsland();
            }

            return;
        }

        long recv = running.Sum(d => Math.Max(0, d.ReceivedBytes));
        long total = running.Sum(d => Math.Max(0, d.TotalBytes));
        var pct = total > 0 ? (int)Math.Round(recv * 100.0 / total) : -1;

        var sig = running.Count + "|" + pct;
        if (_islandKind == IslandKind.Download && sig == _islandLastSig)
        {
            return;
        }

        _islandLastSig = sig;
        _islandExternalUri = null;
        _islandKind = IslandKind.Download;
        _islandDownloadActive = true;

        IslandRingHost.Visibility = Visibility.Visible;
        IslandIcon.Visibility = Visibility.Collapsed;
        IslandRing.IsIndeterminate = pct < 0;
        IslandRing.Value = pct < 0 ? 0 : Math.Clamp(pct, 0, 100);
        IslandPct.Text = pct < 0 ? string.Empty : pct.ToString();

        string head;
        string sub;
        if (running.Count == 1)
        {
            var one = running[0];
            head = (one.IsPaused ? "已暂停 " : "正在下载 ") + Trim(one.FileName, 26);
            sub = pct < 0
                ? "大小未知"
                : FormatBytes(one.ReceivedBytes) + " / " + FormatBytes(one.TotalBytes);
        }
        else
        {
            head = running.Count + " 个文件正在下载";
            sub = pct < 0
                ? "总进度计算中"
                : "总 " + FormatBytes(recv) + " / " + FormatBytes(total);
        }

        SetIslandText(head, sub, subtitleVisible: _islandExpanded || running.Count > 1);
        IslandActions.Visibility = Visibility.Collapsed;
        ShowIsland();
    }

    // 最近开始下载的 URL（用来识别"下载把导航中断了"这种情况）
    private static readonly Dictionary<string, DateTime> _recentDownloads = new();

    private static void NoteRecentDownload(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return;
        }

        lock (_recentDownloads)
        {
            _recentDownloads[uri] = DateTime.UtcNow;
            if (_recentDownloads.Count > 32)
            {
                foreach (var stale in new List<string>(_recentDownloads.Keys))
                {
                    if (DateTime.UtcNow - _recentDownloads[stale] > TimeSpan.FromMinutes(3))
                    {
                        _recentDownloads.Remove(stale);
                    }
                }
            }
        }
    }

    private static bool IsRecentlyDownloaded(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        lock (_recentDownloads)
        {
            foreach (var kv in _recentDownloads)
            {
                if (DateTime.UtcNow - kv.Value > TimeSpan.FromSeconds(8))
                {
                    continue;
                }

                if (string.Equals(kv.Key, url, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // 有些下载地址带查询串，退一步比 host+path
                if (Uri.TryCreate(kv.Key, UriKind.Absolute, out var a) &&
                    Uri.TryCreate(url, UriKind.Absolute, out var b) &&
                    string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.AbsolutePath, b.AbsolutePath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private string _islandLastSig = string.Empty;
    private bool _islandDownloadActive;
    private bool _islandStickyExternal;

    // 最短可见时间：防止任何"刚显示就被别的逻辑关掉"导致一闪而过
    private DateTime _islandShownAt = DateTime.MinValue;
    private const int IslandMinVisibleMs = 900;
    private BrowserTab? _islandMutedTab;
    /// <summary>下载完成：打勾 + 「下载完成」，几秒后自动收起。</summary>
    private void IslandDownloadCompleted(DownloadItem item)
    {
        _islandDownloadActive = false;
        if (!IslandEnabled)
        {
            return;
        }

        _islandExternalUri = null;
        _islandKind = IslandKind.Info;

        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE73E";           // CheckMark
        IslandIcon.Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];

        SetIslandText(
            "下载完成",
            Trim(item.FileName, 26) + " · " + FormatBytes(item.TotalBytes),
            subtitleVisible: true);

        BuildIslandActions(("打开", () => OpenDownloadFile(item)),
                           ("打开文件夹", () => OpenFolder_Click(this, new RoutedEventArgs())));
        _islandRecent = item;
        ShowIsland();
        ScheduleIslandHide();
    }

    private DownloadItem? _islandRecent;

    /// <summary>下载被取消/失败：一句话提示。</summary>
    private void IslandDownloadStopped(DownloadItem item, string reason)
    {
        _islandDownloadActive = false;
        if (!IslandEnabled)
        {
            return;
        }

        _islandKind = IslandKind.Info;
        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE7BA";           // Warning
        IslandIcon.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        SetIslandText(reason, Trim(item.FileName, 26), subtitleVisible: true);
        IslandActions.Visibility = Visibility.Collapsed;
        ShowIsland();
        ScheduleIslandHide();
    }

    // ── 对外：静音 / 外部应用 ────────────────────────────────────

    /// <summary>当前标签静音状态变化时同步。（有下载任务在跑时不抢）</summary>
    /// <param name="userAction">true = 用户主动按的静音/取消静音，会播"已取消静音"的提示。</param>
    private void IslandSyncMuted(bool userAction = false)
    {
        if (!IslandEnabled)
        {
            return;
        }

        var muted = _active?.Muted == true;

        // 原则：岛上只显示"当前任务"，被动同步不许把别人的任务顶掉。
        // 只有用户亲手按静音/取消静音（userAction）才允许抢占。
        if (!userAction && IslandHost.Visibility == Visibility.Visible
            && _islandKind != IslandKind.Muted)
        {
            return;
        }

        if (_islandDownloadActive && _islandKind == IslandKind.Download)
        {
            return;
        }

        if (!muted)
        {
            // 用户主动解除静音：给一条"已取消静音"的反馈，而不是直接消失
            if (userAction)
            {
                _islandMutedTab = null;
                IslandShowUnmuted();
                return;
            }

            // 被动刷新（切标签等）：只有"正在提示的那个标签"才算数，别把提示打断
            if (_islandKind == IslandKind.Muted && ReferenceEquals(_islandMutedTab, _active))
            {
                _islandMutedTab = null;
                HideIsland();
            }
            return;
        }

        // 先记住"现在是不是已经在提示同一条静音"，用于决定要不要重播动画
        var alreadyMutedToast = _islandKind == IslandKind.Muted
                                && IslandHost.Visibility == Visibility.Visible
                                && ReferenceEquals(_islandMutedTab, _active);

        _islandKind = IslandKind.Muted;
        _islandMutedTab = _active;
        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE74F";           // 喇叭斜杠
        IslandIcon.Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        SetIslandText("当前标签已静音", "按 Ctrl+M 或者点标签上的喇叭恢复", subtitleVisible: true);

        BuildIslandActions(("取消静音", () =>
        {
            ToggleMute(_active);
        }));

        // 已经在显示同一条静音提示就只续时，最多给一次轻微"收缩"反馈，不重播整个展开
        if (alreadyMutedToast)
        {
            IslandPulse();
            ScheduleIslandHide(6);
            return;
        }

        ShowIsland();
        ScheduleIslandHide(6);
    }

    /// <summary>取消静音后的反馈：和静音提示同一个位置，2.2s 自动收。</summary>
    private void IslandShowUnmuted()
    {
        if (!IslandEnabled)
        {
            return;
        }

        var already = _islandKind == IslandKind.Info
                      && IslandHost.Visibility == Visibility.Visible;

        _islandKind = IslandKind.Info;
        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE767";           // 喇叭（有声）
        IslandIcon.Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
        SetIslandText("已取消静音", "这个标签可以重新出声了", subtitleVisible: true);
        IslandActions.Visibility = Visibility.Collapsed;

        if (already)
        {
            IslandPulse();
        }
        else
        {
            ShowIsland();
        }

        ScheduleIslandHide(2.2);
    }

    /// <summary>网页请求唤起外部应用（如 qq / weixin / mailto）。</summary>
    private void IslandShowExternal(string uri, bool userInitiated, string pageHost = "")
    {
        if (!IslandEnabled)
        {
            return;
        }

        _islandKind = IslandKind.External;
        _islandExternalUri = uri;

        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE8A7";           // OpenInNewWindow
        IslandIcon.Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];

        // 授权与提示都按"页面站点"来（Edge 的行为），拿不到才退回 scheme
        var host = string.IsNullOrWhiteSpace(pageHost) ? ExternalHostOf(uri) : pageHost;
        if (BrowserStore.Settings.ExternalAllowedHosts is null)
        {
            BrowserStore.Settings.ExternalAllowedHosts = new();
        }

        var allowed = !string.IsNullOrWhiteSpace(host)
                      && BrowserStore.Settings.ExternalAllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

        // 站点已被"始终允许"：跟 Edge 一样直接打开，不再打扰
        if (allowed)
        {
            _ = LaunchExternalAsync(uri, rememberHost: null);
            return;
        }

        _islandStickyExternal = true;
        SetIslandText(
            "此站点正在尝试打开 " + AppNameOf(uri),
            (string.IsNullOrWhiteSpace(host) ? uri : host) + " 想要打开此应用程序。"
            + (userInitiated ? "" : "（页面自动触发）"),
            subtitleVisible: true);

        IslandAllowAlways.Visibility = Visibility.Visible;
        IslandAllowAlways.IsChecked = false;
        IslandAllowAlways.Content = string.IsNullOrWhiteSpace(host)
            ? "始终允许此站点在关联的应用中打开此类链接"
            : "始终允许 " + host + " 在关联的应用中打开此类链接";

        // 确认框的按钮必须常驻，不能靠悬停才出现
        _islandExpanded = true;
        IslandSub.Visibility = Visibility.Visible;
        IslandActions.Visibility = Visibility.Visible;

        BuildIslandActions(
            ("打开", async () => await LaunchExternalAsync(
                uri, IslandAllowAlways.IsChecked == true ? host : null)),
            ("取消", () =>
            {
                _islandExternalUri = null;
                HideIsland();
            }));

        ShowIsland();
        ScheduleIslandHide(15);
    }

    /// <summary>从自定义 scheme 的 URI 里取站点，取不到就退化成 scheme 名。</summary>
    private static string ExternalHostOf(string uri)
    {
        try
        {
            var u = new Uri(uri);
            if (!string.IsNullOrWhiteSpace(u.Host) && u.Host.Contains('.'))
            {
                return u.Host;
            }
        }
        catch
        {
        }

        var idx = uri.IndexOf(':');
        return idx > 0 ? uri[..idx] : string.Empty;
    }

    /// <summary>把 scheme 解析成"会被拉起的那个程序"的名字，尽量和 Edge 的提示一致。</summary>
    private static string AppNameOf(string uri)
    {
        var scheme = uri.Split(':')[0];
        try
        {
            using var key = Microsoft.Win32.Registry.ClassesRoot
                .OpenSubKey(scheme + @"\shell\open\command");
            if (key?.GetValue(null) is string cmd && !string.IsNullOrWhiteSpace(cmd))
            {
                var exe = cmd.Trim();
                if (exe.StartsWith('"'))
                {
                    var end = exe.IndexOf('"', 1);
                    exe = end > 1 ? exe[1..end] : exe.Trim('"');
                }
                else
                {
                    var sp = exe.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                    if (sp > 0)
                    {
                        exe = exe[..(sp + 4)];
                    }
                }

                var fi = new FileInfo(exe);
                if (fi.Exists)
                {
                    var desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(fi.FullName).FileDescription;
                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        return desc.Trim();
                    }

                    return System.IO.Path.GetFileNameWithoutExtension(fi.Name);
                }
            }
        }
        catch
        {
            // 注册表读不到就退回 scheme 名
        }

        return string.IsNullOrWhiteSpace(scheme) ? "外部应用" : scheme;
    }

    private async Task LaunchExternalAsync(string uri, string? rememberHost)
    {
        _islandExternalUri = null;
        _islandStickyExternal = false;
        IslandAllowAlways.Visibility = Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(rememberHost)
            && !BrowserStore.Settings.ExternalAllowedHosts.Contains(rememberHost, StringComparer.OrdinalIgnoreCase))
        {
            BrowserStore.Settings.ExternalAllowedHosts.Add(rememberHost);
            BrowserStore.Save();
            Log("[灵动岛] 记住允许打开外部应用: " + rememberHost);
        }

        var ok = false;
        try
        {
            // LaunchUriAsync 在"系统里没有能打开它的应用"时返回 false，而不是抛异常
            ok = await Launcher.LaunchUriAsync(new Uri(uri));
        }
        catch (Exception ex)
        {
            Log("[灵动岛] LaunchUriAsync 失败: " + ex.Message);
        }

        if (!ok)
        {
            // 兜底：走 shell 关联（和 Edge 最终调的是同一套 ShellExecute）
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(uri)
                {
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
                ok = true;
                Log("[灵动岛] 已通过 ShellExecute 唤起: " + uri);
            }
            catch (Exception ex)
            {
                Log("[灵动岛] ShellExecute 也失败: " + ex.Message);
            }
        }

        if (ok)
        {
            IslandFlashDone("已交给外部应用打开");
        }
        else
        {
            IslandShowExternalFailed(uri);
        }
    }

    /// <summary>把文本放进剪贴板（岛上的"复制链接"用）。</summary>
    private void CopyText(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        }
        catch (Exception ex)
        {
            Log("[灵动岛] 复制失败: " + ex.Message);
        }
    }
    /// <summary>系统里没有应用能打开这个链接：留在岛上，给「复制链接」。</summary>
    private void IslandShowExternalFailed(string uri)
    {
        _islandKind = IslandKind.External;
        _islandStickyExternal = true;
        IslandAllowAlways.Visibility = Visibility.Collapsed;
        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE783";
        IslandIcon.Foreground = (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        SetIslandText("没有应用能打开这个链接", Trim(uri, 40), subtitleVisible: true);
        IslandActions.Visibility = Visibility.Visible;
        BuildIslandActions(
            ("复制链接", () =>
            {
                CopyText(uri);
                IslandFlashDone("链接已复制");
            }),
            ("知道了", () =>
            {
                _islandStickyExternal = false;
                HideIsland();
            }));
        ShowIsland();
        ScheduleIslandHide(20);
    }

    // ── 下载「可能有害」确认：不走对话框，改在岛上问 ──────────────

    private TaskCompletionSource<bool>? _riskyDownloadTcs;

    /// <summary>
    /// 下载可执行文件时，用灵动岛代替 ContentDialog 询问。
    /// 岛关掉时直接放行（不拦用户）。
    /// </summary>
    private Task<bool> IslandAskRiskyDownloadAsync(string fileName)
    {
        if (!IslandEnabled)
        {
            return Task.FromResult(true);
        }

        _riskyDownloadTcs?.TrySetResult(false);
        var tcs = new TaskCompletionSource<bool>();
        _riskyDownloadTcs = tcs;

        _islandKind = IslandKind.Info;
        _islandStickyExternal = false;
        IslandAllowAlways.Visibility = Visibility.Collapsed;
        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE7BA";                       // Warning
        IslandIcon.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        SetIslandText("这个文件可能会损害你的设备", Trim(fileName, 40), subtitleVisible: true);
        IslandActions.Visibility = Visibility.Visible;
        BuildIslandActions(
            ("仍然下载", () => ResolveRiskyDownload(true)),
            ("取消", () => ResolveRiskyDownload(false)));

        ShowIsland();
        ExpandIsland(true);
        return tcs.Task;
    }

    private void ResolveRiskyDownload(bool allowed)
    {
        IslandActions.Children.Clear();
        IslandActions.Visibility = Visibility.Collapsed;
        _islandKind = IslandKind.None;

        if (allowed)
        {
            IslandFlashDone("已开始下载");
        }
        else
        {
            HideIsland();
        }

        var t = _riskyDownloadTcs;
        _riskyDownloadTcs = null;
        t?.TrySetResult(allowed);
    }

    // ── 交互 ─────────────────────────────────────────────────────

    private void Island_PointerEntered(object sender, PointerRoutedEventArgs e) => ExpandIsland(true);

    private void Island_PointerExited(object sender, PointerRoutedEventArgs e) => ExpandIsland(false);

    private void Island_Tapped(object sender, TappedRoutedEventArgs e) => ExpandIsland(!_islandExpanded);

    private void IslandClose_Click(object sender, RoutedEventArgs e)
    {
        // 用户亲手关掉音乐岛：这首歌就别再自己冒出来了
        if (_islandKind == IslandKind.Music)
        {
            _musicDismissed = true;
        }

        HideIsland();
    }

    private void ExpandIsland(bool expanded)
    {
        if (_islandKind == IslandKind.None)
        {
            return;
        }

        // 外部应用确认框：按钮和说明必须一直可见
        if (_islandStickyExternal)
        {
            expanded = true;
        }

        // 缩放提示的 - / + / 重置按钮必须一直可点
        if (_islandKind == IslandKind.Zoom)
        {
            expanded = true;
        }

        _islandExpanded = expanded;
        _islandHover = expanded;
        IslandSub.Visibility = expanded && !string.IsNullOrWhiteSpace(IslandSub.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        IslandActions.Visibility = expanded && IslandActions.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 音乐：悬停才展开播放控制（进度条 + 上一首/暂停/下一首）
        IslandMusicCtl.Visibility = expanded && _islandKind == IslandKind.Music
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ── 基础能力 ─────────────────────────────────────────────────

    private void SetIslandText(string title, string sub, bool subtitleVisible)
    {
        IslandTitle.Text = title;
        IslandSub.Text = sub;
        IslandSub.Visibility = subtitleVisible && !string.IsNullOrEmpty(sub)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void BuildIslandActions(params (string Text, Action Run)[] actions)
    {
        // 只有"外部应用询问"才需要那行"始终允许"
        if (_islandKind != IslandKind.External && _islandKind != IslandKind.Info)
        {
            IslandAllowAlways.Visibility = Visibility.Collapsed;
        }

        IslandActions.Children.Clear();
        foreach (var (text, run) in actions)
        {
            var b = new Button
            {
                Content = text,
                FontSize = 11.5,
                Padding = new Thickness(9, 2, 9, 2),
                CornerRadius = new CornerRadius(8),
            };
            b.Click += (_, _) => run();
            IslandActions.Children.Add(b);
        }
    }

    private void ShowIsland()
    {
        if (!IslandEnabled)
        {
            return;
        }

        _islandHideTimer?.Stop();
        var wasVisible = IslandHost.Visibility == Visibility.Visible;
        if (!wasVisible)
        {
            _islandShownAt = DateTime.UtcNow;
            IslandHost.Visibility = Visibility.Visible;
            AnimateIslandIn();
            return;
        }

        // 已经显示着：只让内容更新，绝不重播"撑开"——
        // 下载进度每变一次都重播，就会变成"一直弹"。
        // 只补"正在收起"这一种；展开动画在飞的时候别打断它，
        // 否则音乐探针每 120ms 调一次 ShowIsland，会把展开无限重置成幽灵。
        if (_islandAnimMode == IslandAnimMode.Out)
        {
            AnimateIslandIn();
        }
    }

    private void HideIsland()
    {
        // 刚弹出来就被关掉会变成"一闪"：不足最短可见时间就让位，稍后再关
        var visibleFor = (DateTime.UtcNow - _islandShownAt).TotalMilliseconds;
        if (IslandHost is not null
            && IslandHost.Visibility == Visibility.Visible
            && visibleFor < IslandMinVisibleMs)
        {
            var wait = IslandMinVisibleMs - (int)visibleFor;
            Log($"[岛] HideIsland 延后 {wait}ms（最短可见时间保护）");

            EnsureIslandHideTimer();
            _islandHideRespectExpanded = false;
            _islandHideTimer!.Stop();
            _islandHideTimer.Interval = TimeSpan.FromMilliseconds(wait);
            _islandHideTimer.Start();
            return;
        }

        _islandDownloadActive = false;
        _islandStickyExternal = false;
        if (_islandKind == IslandKind.Zoom)
        {
            _islandExpanded = false;
            _islandHover = false;
        }
        IslandAllowAlways.Visibility = Visibility.Collapsed;
        StopSpecLoop();          // 岛收起时停掉频谱定时器（音乐是否还在放由 _musicPlaying 记着）
        if (IslandHost is null || IslandHost.Visibility != Visibility.Visible)
        {
            _islandKind = IslandKind.None;
            _islandExternalUri = null;
            Log("[岛] HideIsland：本来就不可见，直接收起");
            if (IslandHost is not null)
            {
                IslandHost.Visibility = Visibility.Collapsed;
            }
            return;
        }

        _islandKind = IslandKind.None;
        _islandExternalUri = null;
        AnimateIslandOut();
    }

    private void ScheduleIslandHide(double seconds = 0)
    {
        if (seconds <= 0)
        {
            seconds = Math.Clamp(BrowserStore.Settings.IslandAutoHideSeconds, 1, 30);
        }

        EnsureIslandHideTimer();
        _islandHideRespectExpanded = true;
        _islandHideTimer!.Stop();
        _islandHideTimer.Interval = TimeSpan.FromSeconds(seconds);
        _islandHideTimer.Start();
    }

    /// <summary>
    /// 自动收起定时器只绑定一次 Tick。以前每次 Schedule/HideIsland 都 += 一个新处理器，
    /// 多次后一个计时器会同时跑好几个回调，把刚弹出的提示连带关掉。
    /// </summary>
    private void EnsureIslandHideTimer()
    {
        if (_islandHideTimer is not null)
        {
            return;
        }

        _islandHideTimer = DispatcherQueue.CreateTimer();
        _islandHideTimer.IsRepeating = false;
        _islandHideTimer.Tick += (_, _) =>
        {
            _islandHideTimer?.Stop();
            if (_islandHideRespectExpanded && _islandExpanded)
            {
                return;
            }

            HideIsland();
        };
    }

    private bool _islandHideRespectExpanded;

    private void IslandFlashDone(string text)
    {
        _islandKind = IslandKind.Info;
        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = "\uE73E";
        IslandIcon.Foreground = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
        SetIslandText(text, "", false);
        IslandActions.Visibility = Visibility.Collapsed;
        ShowIsland();
        ScheduleIslandHide(2.5);
    }

    /// <summary>每次启动（进程）只弹一次的问候，按时段显示。</summary>
    private void IslandShowStartupGreeting()
    {
        if (!IslandEnabled)
        {
            return;
        }

        var hour = DateTime.Now.Hour;
        var part = hour >= 5 && hour < 12 ? "早上好"
            : hour >= 12 && hour < 18 ? "下午好"
            : "晚上好";
        // 按时段换图标：早上是半轮晨光，下午是太阳，晚上是月亮。
        var glyph = hour >= 5 && hour < 12 ? "\uE793"
            : hour >= 12 && hour < 18 ? "\uE706"
            : "\uE708";
        var greeting = part + "，欢迎使用awaStar浏览器！";

        _islandKind = IslandKind.Info;
        _islandExpanded = false;
        _islandHover = false;
        _islandStickyExternal = false;
        _islandDownloadActive = false;
        StopSpecLoop();
        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Visible;
        IslandIcon.Glyph = glyph;
        IslandPct.Text = string.Empty;
        IslandActions.Children.Clear();
        IslandActions.Visibility = Visibility.Collapsed;
        IslandAllowAlways.Visibility = Visibility.Collapsed;
        IslandMusicCtl.Visibility = Visibility.Collapsed;
        IslandSub.Visibility = Visibility.Collapsed;
        SetIslandText(greeting, "", false);
        ShowIsland();
        ScheduleIslandHide(6);
        Log("[岛] 启动问候: " + greeting);
    }

    // ── 动画：近似 iOS 灵动岛的"弹性形变" ───────────────────────
    // Storyboard 在这套 WinUI 上偶发不生效，仍用 DispatcherQueueTimer 手动补间；
    // 关键点：从"一条细线"横向撑开（ScaleX 小、ScaleY 大一点），带一点过冲再回弹。

    private enum IslandAnimMode
    {
        In,
        Out,
        Pulse,
    }

    private IslandAnimMode _islandAnimMode;
    private double _fromScaleX = 1, _fromScaleY = 1, _toScaleX = 1, _toScaleY = 1;
    private double _fromY, _toY;
    private double _fromOpacity, _toOpacity;
    private bool _islandCollapseWhenDone;

    private void IslandHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 缩放中心固定到胶囊正中，避免不同宽度下"从左边长出来"
        if (IslandHost is not null)
        {
            IslandHost.CenterPoint = new Vector3(
                (float)(IslandHost.ActualWidth / 2),
                (float)(IslandHost.ActualHeight / 2),
                0f);
        }
    }

    /// <summary>
    /// 关键帧式过冲曲线：保证整个时长内都能看见形变（弹簧公式在 p 很小时就饱和了）。
    /// 0 → 0.82(p=0.35) → 1.03(p=0.62) → 1.00(p=1)，段间用 smoothstep 过渡。
    /// </summary>
    private static double OvershootEase(double p)
    {
        p = Math.Clamp(p, 0, 1);
        const double k1 = 0.5, k2 = 0.8;
        const double v1 = 0.84, v2 = 1.02;

        if (p < k1)
        {
            return v1 * SmoothStep(p / k1);
        }

        if (p < k2)
        {
            return v1 + (v2 - v1) * SmoothStep((p - k1) / (k2 - k1));
        }

        return v2 + (1.0 - v2) * SmoothStep((p - k2) / (1 - k2));
    }

    /// <summary>平滑曲线（out/淡入淡出用，避免"啪"一下出现）。</summary>
    private static double SmoothStep(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private void AnimateIslandIn()
    {
        StopIslandAnimations(false);
        _islandAnimMode = IslandAnimMode.In;
        _fromScaleX = 0.68;
        _fromScaleY = 0.86;
        _toScaleX = 1;
        _toScaleY = 1;
        _fromY = -18;
        _toY = 0;
        _fromOpacity = 0;
        _toOpacity = 1;
        _islandCollapseWhenDone = false;
        _islandAnimMs = 620;
        ApplyIslandFrame(0);   // 先把第 0 帧画上去，避免闪上一帧的终态
        RunIslandAnim();
    }

    private void AnimateIslandOut()
    {
        var cur = GetCurrentIslandState();
        StopIslandAnimations(false);
        _islandAnimMode = IslandAnimMode.Out;
        _fromScaleX = cur.Sx;
        _fromScaleY = cur.Sy;
        _toScaleX = 0.78;
        _toScaleY = 0.9;
        _fromY = cur.Y;
        _toY = -6;
        _fromOpacity = cur.Opacity;
        _toOpacity = 0;
        _islandCollapseWhenDone = true;
        _islandAnimMs = 300;
        ApplyIslandFrame(0);
        RunIslandAnim();
    }

    /// <summary>已经在显示时换文案/换状态：给一次轻微"收缩再回弹"，不重播整个展开。</summary>
    private void IslandPulse()
    {
        if (IslandHost.Visibility != Visibility.Visible)
        {
            AnimateIslandIn();
            return;
        }

        var cur = GetCurrentIslandState();
        StopIslandAnimations(false);
        _islandAnimMode = IslandAnimMode.Pulse;
        _fromScaleX = cur.Sx;
        _fromScaleY = cur.Sy;
        _toScaleX = 1;
        _toScaleY = 1;
        _fromY = cur.Y;
        _toY = 0;
        _fromOpacity = cur.Opacity;
        _toOpacity = 1;
        _islandCollapseWhenDone = false;
        _islandAnimMs = 340;
        ApplyIslandFrame(0);
        RunIslandAnim();
    }

    /// <summary>把某一时刻的动画帧同步写到控件上（p ∈ [0,1]）。</summary>
    private (double Sx, double Sy, double Opacity, double Y) ComputeIslandFrame(double p)
    {
        double sx, sy, opacity, y;
        switch (_islandAnimMode)
        {
            case IslandAnimMode.In:
            {
                var e = OvershootEase(p);
                sx = _fromScaleX + (_toScaleX - _fromScaleX) * e;
                sy = _fromScaleY + (_toScaleY - _fromScaleY) * e;
                // 形变 620ms，透明度约 340ms 到 1：看起来是"撑开"，不是"淡入"
                opacity = SmoothStep(p / 0.55);
                y = _fromY + (_toY - _fromY) * e;
                break;
            }

            case IslandAnimMode.Out:
            {
                var e = SmoothStep(p);
                sx = _fromScaleX + (_toScaleX - _fromScaleX) * e;
                sy = _fromScaleY + (_toScaleY - _fromScaleY) * e;
                opacity = _fromOpacity + (_toOpacity - _fromOpacity) * e;
                y = _fromY + (_toY - _fromY) * e;
                break;
            }

            default:
            {
                // 收缩 5.5% 再回弹（sin 钟形）
                var k = Math.Sin(Math.PI * p);
                sx = _toScaleX - 0.055 * k;
                sy = _toScaleY - 0.045 * k;
                opacity = 1;
                y = _toY;
                break;
            }
        }

        return (sx, sy, opacity, y);
    }

    private (double Sx, double Sy, double Opacity, double Y) GetCurrentIslandState()
    {
        if (_islandAnimRunning)
        {
            var p = Math.Clamp((DateTime.UtcNow - _islandAnimStart).TotalMilliseconds / _islandAnimMs, 0, 1);
            return ComputeIslandFrame(p);
        }

        return (IslandHost.Scale.X, IslandHost.Scale.Y, IslandHost.Opacity, IslandHost.Translation.Y);
    }

    private void ApplyIslandFrame(double p)
    {
        var f = ComputeIslandFrame(p);
        IslandHost.Scale = new Vector3((float)f.Sx, (float)f.Sy, 1f);
        IslandHost.Opacity = f.Opacity;
        IslandHost.Translation = new Vector3(0, (float)f.Y, 40);
    }

    private void StopIslandAnimations(bool applyFinalFrame)
    {
        _islandAnim?.Stop();
        _islandAnimRunning = false;
        try
        {
            if (_islandScaleAnim is not null) IslandHost.StopAnimation(_islandScaleAnim);
            if (_islandTranslateAnim is not null) IslandHost.StopAnimation(_islandTranslateAnim);
            if (_islandOpacityAnim is not null) IslandHost.StopAnimation(_islandOpacityAnim);
        }
        catch
        {
        }
        _islandScaleAnim = null;
        _islandTranslateAnim = null;
        _islandOpacityAnim = null;
        if (applyFinalFrame)
        {
            ApplyIslandFrame(1);
        }
    }

    private void StartIslandCompositionAnimations()
    {
        // 不能对 IslandHost 自己调用 GetElementVisual：WinUI 3 会把这个元素标记为
        // “由 ElementCompositionPreview 接管”，之后再调用 UIElement.StartAnimation 会抛
        // UnauthorizedAccessException(0x80070005)。从父级 RootGrid 借一个共享的 Compositor 即可。
        var compositor = ElementCompositionPreview.GetElementVisual(RootGrid).Compositor;
        IslandHost.CenterPoint = new Vector3(
            (float)(IslandHost.ActualWidth / 2),
            (float)(IslandHost.ActualHeight / 2),
            0f);

        var duration = TimeSpan.FromMilliseconds(_islandAnimMs);
        var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.Target = "Scale";
        scale.Duration = duration;
        var translation = compositor.CreateVector3KeyFrameAnimation();
        translation.Target = "Translation";
        translation.Duration = duration;
        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Target = "Opacity";
        opacity.Duration = duration;

        const int keyFrames = 16;
        for (var i = 0; i <= keyFrames; i++)
        {
            var p = (float)i / keyFrames;
            var f = ComputeIslandFrame(p);
            scale.InsertKeyFrame(p, new Vector3((float)f.Sx, (float)f.Sy, 1f));
            translation.InsertKeyFrame(p, new Vector3(0, (float)f.Y, 40));
            opacity.InsertKeyFrame(p, (float)f.Opacity);
        }

        _islandScaleAnim = scale;
        _islandTranslateAnim = translation;
        _islandOpacityAnim = opacity;
        IslandHost.StartAnimation(scale);
        IslandHost.StartAnimation(translation);
        IslandHost.StartAnimation(opacity);
    }

    private void RunIslandAnim()
    {
        _islandAnim?.Stop();
        _islandAnimStart = DateTime.UtcNow;
        _islandAnimRunning = true;
        StartIslandCompositionAnimations();
        if (_islandAnim is null)
        {
            _islandAnim = DispatcherQueue.CreateTimer();
            _islandAnim.IsRepeating = false;
            // 只挂一次，否则每播一次动画就多一个 Tick 处理器
            _islandAnim.Tick += IslandAnimTick;
        }
        _islandAnim.Interval = TimeSpan.FromMilliseconds(_islandAnimMs);
        _islandAnim.Start();
    }

    private void IslandAnimTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        var remaining = _islandAnimMs - (DateTime.UtcNow - _islandAnimStart).TotalMilliseconds;
        if (remaining > 8)
        {
            sender.Interval = TimeSpan.FromMilliseconds(remaining);
            sender.Start();
            return;
        }

        _islandAnimRunning = false;
        try
        {
            if (_islandScaleAnim is not null) IslandHost.StopAnimation(_islandScaleAnim);
            if (_islandTranslateAnim is not null) IslandHost.StopAnimation(_islandTranslateAnim);
            if (_islandOpacityAnim is not null) IslandHost.StopAnimation(_islandOpacityAnim);
        }
        catch
        {
        }
        _islandScaleAnim = null;
        _islandTranslateAnim = null;
        _islandOpacityAnim = null;
        ApplyIslandFrame(1);

        if (_islandCollapseWhenDone)
        {
            Log("[岛] 收起动画完成 → Collapsed");
            IslandHost.Visibility = Visibility.Collapsed;
            IslandHost.Opacity = 1;
            IslandHost.Scale = new Vector3(1, 1, 1);
            IslandHost.Translation = new Vector3(0, 0, 40);
        }
    }

    /// <summary>用系统默认程序打开下好的文件。</summary>
    private static void OpenDownloadFile(DownloadItem item)
    {
        try
        {
            if (!File.Exists(item.FilePath))
            {
                RevealInFolder(item.FilePath);
                return;
            }

            Process.Start(new ProcessStartInfo(item.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("[灵动岛] 打开下载文件失败: " + ex.Message);
            RevealInFolder(item.FilePath);
        }
    }

    private static string Trim(string? s, int max)
    {
        if (string.IsNullOrEmpty(s))
        {
            return "";
        }
        return s.Length <= max ? s : s[..Math.Max(1, max - 1)] + "…";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return (i == 0 ? v.ToString("0") : v.ToString("0.0")) + " " + units[i];
    }

    // ── 音乐岛：正在播放 + 频谱 ──────────────────────────────────

    /// <summary>网页媒体探针推过来的状态（见 MediaWatch.Script）。</summary>
    private void HandleMediaMessage(BrowserTab tab, System.Text.Json.JsonElement root)
    {
        if (!IslandEnabled || tab is null)
        {
            return;
        }

        bool playing = root.TryGetProperty("playing", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.True;
        bool isMusic = root.TryGetProperty("isMusic", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.True;

        if (!playing || !isMusic)
        {
            // 暂停 → 保留岛（显示 ▶ 可继续）；播完 / 换成视频 / 关页 → 收起
            if (_islandKind == IslandKind.Music && ReferenceEquals(_musicTab, tab))
            {
                var reason = GetString(root, "reason");
                if (reason == "paused")
                {
                    IslandShowPaused();
                }
                else
                {
                    StopMusicIsland();
                }
            }
            return;
        }

        var title = GetString(root, "title");
        var artist = GetString(root, "artist");
        var key = title + "\u0001" + artist;
        if (!string.Equals(key, _musicKey, StringComparison.Ordinal))
        {
            _musicKey = key;
            _musicDismissed = false;   // 换歌了：允许再弹
        }

        _musicTab = tab;
        _musicPlaying = true;
        _musicTitle = title;
        _musicArtist = artist;
        _specReal = root.TryGetProperty("real", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.True;

        if (root.TryGetProperty("pos", out var posEl) && posEl.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            _musicPosSec = posEl.GetDouble();
            _musicPosAt = DateTime.UtcNow;
        }

        if (root.TryGetProperty("dur", out var durEl) && durEl.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            _musicDurSec = durEl.GetDouble();
        }

        if (_specReal && root.TryGetProperty("bars", out var bars)
            && bars.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            int i = 0;
            double sum = 0;
            foreach (var b in bars.EnumerateArray())
            {
                if (i >= _specTarget.Length)
                {
                    break;
                }
                var v = Math.Clamp(b.GetDouble() / 255.0, 0, 1);
                _specTarget[i++] = v;
                sum += v;
            }
            while (i < _specTarget.Length)
            {
                _specTarget[i++] = 0;
            }

            // 抓到的是"静音流"（跨域被 CORS 静音时常见）：别显示一条死平的线，
            // 退回合成频谱，看起来仍在动。
            if (sum < 0.08)
            {
                _specReal = false;
            }
        }

        if (_musicDismissed)
        {
            return;
        }

        // 下载 / 外部协议比"一直在放的音乐"更急，先让位；
        // 它们收起来之后，探针下一拍（120ms）会再把音乐顶回来。
        if (_islandKind is IslandKind.Download or IslandKind.External or IslandKind.Zoom)
        {
            return;
        }

        RefreshIslandForActiveTab();
    }

    /// <summary>把灵动岛切到"正在播放音乐"。</summary>
    private void IslandShowMusic()
    {
        if (!MusicIslandEnabled)
        {
            return;
        }

        if (!IslandEnabled)
        {
            return;
        }

        _islandKind = IslandKind.Music;
        _islandHideTimer?.Stop();          // 音乐不自动收起
        _islandPausedState = false;        // 回到播放态
        _islandDownloadActive = false;
        _islandStickyExternal = false;
        IslandAllowAlways.Visibility = Visibility.Collapsed;

        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandIcon.Visibility = Visibility.Collapsed;   // 音乐态只用频谱，不叠音符
        IslandSpectrum.Visibility = Visibility.Visible;
        IslandPlayPauseIcon.Glyph = "\uE769";           // 控制条按钮 = ⏸（点了会暂停）

        SetIslandText(
            string.IsNullOrWhiteSpace(_musicTitle) ? "正在播放" : Trim(_musicTitle, 42),
            string.IsNullOrWhiteSpace(_musicArtist) ? "" : Trim(_musicArtist, 42),
            subtitleVisible: !string.IsNullOrWhiteSpace(_musicArtist));

        BuildIslandActions();
        StartSpecLoop();
        ShowIsland();
    }

    private void StopMusicIsland()
    {
        _musicPlaying = false;
        StopSpecLoop();
        if (_islandKind == IslandKind.Music)
        {
            HideIsland();
        }
    }

    private Rectangle[] SpecBars()
    {
        return _specBars ??= new[]
        {
            IslandBar0, IslandBar1, IslandBar2, IslandBar3, IslandBar4, IslandBar5
        };
    }

    private void StartSpecLoop()
    {
        if (_specTimer is not null)
        {
            return;
        }

        // 页面拿不到 PCM 时（自家内核播放器），改用系统回环采集，
        // 这样频谱和耳朵听到的是同一份声音。
        if (!_specReal)
        {
            _loopback ??= new LoopbackSpectrum();
            _loopback.Start();
        }

        _specTimer = DispatcherQueue.CreateTimer();
        _specTimer.Interval = TimeSpan.FromMilliseconds(60);
        _specTimer.IsRepeating = true;
        _specTimer.Tick += (_, _) => PushSpecFrame();
        _specTimer.Start();
    }

    private void StopSpecLoop()
    {
        if (_specTimer is not null)
        {
            _specTimer.Stop();
            _specTimer = null;
        }

        _loopback?.Stop();

        Array.Clear(_specLevel);
        Array.Clear(_specTarget);
        IslandSpectrum.Visibility = Visibility.Collapsed;
    }

    /// <summary>每帧把 6 根条推到新高度：有真频谱就用真的，没有就画个会呼吸的假波形。</summary>
    private void PushSpecFrame()
    {
        var bars = SpecBars();
        _specPhase += 0.17;

        // 优先：网页里的真实元素 → 其次：系统回环（真声音）→ 最后：合成波形
        bool haveLoop = false;
        if (!_specReal && _loopback is not null && _loopbackArr.Length == bars.Length)
        {
            haveLoop = _loopback.TryRead(_loopbackArr);
        }

        for (int i = 0; i < bars.Length; i++)
        {
            double target;
            if (_specReal)
            {
                target = _specTarget[i];
            }
            else if (haveLoop)
            {
                // 回环电平本身动态范围大，抬一点底噪让静音段也能看出"停下来了"
                target = Math.Clamp(_loopbackArr[i] * 1.15, 0, 1);
            }
            else
            {
                // 伪频谱：两条不同频率的正弦 + 一点随机，保证"在动"但不乱跳
                double wave = Math.Abs(Math.Sin(_specPhase * (0.9 + i * 0.33) + i * 0.7));
                double slow = 0.5 + 0.5 * Math.Sin(_specPhase * 0.41 + i);
                target = Math.Clamp(0.18 + 0.72 * wave * (0.55 + 0.45 * slow), 0, 1);
            }

            // 平滑：上升快、下落慢，看起来像真实电平
            double speed = target > _specLevel[i] ? 0.5 : 0.22;
            _specLevel[i] += (target - _specLevel[i]) * speed;

            double h = 4 + 20 * _specLevel[i];
            bars[i].Height = Math.Round(h);
        }

        // 悬停展开时顺带刷新进度条
        RefreshIslandMusicProgress();
        PollIslandHover();
    }
}
