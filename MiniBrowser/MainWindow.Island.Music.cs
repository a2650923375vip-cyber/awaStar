using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace MiniBrowser;

/// <summary>
/// 灵动岛 · 音乐那条：悬停展开的播放控制（上一首 / 播放暂停 / 下一首 / 可拖动进度条），
/// 以及"只在正在放音乐的那个标签页显示"的判定。
/// </summary>
public sealed partial class MainWindow
{
    private bool _islandHover;                 // 鼠标是否停在岛上（决定要不要展开控制条）
    private double _musicPosSec;               // 当前播放位置（秒）
    private double _musicDurSec;               // 总时长（秒）
    private DateTime _musicPosAt;              // 上次拿到位置的时刻（用于本地平滑推进）
    private bool _updatingSeek;                // 代码在写 Slider（别当成用户操作）
    private bool _islandPausedState;           // 岛当前显示的是"已暂停"这一态
    private double _pendingSeek;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _seekTimer;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const byte VkMediaNext = 0xB0;
    private const byte VkMediaPrev = 0xB1;
    private const byte VkMediaPlayPause = 0xB3;

    /// <summary>音乐标签 = 真实元素那个，或网络流那个。</summary>
    private BrowserTab? IslandMusicOwner => _musicTab ?? _musicNetTab;

    /// <summary>
    /// 只在该标签显示：切到别的标签就把岛收起来（记忆保留），切回来再显示。
    /// 由切标签、媒体探针、网络心跳三处调用。
    /// </summary>
    private void RefreshIslandForActiveTab()
    {
        if (!IslandEnabled)
        {
            return;
        }

        // 缩放提示只属于按快捷键的那个标签，切标签 / 新建标签就收起
        if (_islandKind == IslandKind.Zoom)
        {
            HideIsland();
            return;
        }

        // 下载确认占着岛时，音乐别抢
        if (_riskyDownloadTcs is not null)
        {
            return;
        }

        var owner = IslandMusicOwner;
        if (owner is null || !_musicPlaying)
        {
            return;
        }

        bool onIt = ReferenceEquals(_active, owner);
        if (!onIt)
        {
            if (_islandKind == IslandKind.Music)
            {
                HideIsland();
            }

            return;
        }

        if (_musicDismissed)
        {
            return;
        }

        if (_islandKind is IslandKind.Download or IslandKind.External or IslandKind.Zoom)
        {
            return;   // 更急的提示占着
        }

        if (_islandKind != IslandKind.Music)
        {
            IslandShowMusic();
        }
    }

    /// <summary>把位置/时长写进展开的进度条（60ms 一次，跟随频谱节拍调用）。</summary>
    private void RefreshIslandMusicProgress()
    {
        if (_islandKind != IslandKind.Music)
        {
            return;
        }

        bool ctlVisible = IslandMusicCtl.Visibility == Visibility.Visible;
        if (!ctlVisible)
        {
            return;
        }

        if (_seekTimer is not null && _seekTimer.IsRunning)
        {
            return;   // 用户正在拖：别抢
        }

        double dur = _musicDurSec;
        double pos = _musicPosSec;
        if (_musicPlaying && dur > 0 && _musicPosAt != default)
        {
            // 两次上报之间本地推进，进度条才顺滑
            pos += (DateTime.UtcNow - _musicPosAt).TotalSeconds;
        }

        pos = Math.Clamp(pos, 0, dur > 0 ? dur : pos);

        if (dur > 0)
        {
            _updatingSeek = true;
            try
            {
                IslandSeek.Maximum = dur;
                IslandSeek.Value = pos;
            }
            finally
            {
                _updatingSeek = false;
            }
        }

        IslandPos.Text = FormatClock(pos);
        IslandDur.Text = dur > 0 ? FormatClock(dur) : "--:--";
    }

    private static string FormatClock(double sec)
    {
        if (sec < 0 || double.IsNaN(sec))
        {
            return "--:--";
        }

        int total = (int)Math.Round(sec);
        int m = total / 60;
        int s = total % 60;
        return m >= 60
            ? $"{m / 60}:{m % 60:00}:{s:00}"
            : $"{m}:{s:00}";
    }

    /// <summary>从节点文本里挑出"当前/总长"（页面上常见 00:37 / 07:32 这种）。</summary>
    /// <summary>
    /// 解析页面上的时间串。返回 true 表示**拿到了会走的当前进度**；
    /// 只抓到时长（例如某一拍 DOM 里只有 07:32）时返回 false，不能拿它当"暂停"的依据。
    /// </summary>
    private bool UpdateMusicProgressFromClock(string clock)
    {
        if (string.IsNullOrWhiteSpace(clock))
        {
            return false;
        }

        var parts = clock.Split('|', StringSplitOptions.RemoveEmptyEntries);
        double best = 0, sum = 0;
        int n = 0;
        foreach (var raw in parts)
        {
            var t = ParseClock(raw);
            if (t <= 0)
            {
                continue;
            }

            sum += t;
            n++;
            if (t > best)
            {
                best = t;
            }
        }

        if (n == 0)
        {
            return false;
        }

        _musicDurSec = best;
        if (n < 2)
        {
            return false;   // 只有时长：进度未知
        }

        _musicPosSec = sum - best;
        _musicPosAt = DateTime.UtcNow;
        return true;
    }

