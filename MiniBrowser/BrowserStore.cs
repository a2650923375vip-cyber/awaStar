using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace MiniBrowser;

/// <summary>一条浏览历史。同一个 URL 只留一条，重复访问累加 Visits。</summary>
internal sealed class HistoryEntry
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public int Visits { get; set; } = 1;
    public DateTimeOffset LastVisit { get; set; } = DateTimeOffset.Now;
}

/// <summary>一条书签。</summary>
internal sealed class BookmarkEntry
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
}

/// <summary>新标签页「组件模式」里的一个常用网站图标。</summary>
internal sealed class ShortcutEntry
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>图标底色，形如 #7AA2F7；留空则按网址自动取色。</summary>
    public string Color { get; set; } = "";
}

/// <summary>浏览器设置。全部走 JSON 落盘，改一项就整体保存。</summary>
internal sealed class BrowserSettings
{
    /// <summary>bing / bingcn / google / baidu / ddg / sogou / zhihu</summary>
    public string SearchEngine { get; set; } = "bing";

    /// <summary>记录浏览历史。</summary>
    public bool SaveHistory { get; set; } = true;

    /// <summary>启动时直接恢复上次的标签（关掉时仍然只在崩溃后询问）。</summary>
    public bool RestoreLastSession { get; set; }

    /// <summary>地址栏联机搜索建议（不联机也能用本地历史补全）。</summary>
    public bool OnlineSuggest { get; set; } = true;

    /// <summary>是否把标签页组（名字/颜色/折叠）写进 session.json，重启后还在。默认关。</summary>
    public bool SaveTabGroups { get; set; }

    /// <summary>拖拽标签到另一个标签上＝加入它的组（开着会关掉"拖动重排标签"）。默认关。</summary>
    public bool DragToGroup { get; set; }

    // ── 性能优化（0.0.2）──
    /// <summary>非活动标签多少分钟后休眠（0＝永不休眠）。</summary>
    // 0 = 永不休眠（默认的"高性能模式"：不省内存、不冻结后台标签）
    public int TabSleepMinutes { get; set; } = 0;

    /// <summary>永不休眠的域名（包含匹配，一行一个）。</summary>
    public List<string>? TabSleepWhitelist { get; set; } = new();

    /// <summary>节能模式：系统省电开启时，后台标签 2 分钟就休眠。</summary>
    public bool EnergySaver { get; set; } = false;

    /// <summary>游戏加速：检测到游戏时降低 WebView2 优先级并立刻休眠非活动标签。</summary>
    public bool GameBoost { get; set; } = false;

    /// <summary>启动时预热 WebView2 运行时。</summary>
    public bool PreloadPages { get; set; } = true;

    /// <summary>性能检测器：标签内存超过阈值时用灵动岛建议休眠/关闭。</summary>
    public bool PerfDetector { get; set; } = true;

    /// <summary>性能建议的内存阈值（MB）。</summary>
    public int PerfHintMb { get; set; } = 1200;

    /// <summary>下载目录，空 = 系统"下载"文件夹。</summary>
    public string DownloadFolder { get; set; } = "";

    /// <summary>DevTools 分栏上次的宽度，0 = 用默认值。</summary>
    public double DevToolsWidth { get; set; }

    // ── 密码和自动填充 ──

    /// <summary>内核（Chromium）自己保存密码。WebView2 默认 false。</summary>
    public bool PasswordAutosave { get; set; }

    /// <summary>用本应用自己的密码库自动填充登录表单。</summary>
    public bool PasswordAutofill { get; set; } = true;

    /// <summary>内核的表单自动填充（地址、姓名这类非密码字段）。</summary>
    public bool GeneralAutofill { get; set; } = true;

    // ── 灵动岛 ──

    /// <summary>显示灵动岛（页面顶部悬浮的状态胶囊）。</summary>
    public bool ShowIsland { get; set; } = true;

    /// <summary>测试功能总开关：默认关。关着的时候下面所有实验功能一律不生效。</summary>
    public bool LabEnabled { get; set; }

    /// <summary>音乐灵动岛（实验功能）：QQ音乐网页版这类站点只显示"正在播放音频"，暂停检测不可用。</summary>
    public bool LabMusicIsland { get; set; }

    /// <summary>AI 助手侧边栏（实验功能）：总开关打开后才在「更多」菜单出现入口。</summary>
    public bool LabAiPanel { get; set; } = true;

