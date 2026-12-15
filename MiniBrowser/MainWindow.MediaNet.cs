using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace MiniBrowser;

/// <summary>
/// 网络层音频探测：有些站点（QQ音乐的 ryqq_v2/player 就是）页面里没有 audio/video、
/// 不走 AudioContext、也不写 mediaSession，声音由它自家内核直接拉流播放。
/// 这种只能从"它一定得下载音频数据"这个事实下手：
/// 监听 WebResourceResponseReceived，命中音频流就点亮灵动岛，断流 8 秒就收起。
/// 页面里有真实 media 元素时以 JS 探针为准（能拿到暂停状态与真频谱）。
/// </summary>
public sealed partial class MainWindow
{
    private readonly Dictionary<BrowserTab, DateTime> _netAudioAt = new();
    private readonly Dictionary<BrowserTab, DateTime> _netAudioTitleAt = new();
    private DispatcherQueueTimer? _netAudioTimer;
    private BrowserTab? _musicNetTab;      // 当前由"网络流"驱动的岛属于哪个标签
    private string _netClock = "";         // 上次读到的播放时间（MM:SS）
    private int _netStuck;                 // 时间连续几次没变 → 判定已暂停/播完
    private bool _netPolling;
    private string _netUrl = "";           // 开始播放时该标签的地址，换页就收岛
    private string _netTitle = "";         // 网络流音乐的歌名（静音提示把它顶掉后用来恢复）
    private string _netSongTitle = "";     // 从页面里真正抓到的歌名；非空时永远优先于标签页标题
    private double _lastNetPos = -1;       // 上一次拿到的进度秒数（判断"走没走"）
    private int _netTitleTick;             // 每 ~3 秒重抓一次歌名（切歌用）
    private DateTime _netSuppressUntil;    // 让位给瞬时提示的截止时间
    private bool _netWasMuted;             // 上一秒这个音乐标签是静音状态

    private void HookNetworkAudio(BrowserTab tab, CoreWebView2 core)
    {
        try
        {
            core.WebResourceResponseReceived += (_, e) =>
            {
                try
                {
                    var uri = e.Request?.Uri ?? "";
                    string? ct = null;
                    try
                    {
                        if (e.Response?.Headers is { } h)
                        {
                            ct = h.GetHeader("content-type");
                        }
                    }
                    catch
                    {
                        // 头拿不到就只看扩展名
                    }

                    if (!LooksLikeAudioTraffic(uri, ct))
                    {
                        return;
                    }

                    _netAudioAt[tab] = DateTime.UtcNow;
                    EnsureNetAudioTimer();
                }
                catch
                {
                    // 探测失败不影响浏览
                }
            };
        }
        catch
        {
            // 某些旧运行时没有这个事件
        }
    }

    private static bool LooksLikeAudioTraffic(string uri, string? contentType)
    {
        var ct = (contentType ?? "").ToLowerInvariant();
        if (ct.StartsWith("audio/", StringComparison.Ordinal))
        {
            return true;
        }
        if (ct.Contains("mpegurl", StringComparison.Ordinal) || ct.Contains("mpegts", StringComparison.Ordinal))
        {
            return true;
        }

        var path = uri.Split('?')[0].ToLowerInvariant();
        return path.EndsWith(".mp3", StringComparison.Ordinal)
            || path.EndsWith(".m4a", StringComparison.Ordinal)
            || path.EndsWith(".flac", StringComparison.Ordinal)
            || path.EndsWith(".aac", StringComparison.Ordinal)
            || path.EndsWith(".ogg", StringComparison.Ordinal)
            || path.EndsWith(".oga", StringComparison.Ordinal)
            || path.EndsWith(".opus", StringComparison.Ordinal)
            || path.EndsWith(".wav", StringComparison.Ordinal)
            || path.EndsWith(".m3u8", StringComparison.Ordinal)
            // QQ音乐 / 网易云 这类把音频分片挂在 music/audio/stream 路径下，
            // content-type 也常是 application/octet-stream，扩展名更是不存在。
            // 不认这些，_netAudioAt 就永远不刷新 → 播放中一直被误判成"已暂停"。
            || ct.Contains("octet-stream", StringComparison.Ordinal)
            || ct.Contains("binary", StringComparison.Ordinal)
            || path.Contains("music", StringComparison.Ordinal)
            || path.Contains("audio", StringComparison.Ordinal)
            || path.Contains("stream", StringComparison.Ordinal)
            || path.Contains("media", StringComparison.Ordinal);
    }