    private static double ParseClock(string text)
    {
        var bits = text.Trim().Split(':');
        if (bits.Length is < 2 or > 3)
        {
            return -1;
        }

        double total = 0;
        foreach (var b in bits)
        {
            if (!int.TryParse(b, out var v))
            {
                return -1;
            }

            total = total * 60 + v;
        }

        return total;
    }

    // ── 控制条交互 ───────────────────────────────────────────────

    /// <summary>
    /// 暂停态：岛**不收起**，把频谱换成 ▶，副标题提示可以点它继续。
    /// 只有播完 / 关页 / 离开该标签 / 用户点 ✕ 才真正收起。
    /// </summary>
    private void IslandShowPaused()
    {
        if (!MusicIslandEnabled)
        {
            return;
        }

        if (!IslandEnabled)
        {
            return;
        }

        var owner = IslandMusicOwner;
        if (owner is null || !ReferenceEquals(_active, owner))
        {
            return;   // 已经离开了：交给切标签逻辑收
        }

        _islandKind = IslandKind.Music;
        _musicPlaying = true;
        _islandHideTimer?.Stop();
        _islandPausedState = true;
        _islandDownloadActive = false;
        _islandStickyExternal = false;
        IslandAllowAlways.Visibility = Visibility.Collapsed;

        IslandRingHost.Visibility = Visibility.Collapsed;
        IslandSpectrum.Visibility = Visibility.Collapsed;
        IslandIcon.Glyph = "\uE768";      // ▶
        IslandIcon.Visibility = Visibility.Visible;
        IslandPlayPauseIcon.Glyph = "\uE768";   // 控制条按钮也变 ▶（点了会继续）

        SetIslandText(
            string.IsNullOrWhiteSpace(_musicTitle) ? "已暂停" : Trim(_musicTitle, 42),
            string.IsNullOrWhiteSpace(_musicArtist) ? "已暂停 · 点 ▶ 继续" : Trim(_musicArtist, 30) + " · 已暂停",
            subtitleVisible: true);

        BuildIslandActions();
        ShowIsland();
    }