    /// <summary>AI 侧边栏上次选择的服务 id（doubao / kimi / deepseek / gpt），空 = 显示选择页。</summary>
    public string AiPanelProvider { get; set; } = "";

    /// <summary>
    /// 更新源地址：GitHub releases API 或一个静态 JSON（见 MainWindow.Update.cs 的解析分支）。
    /// 默认指向本项目的 Release；只在用户手动点「检查更新」时才请求，没有任何自动轮询。
    /// </summary>
        /// <summary>已废弃：更新源固定为 GitHub + 内置服务器，不再由用户配置。</summary>
        public string UpdateUrl { get; set; } = "";

    /// <summary>float = 页面顶部悬浮；titlebar = 标题栏；toolbar = 工具栏下方右侧。</summary>
    public string IslandPosition { get; set; } = "float";

    /// <summary>任务结束后自动收起的秒数。</summary>
    public int IslandAutoHideSeconds { get; set; } = 3;

    // ── 隐私、搜索和服务 ──

    /// <summary>off / basic / balanced / strict，对应内核的跟踪防护四档。</summary>
    public string TrackingPrevention { get; set; } = "balanced";

    /// <summary>发送 Do Not Track 请求头。</summary>
    public bool DoNotTrack { get; set; }

    // ── 外观 ──

    /// <summary>system / light / dark，浏览器界面主题。</summary>
    public string Theme { get; set; } = "system";

    /// <summary>窗口背景材质：none / mica / micaAlt / acrylic / acrylicThin。</summary>
    public string Backdrop { get; set; } = "none";

    /// <summary>auto / light / dark，页面读取到的配色方案。</summary>
    public string PageColorScheme { get; set; } = "auto";

    /// <summary>页面默认缩放，1.0 = 100%。</summary>
    public double PageZoom { get; set; } = 1.0;

    /// <summary>新标签页背景：空 = 默认星空；否则是壁纸目录里的相对路径（如 动态/x.mp4）。</summary>
    public string NewTabWallpaper { get; set; } = "";

    /// <summary>新标签页布局：simple（只要时钟+搜索）/ widgets（组件看板）。</summary>
    public string NewTabLayout { get; set; } = "simple";
  /// <summary>新标签页网格布局（JSON 数组：type/w/h/cfg），空=用内置默认</summary>
  public string NewTabGrid { get; set; } = "";

    /// <summary>
    /// 允许"直接唤起外部应用"的站点（Edge 里那个"始终允许"勾选后的效果）。
    /// </summary>
    public List<string> ExternalAllowedHosts { get; set; } = new();

    /// <summary>组件模式里用户自己加的常用网站。</summary>
    public List<ShortcutEntry> Shortcuts { get; set; } = new();

    /// <summary>显示左下角链接预览条 / 允许内核自带快捷键 / 允许左右滑动返回。</summary>
    public bool StatusBar { get; set; }

    public bool KernelAccelerators { get; set; } = true;

    public bool SwipeNavigation { get; set; } = true;

    // ── 语言 ──

    /// <summary>网页语言偏好（Accept-Language + 页面 locale）。</summary>
    public string Language { get; set; } = "system";

    /// <summary>程序界面语言：system / zh-CN / en-US。</summary>
    public string UiLanguage { get; set; } = "system";

    // ── 字体 ──

    /// <summary>界面字体（标题栏/标签/菜单）+ 内置页字体。取值见 Fonts.All 的 Id。</summary>
    public string UiFont { get; set; } = "system";

    /// <summary>等宽字体（密码明文、键值、日志一类）。</summary>
    public string MonoFont { get; set; } = "mono:system";

    /// <summary>是否强制把界面字体套到第三方网页上（默认关，风险见设置页说明）。</summary>
    public bool ForceWebFont { get; set; }

    // ── 系统和性能 ──

    /// <summary>硬件加速。改了要重启（WebView2 进程启动参数）。</summary>
    public bool HardwareAcceleration { get; set; } = true;

    /// <summary>标签页在后台闲置时挂起，省内存。</summary>
    // 旧版"后台标签页挂起"开关。高性能模式默认关，避免和新版「后台标签页休眠」重复打架
    public bool SleepTabs { get; set; } = false;

    // ── 网络代理 ──

    /// <summary>代理模式：system（跟随系统）/ direct（直连，不走任何代理）/ manual（手动）。改了要重启。</summary>
    public string ProxyMode { get; set; } = "system";