    /// <summary>
    /// 网络层判暂停：页面里既没有 audio 元素、也读不到时间文本时（QQ音乐这类），
    /// 只能看"音频流量还来不来"。播放中每 1~3 秒必有一批音频分片请求；
    /// 超过阈值没有新分片 = 用户暂停了（或缓冲卡住），显示"已暂停"。
    /// </summary>
    private void CheckAudioIdle(BrowserTab? tab)
    {
        if (tab is null || !ReferenceEquals(_musicNetTab, tab))
        {
            return;
        }

        if (_islandKind != IslandKind.Music)
        {
            return;
        }

        if (!_netAudioAt.TryGetValue(tab, out var at))
        {
            return;
        }

        var idleMs = (DateTime.UtcNow - at).TotalMilliseconds;

        // 只做"恢复"，不做"判暂停"：
        // QQ音乐这类页面的音频分片可能走 blob:/MSE/独立进程，WebResourceResponseReceived
        // 根本收不到，一旦用"没流量 = 暂停"就会把正在播放的页面永久钉在"已暂停"
        // （2026-12-13 实测踩过）。有流量能说明"在放"，没流量说明不了"暂停"。
        if (idleMs < 800 && _islandPausedState)
        {
            // 分片又来了：用户点了继续
            _islandPausedState = false;
            IslandShowMusic();
        }
    }

    private void EnsureNetAudioTimer()
    {
        if (_netAudioTimer is not null)
        {
            return;
        }

        _netAudioTimer = DispatcherQueue.CreateTimer();
        // 600ms 一次：暂停后 2 次不变（≈1.2~1.8s）就收岛，用户要求"1-2 秒内收起"
        _netAudioTimer.Interval = TimeSpan.FromMilliseconds(600);
        _netAudioTimer.IsRepeating = true;
        _netAudioTimer.Tick += (_, _) => NetAudioTick();
        _netAudioTimer.Start();
    }