    private void IslandSeek_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_islandKind != IslandKind.Music || _updatingSeek)
        {
            return;
        }

        // 进度条只做展示（不可拖、不可点），这里只同步左侧时间文本
        IslandPos.Text = FormatClock(e.NewValue);
    }

    /// <summary>
    /// 网页是 HwndHost，指针从页面移到岛上时 XAML 常常收不到 PointerEntered，
    /// 所以这里用 PointerMoved 按坐标自己判断"进/出"，两种情况都能展开。
    /// </summary>
    /// <summary>
    /// 指针在胶囊上移动 = 想操作它，展开控制条并取消"自动收起"的倒计时。
    /// （Border 才有背景，Pointer 事件挂在它上面才收得到。）
    /// </summary>
    private void IslandBorder_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_islandKind != IslandKind.Music)
        {
            return;
        }

        _islandHideTimer?.Stop();   // 悬停期间别自动收起

        if (!_islandHover)
        {
            ExpandIsland(true);
        }
    }

    // ── 悬停判定（不依赖 XAML 指针事件）────────────────────────────
    //
    // 网页是 HwndHost，指针一旦落在页面区域，XAML 的 PointerEntered/PointerMoved
    // 基本收不到（只有按压能被转发）。所以这里直接轮询鼠标位置：
    // 每 120ms（跟着频谱节拍）取一次 GetCursorPos，换算到窗口坐标判断是否在岛上。

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT p);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private int _hoverPollTick;
    private DateTime _hoverLeftAt = DateTime.MinValue;

    private void PollIslandHover()
    {
        if (_islandKind != IslandKind.Music || IslandHost.Visibility != Visibility.Visible)
        {
            return;
        }

        if (++_hoverPollTick % 2 != 0)
        {
            return;   // 60ms 的频谱节拍 → 120ms 判一次就够
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        if (!GetCursorPos(out var pt))
        {
            return;
        }

        if (!ScreenToClient(hwnd, ref pt))
        {
            return;
        }

        // ScreenToClient 给的是物理像素，XAML 的坐标是 DIP：换算一下才比得了
        double scale = IslandHost.XamlRoot?.RasterizationScale ?? 1.0;
        double cx = pt.X / scale;
        double cy = pt.Y / scale;

        var bounds = IslandHost
            .TransformToVisual(null)
            .TransformBounds(new Windows.Foundation.Rect(0, 0, IslandHost.ActualWidth, IslandHost.ActualHeight));

        bool inside = cx >= bounds.X && cy >= bounds.Y
                      && cx <= bounds.X + bounds.Width
                      && cy <= bounds.Y + bounds.Height;

        if (inside)
        {
            _hoverLeftAt = DateTime.MinValue;
            _islandHideTimer?.Stop();   // 悬停期间不自动收起
            if (!_islandHover)
            {
                ExpandIsland(true);
            }

            return;
        }

        if (_islandHover)
        {
            // 展开的一瞬间尺寸变化会让我自己"判出界"，给 350ms 迟滞
            if (_hoverLeftAt == DateTime.MinValue)
            {
                _hoverLeftAt = DateTime.UtcNow;
            }
            else if ((DateTime.UtcNow - _hoverLeftAt).TotalMilliseconds > 350)
            {
                _hoverLeftAt = DateTime.MinValue;
                ExpandIsland(false);
            }
        }
    }

    private void IslandMusicSeekCommit(double target)
    {
        var owner = IslandMusicOwner;
        if (owner is null)
        {
            return;
        }

        _musicPosSec = target;
        _musicPosAt = DateTime.UtcNow;

        if (_musicTab is not null)
        {
            _ = SeekInPageAsync(_musicTab, target);
            return;
        }

        if (_musicNetTab is not null)
        {
            _ = SeekInPageAsync(_musicNetTab, target);
        }
    }

    private async System.Threading.Tasks.Task SeekInPageAsync(BrowserTab tab, double sec)
    {
        var core = tab.Core;
        if (core is null)
        {
            return;
        }

        try
        {
            var js = """
                (() => {
                  const sec = %SEC%;
                  // 1) 有真实媒体元素：直接 seek
                  const list = [...document.querySelectorAll('audio,video')].filter(m => isFinite(m.duration) && m.duration > 0);
                  for (const m of list) {
                    if (!m.paused || m.currentTime > 0) { m.currentTime = Math.min(sec, m.duration - 0.2); return 'el'; }
                  }
                  // 2) 没有元素（自家内核播放器）：操作页面上的 range 进度条
                  const r = document.querySelector('input[type=range]');
                  if (r) {
                    const max = isFinite(r.max) ? Number(r.max) : 100;
                    const min = isFinite(r.min) ? Number(r.min) : 0;
                    const v = min + (Math.min(Math.max(sec, 0), %DUR%) / %DUR%) * (max - min);
                    r.value = String(v);
                    r.dispatchEvent(new Event('input', { bubbles: true }));
                    r.dispatchEvent(new Event('change', { bubbles: true }));
                    return 'range';
                  }
                  return 'none';
                })();
                """.Replace("%SEC%", sec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
                   .Replace("%DUR%", Math.Max(1, _musicDurSec).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));

            await core.ExecuteScriptAsync(js);
        }
        catch
        {
            // 页面已卸载之类：忽略
        }
    }

    private void IslandPlayPause_Click(object sender, RoutedEventArgs e)
    {
        bool wasPaused = IslandIcon.Visibility == Visibility.Visible
                         && IslandIcon.Glyph == "\uE768";

        var owner = IslandMusicOwner;
        if (owner?.Core is { } core)
        {
            _ = core.ExecuteScriptAsync("""
                (() => {
                  const m = [...document.querySelectorAll('audio,video')].find(x => isFinite(x.duration) && x.duration > 0);
                  if (m) { m.paused ? m.play() : m.pause(); return 'el'; }
                  const b = document.querySelector('[class*=btn_big_play]');
                  if (b) { b.click(); return 'btn'; }
                  return 'none';
                })();
                """);
        }

        // 再补一发系统媒体键：支持 MediaSession 的站点（网易云 / YouTube 等）更稳
        SendMediaKey(VkMediaPlayPause);

        // 乐观切换：点完立刻换图标，正常情况下一秒内探针会校正回来
        if (wasPaused)
        {
            IslandIcon.Visibility = Visibility.Collapsed;
            IslandSpectrum.Visibility = Visibility.Visible;
            IslandPlayPauseIcon.Glyph = "\uE769";
            SetIslandText(Trim(_musicTitle, 42),
                string.IsNullOrWhiteSpace(_musicArtist) ? "" : Trim(_musicArtist, 42),
                subtitleVisible: !string.IsNullOrWhiteSpace(_musicArtist));
        }
        else
        {
            IslandShowPaused();
        }
    }

    private static void SendMediaKey(byte vk)
    {
        try
        {
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, 2 /* KEYEVENTF_KEYUP */, UIntPtr.Zero);
        }
        catch
        {
            // 没有输入会话时忽略
        }
    }
}