    /// <summary>手动代理地址，形如 http://127.0.0.1:7897 或 socks5://127.0.0.1:1080。</summary>
    public string ProxyServer { get; set; } = "";
}

internal sealed class BrowserData
{
    public List<HistoryEntry> History { get; set; } = new();
    public List<BookmarkEntry> Bookmarks { get; set; } = new();
    public BrowserSettings Settings { get; set; } = new();
}

/// <summary>
/// 本地库：历史记录 + 书签 + 设置，一个 JSON 文件搞定，不引第三方依赖。
/// 全部方法都要求调用方在 UI 线程（只有一个读写者，省掉锁的复杂度）。
/// </summary>
internal static class BrowserStore
{
    private const int MaxHistory = 5000;

    private static readonly string Dir = AppPaths.Root;

    private static readonly string FilePath = Path.Combine(Dir, "data.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        // 中文标题不要被转成 \uXXXX，直接落原文，方便排查
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static BrowserData? _data;
    private static DispatcherQueueTimer? _saveTimer;

    public static BrowserData Data
    {
        get
        {
            if (_data is null)
                _data = Load();

            return _data;
        }
    }

    public static BrowserSettings Settings => Data.Settings;

    // ───────────────────────── 落盘 ─────────────────────────

    private static BrowserData Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new BrowserData();

            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json))
                return new BrowserData();

            var data = JsonSerializer.Deserialize<BrowserData>(json, JsonOptions);
            if (data is null)
                return new BrowserData();

            data.History ??= new List<HistoryEntry>();
            data.Bookmarks ??= new List<BookmarkEntry>();
            data.Settings ??= new BrowserSettings();

            // 老文件里可能缺字段，用默认值补齐
            data.Settings.SearchEngine = string.IsNullOrWhiteSpace(data.Settings.SearchEngine)
                ? "bing" : data.Settings.SearchEngine;
            data.Settings.TrackingPrevention = string.IsNullOrWhiteSpace(data.Settings.TrackingPrevention)
                ? "balanced" : data.Settings.TrackingPrevention;
            data.Settings.Theme = string.IsNullOrWhiteSpace(data.Settings.Theme)
                ? "system" : data.Settings.Theme;
            data.Settings.PageColorScheme = string.IsNullOrWhiteSpace(data.Settings.PageColorScheme)
                ? "auto" : data.Settings.PageColorScheme;
        data.Settings.Language = string.IsNullOrWhiteSpace(data.Settings.Language)
            ? "system" : data.Settings.Language;
        data.Settings.UiLanguage = string.IsNullOrWhiteSpace(data.Settings.UiLanguage)
            ? "system" : data.Settings.UiLanguage;
            if (data.Settings.PageZoom < 0.25 || data.Settings.PageZoom > 5)
                data.Settings.PageZoom = 1.0;

            return data;
        }
        catch
        {
            // 文件坏了不能让浏览器起不来：从空白库开始（原文件留一份 .bad 方便排查）
            try
            {
                if (File.Exists(FilePath))
                    File.Move(FilePath, FilePath + ".bad", overwrite: true);
            }
            catch
            {
                // 忽略
            }

            return new BrowserData();
        }
    }

    /// <summary>改动后调用；800ms 内的多次改动合并成一次写盘。</summary>
    public static void SaveSoon()
    {
        var queue = DispatcherQueue.GetForCurrentThread();
        if (queue is null)
        {
            Save();
            return;
        }

        if (_saveTimer is null)
        {
            _saveTimer = queue.CreateTimer();
            _saveTimer.Interval = TimeSpan.FromMilliseconds(800);
            _saveTimer.IsRepeating = false;
            _saveTimer.Tick += (_, _) => Save();
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>立即写盘（关窗时用）。先写临时文件再替换，避免半截文件。</summary>
    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(Data, JsonOptions);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);

            if (File.Exists(FilePath))
                File.Replace(tmp, FilePath, null);
            else
                File.Move(tmp, FilePath);
        }
        catch
        {
            // 写盘失败不影响浏览
        }
    }

    // ───────────────────────── 历史 ─────────────────────────

    /// <summary>记一次访问。内部页面（minibrowser.local）不记。</summary>
    public static void AddVisit(string? url, string? title)
    {
        if (!Settings.SaveHistory) return;
        if (!IsRecordable(url)) return;

        var key = url!.Trim();
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? key : title!.Trim();

        var existing = Data.History.FirstOrDefault(
            h => string.Equals(h.Url, key, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Visits++;
            existing.LastVisit = DateTimeOffset.Now;
            if (!string.IsNullOrWhiteSpace(cleanTitle))
                existing.Title = cleanTitle;

            Data.History.Remove(existing);
            Data.History.Insert(0, existing);
        }
        else
        {
            Data.History.Insert(0, new HistoryEntry
            {
                Url = key,
                Title = cleanTitle,
                Visits = 1,
                LastVisit = DateTimeOffset.Now,
            });
        }

        if (Data.History.Count > MaxHistory)
            Data.History.RemoveRange(MaxHistory, Data.History.Count - MaxHistory);

        SaveSoon();
    }

    private static bool IsRecordable(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
        if (url.Contains("minibrowser.local", StringComparison.OrdinalIgnoreCase)) return false;
        if (url.Contains("devtools://", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>地址栏补全用：按标题/URL 模糊匹配，前缀命中优先，其次访问次数。</summary>
    public static List<HistoryEntry> QueryHistory(string? text, int limit = 8)
    {
        var needle = (text ?? "").Trim();
        if (needle.Length == 0)
            return Data.History.Take(limit).ToList();

        return Data.History
            .Where(h => h.Url.Contains(needle, StringComparison.OrdinalIgnoreCase)
                        || h.Title.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.Url.StartsWith(needle, StringComparison.OrdinalIgnoreCase) ? 2
                : h.Title.StartsWith(needle, StringComparison.OrdinalIgnoreCase) ? 2 : 1)
            .ThenByDescending(h => h.Visits)
            .ThenByDescending(h => h.LastVisit)
            .Take(limit)
            .ToList();
    }

    public static void RemoveHistory(string url)
    {
        Data.History.RemoveAll(h => string.Equals(h.Url, url, StringComparison.OrdinalIgnoreCase));
        SaveSoon();
    }

    public static void ClearHistory()
    {
        Data.History.Clear();
        SaveSoon();
    }

    // ───────────────────────── 书签 ─────────────────────────

    public static bool IsBookmarked(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Data.Bookmarks.Any(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>有就删、没有就加，返回操作后是否处于"已收藏"。</summary>
    public static bool ToggleBookmark(string? url, string? title)
    {
        if (!IsRecordable(url)) return false;

        var key = url!.Trim();
        var existing = Data.Bookmarks.FirstOrDefault(
            b => string.Equals(b.Url, key, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            Data.Bookmarks.Remove(existing);
            SaveSoon();
            return false;
        }

        Data.Bookmarks.Insert(0, new BookmarkEntry
        {
            Url = key,
            Title = string.IsNullOrWhiteSpace(title) ? key : title!.Trim(),
            Created = DateTimeOffset.Now,
        });

        SaveSoon();
        return true;
    }

    public static void RemoveBookmark(string url)
    {
        Data.Bookmarks.RemoveAll(b => string.Equals(b.Url, url, StringComparison.OrdinalIgnoreCase));
        SaveSoon();
    }

    public static List<BookmarkEntry> QueryBookmarks(string? text)
    {
        var needle = (text ?? "").Trim();
        if (needle.Length == 0)
            return Data.Bookmarks.ToList();

        return Data.Bookmarks
            .Where(b => b.Url.Contains(needle, StringComparison.OrdinalIgnoreCase)
                        || b.Title.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // ───────────────────────── 设置 ─────────────────────────

    /// <summary>按 key 写设置，返回是否是被认识的 key。</summary>
    public static bool SetSetting(string key, string value)
    {
        var s = Settings;
        switch (key)
        {
            case "searchEngine":
                s.SearchEngine = string.IsNullOrWhiteSpace(value) ? "bing" : value.Trim();
                break;
            case "saveHistory":
                s.SaveHistory = value is "1" or "true" or "True";
                break;
            case "restoreLastSession":
                s.RestoreLastSession = value is "1" or "true" or "True";
                break;
            case "onlineSuggest":
                s.OnlineSuggest = value is "1" or "true" or "True";
                break;
            case "saveTabGroups":
                s.SaveTabGroups = value is "1" or "true" or "True";
                break;
            case "dragToGroup":
                s.DragToGroup = value is "1" or "true" or "True";
                break;
            case "tabSleepMinutes":
                if (int.TryParse(value, out var mins)) s.TabSleepMinutes = Math.Clamp(mins, 0, 1440);
                break;
            case "energySaver":
                s.EnergySaver = value is "1" or "true" or "True";
                break;
            case "gameBoost":
                s.GameBoost = value is "1" or "true" or "True";
                break;
            case "preloadPages":
                s.PreloadPages = value is "1" or "true" or "True";
                break;
            case "perfDetector":
                s.PerfDetector = value is "1" or "true" or "True";
                break;
            case "perfHintMb":
                if (int.TryParse(value, out var mb)) s.PerfHintMb = Math.Clamp(mb, 100, 4000);
                break;
            case "tabSleepWhitelist":
                s.TabSleepWhitelist = (value ?? "")
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                break;
            case "downloadFolder":
                s.DownloadFolder = value ?? "";
                break;
            case "devToolsWidth":
                s.DevToolsWidth = double.TryParse(value, out var devToolsWidth) ? devToolsWidth : 0;
                break;
            case "passwordAutosave":
                s.PasswordAutosave = IsTrue(value);
                break;
            case "passwordAutofill":
                s.PasswordAutofill = IsTrue(value);
                break;
            case "generalAutofill":
                s.GeneralAutofill = IsTrue(value);
                break;
            case "trackingPrevention":
                s.TrackingPrevention = value is "off" or "basic" or "balanced" or "strict"
                    ? value : "balanced";
                break;
            case "doNotTrack":
                s.DoNotTrack = IsTrue(value);
                break;
            case "theme":
                s.Theme = value is "light" or "dark" ? value : "system";
                break;
            case "backdrop":
                s.Backdrop = value is "mica" or "micaAlt" or "acrylic" or "acrylicThin"
                    ? value : "none";
                break;
            case "pageColorScheme":
                s.PageColorScheme = value is "light" or "dark" ? value : "auto";
                break;
            case "pageZoom":
                if (double.TryParse(value, out var zoom) && zoom >= 0.25 && zoom <= 5)
                    s.PageZoom = zoom;
                break;
            case "statusBar":
                s.StatusBar = IsTrue(value);
                break;
            case "kernelAccelerators":
                s.KernelAccelerators = IsTrue(value);
                break;
            case "swipeNavigation":
                s.SwipeNavigation = IsTrue(value);
                break;
            case "language":
                s.Language = string.IsNullOrWhiteSpace(value) ? "system" : value.Trim();
                break;
            case "uiLanguage":
                s.UiLanguage = string.IsNullOrWhiteSpace(value) ? "system" : value.Trim();
                break;
            case "hardwareAcceleration":
                s.HardwareAcceleration = IsTrue(value);
                break;
            case "sleepTabs":
                s.SleepTabs = IsTrue(value);
                break;
            case "proxyMode":
                s.ProxyMode = value switch
                {
                    "direct" => "direct",
                    "manual" => "manual",
                    _ => "system",
                };
                break;
            case "proxyServer":
                s.ProxyServer = (value ?? "").Trim();
                break;
            case "newTabWallpaper":
                s.NewTabWallpaper = (value ?? "").Trim();
                break;

            case "newTabGrid":
            s.NewTabGrid = value ?? "";
            break;

          case "newTabLayout":
                s.NewTabLayout = value == "widgets" ? "widgets" : "simple";
                break;

            case "uiFont":
                s.UiFont = string.IsNullOrWhiteSpace(value) ? "system" : value.Trim();
                break;

            case "monoFont":
                s.MonoFont = string.IsNullOrWhiteSpace(value) ? "mono:system" : value.Trim();
                break;

            case "forceWebFont":
                s.ForceWebFont = IsTrue(value);
                break;

        case "showIsland":
            s.ShowIsland = IsTrue(value);
            break;

        case "labEnabled":
            s.LabEnabled = IsTrue(value);
            break;

        case "labMusicIsland":
            s.LabMusicIsland = IsTrue(value);
            break;

        case "labAiPanel":
            s.LabAiPanel = IsTrue(value);
            break;

        case "aiPanelProvider":
            s.AiPanelProvider = (value ?? "").Trim();
            break;

            case "islandPosition":
                s.IslandPosition = value switch
                {
                    "titlebar" => "titlebar",
                    "toolbar" => "toolbar",
                    _ => "float",
                };
                break;

            case "islandAutoHide":
                if (int.TryParse(value, out var hideSec))
                {
                    s.IslandAutoHideSeconds = Math.Clamp(hideSec, 1, 30);
                }
                break;
            default:
                return false;
        }

        SaveSoon();
        return true;
    }

    private static bool IsTrue(string? value)
        => value is "1" or "true" or "True" or "on";
}