    private void NetAudioTick()
    {
        var now = DateTime.UtcNow;
        var live = _netAudioAt
            .Where(kv => (now - kv.Value).TotalSeconds < 8 && _tabs.Contains(kv.Key))
            .OrderByDescending(kv => kv.Value)
            .ToList();

        // 页面自己上报了真实 media 元素：以它为准，网络流这条不抢
        if (_musicTab is not null && live.Any(kv => ReferenceEquals(kv.Key, _musicTab)))
        {
            _musicNetTab = null;
            return;
        }

        if (live.Count == 0)
        {
            // 注意：**不能**因为"这一会儿没有新的音频请求"就收岛。
            // 整首歌被缓冲完以后就真的没有新请求了，但音乐还在放。
            // 是否停止改由"页面上的播放时间还在不在走"来判断。
            _netAudioAt.Clear();
        }

        if (_islandKind is IslandKind.Download or IslandKind.External or IslandKind.Zoom)
        {
            return;   // 优先让下载/外链提示
        }

        // 下载确认（等用户点「仍然下载 / 取消」）期间，音乐心跳一律让位，别把确认框顶掉
        if (_riskyDownloadTcs is not null)
        {
            return;
        }

        // 已经在显示网络流音乐了：只做心跳检查（时间有没有在走）
        if (_musicNetTab is not null)
        {
            // 标签被静音：按用户要求**不显示**音乐岛（但记住"还在放"，取消静音后要回来）
            if (_musicNetTab.Muted)
            {
                _netWasMuted = true;
                if (_islandKind == IslandKind.Music)
                {
                    HideIsland();
                }

                _netSuppressUntil = default;
                return;
            }

            // 从静音恢复：状态还记着，重新把岛拿回来
            if (_netWasMuted && _islandKind != IslandKind.Music)
            {
                _netWasMuted = false;
                _netSuppressUntil = default;
                IslandShowNetAudio(_netTitle);
                return;
            }

            _netWasMuted = false;

            if (!_tabs.Contains(_musicNetTab))
            {
                _musicNetTab = null;
                _netSuppressUntil = default;
                return;
            }

            var src = _musicNetTab.Core?.Source ?? "";
            if (_netUrl.Length > 0 && src.Length > 0 && !src.StartsWith(_netUrl.Split('#')[0], StringComparison.OrdinalIgnoreCase))
            {
                // 换页了：音频肯定停了
                StopMusicIsland();
                _musicNetTab = null;
                return;
            }

            // 被"已取消静音"这类瞬时提示顶掉了：等提示亮完再拿回来
            if (_islandKind is IslandKind.Muted or IslandKind.Info)
            {
                if (_netSuppressUntil == default)
                {
                    _netSuppressUntil = now.AddSeconds(2.6);
                }

                if (now >= _netSuppressUntil)
                {
                    _netSuppressUntil = default;
                    IslandShowNetAudio(_netTitle);
                }

                _ = PollNetClockAsync(_musicNetTab);
                return;
            }

            // 注意：即使当前没在显示（暂停时收掉了），也继续读时钟 —— 一旦时间又走动，
            // 就说明用户重新点了播放，自动把岛拿回来。
            // 同一标签又来了新的音频请求：可能是换歌，顺手刷一下歌名（3 秒节流）
            if (live.Any(kv => ReferenceEquals(kv.Key, _musicNetTab)))
            {
                if (!_netAudioTitleAt.TryGetValue(_musicNetTab, out var lastAt)
                    || (now - lastAt).TotalSeconds > 3)
                {
                    _netAudioTitleAt[_musicNetTab] = now;
                    _ = RefreshNetAudioTitleAsync();
                }
            }

            _ = PollNetClockAsync(_musicNetTab);
            return;
        }

        if (live.Count == 0)
        {
            return;
        }

        var tab = live[0].Key;
        // 只有在完全不知道歌名时才用标签页标题兜底：
        // 否则每次播放分片都会把"真歌名"覆盖成标签页名（切回标签就变名的那个 bug）
        var title = !string.IsNullOrWhiteSpace(_netSongTitle)
            ? _netSongTitle
            : (string.IsNullOrWhiteSpace(tab.Title) ? "正在播放音频" : tab.Title!);

        // 播放器换了歌名/标题变化时刷新一次（节流 3 秒，避免每帧刷新文字）
        var needTitle = !_netAudioTitleAt.TryGetValue(tab, out var lastTitleAt)
                        || (now - lastTitleAt).TotalSeconds > 3;

        _musicNetTab = tab;
        _netUrl = tab.Core?.Source ?? "";
        _netClock = "";
        _netStuck = 0;
        _netAudioTitleAt[tab] = now;
        IslandShowNetAudio(title);
    }

    /// <summary>读页面上的播放时间（MM:SS）。时间不动 = 暂停/播完 → 收岛。</summary>
    private async System.Threading.Tasks.Task PollNetClockAsync(BrowserTab tab)
    {
        if (_netPolling)
        {
            return;
        }

        var core = tab.Core;
        if (core is null)
        {
            return;
        }

        _netPolling = true;
        try
        {
            // 首选：系统媒体会话（QQ音乐这类"页面里没有播放器"的站点只有它靠得住）
            if (SmtcBridge.Has)
            {
                if (ReferenceEquals(_musicNetTab, tab))
                {
                    _netSongTitle = SmtcBridge.Title;
                    _musicDurSec = SmtcBridge.Dur > 0 ? SmtcBridge.Dur : _musicDurSec;
                    _musicPosSec = SmtcBridge.CurrentPos();
                    _musicPosAt = DateTime.UtcNow;
                    _lastNetPos = _musicPosSec;
                    _netStuck = 0;

                    if (!SmtcBridge.Playing)
                    {
                        if (!_islandPausedState)
                        {
                            IslandShowPaused();
                        }
                    }
                    else
                    {
                        if (_islandPausedState)
                        {
                            _islandPausedState = false;
                        }

                        if (_islandKind == IslandKind.Music)
                        {
                            IslandShowMusic();
                        }
                    }
                }

                return;
            }

            var raw = await core.ExecuteScriptAsync(NetClockScript);
            var text = Unquote(raw);
            if (string.IsNullOrWhiteSpace(text) || text == "null")
            {
                // 页面没给时间（QQ音乐这类）：改用音频流量判暂停/恢复
                CheckAudioIdle(tab);
                return;
            }

            // 判定标准从"整串文字变没变"改成"**当前进度秒数**走不走"，
            // 否则页面刷新歌词/重排 DOM 时抓到的串会短暂只剩时长（07:32 不动），
            // 被误判成暂停（明明在放却显示"已暂停"）。
            bool gotPos = UpdateMusicProgressFromClock(text);
            if (!gotPos)
            {
                _netStuck = 0;   // 这一拍没拿到进度：不做判断
            }
            else if (Math.Abs(_musicPosSec - _lastNetPos) < 0.5)
            {
                _netStuck++;
            }
            else
            {
                _netStuck = 0;
                _lastNetPos = _musicPosSec;
                _netClock = text;

                // 时间又在走了：如果岛还停在"已暂停"，切回播放态
                if (_islandPausedState && ReferenceEquals(_musicNetTab, tab) && _islandKind != IslandKind.Zoom)
                {
                    _islandPausedState = false;
                    IslandShowMusic();
                }

                // 时间又走了：说明用户重新点了播放（之前可能是被暂停收掉的）
                if (ReferenceEquals(_musicNetTab, tab) && _islandKind != IslandKind.Music
                    && _islandKind is not (IslandKind.Download or IslandKind.External or IslandKind.Zoom))
                {
                    _netSuppressUntil = default;
                    IslandShowNetAudio(_netTitle);
                }
            }

            // 连续 2 次（约 2 秒）时间都不动 → 认定暂停：保留岛并显示 ▶，
            // 真正收起交给"切标签 / 关页 / 点 ✕ / 播完（时钟归零）"。
            if (_netStuck >= 3 && ReferenceEquals(_musicNetTab, tab) && _islandKind == IslandKind.Music)
            {
                IslandShowPaused();
            }

            // 文本判据与流量判据同时生效，谁先有结论用谁
            CheckAudioIdle(tab);

            // 切歌/换曲后页面不会主动通知我们：每 ~3 秒重新抓一次歌名，
            // 这样标题和"暂停态"都能跟上（否则会一直停在上一首 / 暂停）。
            if (++_netTitleTick >= 5)
            {
                _netTitleTick = 0;
                _ = RefreshNetAudioTitleAsync();
            }
        }
        catch
        {
            // 页面跨域/已卸载：忽略
        }
        finally
        {
            _netPolling = false;
        }
    }

        private const string NetClockScript = """
        (() => {
          // 只认"贴在视口底部"的播放条：先找到含 " - "（歌名 - 歌手）的底部叶子节点，
          // 再在它的父两层容器里取时间码。这样歌单列表里的静态时长不会混进来。
          const h = innerHeight || 800;
          const leaves = document.querySelectorAll('*');
          let anchor = null;
          for (let i = 0; i < leaves.length; i++) {
            const e = leaves[i];
            if (e.children && e.children.length) continue;
            const t = (e.textContent || '').trim();
            if (t.length < 5 || t.length > 90) continue;
            const r = e.getBoundingClientRect();
            if (r.width <= 0 || r.height <= 0 || r.top < h * 0.70) continue;
            if (t.indexOf(' - ') > 0) anchor = e;
          }
          if (!anchor) return '';
          const scopes = [anchor.parentElement, anchor.parentElement && anchor.parentElement.parentElement];
          const times = [];
          for (const sc of scopes) {
            if (!sc) continue;
            const nodes = sc.querySelectorAll('*');
            for (let i = 0; i < nodes.length && times.length < 4; i++) {
              const t = (nodes[i].textContent || '').trim();
              if (/^\d{1,2}:\d{2}$/.test(t) && times.indexOf(t) < 0) times.push(t);
            }
            if (times.length >= 2) break;
          }
          return times.join('|');
        })();
        """;

    private static string _islandKeyOfNet(BrowserTab tab) => "net:" + tab.Id;

    /// <summary>网络流驱动的音乐岛：没有真实元素，用合成频谱。</summary>
    private void IslandShowNetAudio(string title)
    {
        if (!MusicIslandEnabled)
        {
            return;
        }

        _netTitle = title;
        _musicPlaying = true;
        // 站点名（"QQ音乐-千万正版音乐…" 这种）对用户没意义：
        // 太长、或跟标签页标题一样、或含站点关键词，就退化成"正在播放音频 + 域名"。
        var host = "";
        try
        {
            host = new Uri(_musicNetTab?.Address ?? "").Host;
        }
        catch
        {
            host = "";
        }

        var looksLikeSiteName = title.Length > 24
                                || title.Contains("千万正版", StringComparison.Ordinal)
                                || title.Contains("无损", StringComparison.Ordinal)
                                || title.Contains("官方", StringComparison.Ordinal)
                                || (!string.IsNullOrEmpty(host) && title.Contains(host, StringComparison.OrdinalIgnoreCase));

        if (looksLikeSiteName)
        {
            _musicTitle = "正在播放音频";
            _musicArtist = string.IsNullOrEmpty(host) ? "音频流播放中" : host;
        }
        else
        {
            _musicTitle = Shorten(title);
            _musicArtist = "音频流播放中";
        }

        _musicKey = title;
        _musicDismissed = false;
        _specReal = false;

        // 只在这个标签是当前标签时才显示
        RefreshIslandForActiveTab();

        // 顺手问一下页面真正的歌名（QQ 这类站点 title 是站点名，没意义）
        _ = RefreshNetAudioTitleAsync();
    }

    private static string Shorten(string s)
        => string.IsNullOrEmpty(s) ? s : (s.Length > 26 ? s[..26] + "…" : s);

    private async System.Threading.Tasks.Task RefreshNetAudioTitleAsync()
    {
        var tab = _musicNetTab;
        var core = tab?.Core;
        if (tab is null || core is null)
        {
            return;
        }

        try
        {
            var raw = await core.ExecuteScriptAsync(NetTitleScript);
            var text = Unquote(raw);
            if (string.IsNullOrWhiteSpace(text) || text == "null")
            {
                return;
            }

            text = Shorten(text.Trim());
            _netSongTitle = text;   // 记住了：之后任何兜底都不会再盖掉它

            if (text == _musicTitle || !ReferenceEquals(_musicNetTab, tab) || _islandKind != IslandKind.Music)
            {
                return;
            }

            _netTitle = text;
            _musicTitle = text;
            SetIslandText(_musicTitle, _musicArtist, subtitleVisible: true);
        }
        catch
        {
            // 拿不到就算了，保留原标题
        }
    }

    private static string Unquote(string json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return "";
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? "";
        }
        catch
        {
            return json.Trim('"');
        }
    }

        private const string NetTitleScript = """
        (() => {
          // 播放条上的 "歌名 - 歌手" 是页面上唯一可靠的曲目信息（DOM 里没有 audio 元素）。
          // 只扫视口底部 30%，取最长的一条，避免命中歌单行。
          const h = innerHeight || 800;
          const leaves = document.querySelectorAll('*');
          let best = '';
          for (let i = 0; i < leaves.length; i++) {
            const e = leaves[i];
            if (e.children && e.children.length) continue;
            const t = (e.textContent || '').trim();
            if (t.length < 5 || t.length > 90) continue;
            if (t.indexOf(' - ') <= 0) continue;
            const r = e.getBoundingClientRect();
            if (r.width <= 0 || r.height <= 0 || r.top < h * 0.70) continue;
            if (t.length > best.length) best = t;
          }
          return best;
        })();
        """;

    private void ForgetNetworkAudio(BrowserTab tab)
    {
        _netAudioAt.Remove(tab);
        _netAudioTitleAt.Remove(tab);
        if (ReferenceEquals(_musicNetTab, tab))
        {
            _musicNetTab = null;
            if (_islandKind == IslandKind.Music)
            {
                StopMusicIsland();
            }
        }
    }
}
