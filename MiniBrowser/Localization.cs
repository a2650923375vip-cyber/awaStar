using System;
using System.Collections.Generic;

namespace MiniBrowser;

/// <summary>
/// 极简本地化：两张字典（简体中文 / English），界面文案全部走 T(key)。
/// 没有用 .resw，是因为要在运行时切语言而不重启 —— XAML 的 x:Uid 只会在加载时解析一次。
/// </summary>
internal static class Localization
{
    public const string Zh = "zh-CN";
    public const string En = "en-US";

    /// <summary>当前界面语言（可运行时修改）。</summary>
    public static string Current { get; private set; } = Zh;

    /// <summary>语言变化后触发，窗口据此重排文案。</summary>
    public static event EventHandler? Changed;

    public static void Set(string? lang)
    {
        var next = string.Equals(lang, En, StringComparison.OrdinalIgnoreCase) ? En : Zh;
        if (next == Current) return;
        Current = next;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static string T(string key)
    {
        var table = Current == En ? EnTable : ZhTable;
        return table.TryGetValue(key, out var value) ? value : key;
    }

    public static string F(string key, params object[] args)
    {
        try { return string.Format(T(key), args); }
        catch { return T(key); }
    }

    private static readonly Dictionary<string, string> ZhTable = new()
    {
        ["appName"] = "awaStar",
        ["back"] = "后退 (Alt+左)",
        ["forward"] = "前进 (Alt+右)",
        ["reload"] = "刷新 (F5)",
        ["home"] = "主页",
        ["addressPlaceholder"] = "输入网址或搜索内容",
        ["bookmarkTip"] = "收藏此页 (Ctrl+D)",
        ["extTip"] = "扩展",
        ["moreTip"] = "更多",
        ["downloadTip"] = "下载 (Ctrl+J)",
        ["newTab"] = "新标签页",
        ["newPrivateTab"] = "新建无痕标签",
        ["openFile"] = "打开文件...",
        ["history"] = "历史记录",
        ["bookmarks"] = "收藏夹",
        ["find"] = "页内查找",
        ["aiPanel"] = "AI 助手",
        ["devtools"] = "开发者工具",
        ["devtoolsWindow"] = "开发者工具（独立窗口）",
        ["moreTools"] = "更多工具",
        ["taskManager"] = "浏览器任务管理器",
        ["taskManagerSubtitle"] = "查看每个标签页、子帧和浏览器进程的资源占用 · 每秒自动刷新",
        ["taskManagerSearch"] = "搜索任务（标题 / 域名 / 进程 ID）",
        ["taskManagerRefresh"] = "刷新",
        ["taskManagerEnd"] = "结束任务",
        ["taskManagerEndTip"] = "结束所选的标签页或子帧任务（会关闭所属标签页）",
        ["taskManagerClose"] = "关闭 (Esc)",
        ["taskManagerColTask"] = "任务",
        ["taskManagerColMemory"] = "内存",
        ["taskManagerColCpu"] = "CPU",
        ["taskManagerColNetwork"] = "网络",
        ["taskManagerColPid"] = "进程 ID",
        ["taskManagerTab"] = "标签页：{0}",
        ["taskManagerSubframe"] = "子帧：{0}",
        ["taskManagerPreload"] = "预加载的 UI 呈现器",
        ["taskManagerBrowser"] = "浏览器",
        ["taskManagerGpu"] = "GPU 进程",
        ["taskManagerUtility"] = "实用工具",
        ["taskManagerSandbox"] = "沙盒助手",
        ["taskManagerPlugin"] = "插件进程",
        ["taskManagerPluginBroker"] = "插件代理",
        ["taskManagerOther"] = "其他进程",
        ["taskManagerCount"] = "共 {0} 个任务",
        ["taskManagerRefreshing"] = "正在读取任务…",
        ["taskManagerNoMatches"] = "没有匹配的任务",
        ["zoomCurrent"] = "缩放：{0}",
        ["zoomIn"] = "放大 (+10%)",
        ["zoomOut"] = "缩小 (-10%)",
        ["zoomReset"] = "重置为 100%",
        ["settings"] = "设置",
        ["extPanelTitle"] = "扩展",
        ["extEmpty"] = "还没有安装扩展",
        ["extManage"] = "管理扩展",
        ["extGetMore"] = "获取扩展",
        ["extBlocked"] = "不允许在 {0} 上使用扩展",
        ["extStop"] = "停用",
        ["extEnable"] = "启用",
        ["extUninstall"] = "卸载",
        ["extPin"] = "固定在工具栏",
        ["extUnpin"] = "取消固定",
        ["extOpenTip"] = "打开扩展的操作页面",
        ["downloadTitle"] = "下载",
        ["downloadPauseAll"] = "暂停/继续全部",
        ["downloadClearDone"] = "清除已完成",
        ["downloadOpenFolder"] = "打开下载文件夹",
        ["downloadEmpty"] = "还没有下载",
        ["findPlaceholder"] = "在页面中查找",
        ["findPrev"] = "上一个 (Shift+Enter)",
        ["findNext"] = "下一个 (Enter)",
        ["findClose"] = "关闭 (Esc)",
        ["devtoolsHeader"] = "开发者工具",
        ["devtoolsClose"] = "关闭 (F12)",
        ["crashTitle"] = "上次没有正常退出",
        ["crashBody"] = "检测到浏览器上次是异常崩溃退出的，是否恢复上一次打开的 {0} 个标签页？",
        ["crashRestore"] = "恢复",
        ["crashDismiss"] = "不用了",
        ["pageCrashed"] = "网页进程异常退出",
        ["tabMuted"] = "此标签已静音",
    };

    private static readonly Dictionary<string, string> EnTable = new()
    {
        ["appName"] = "awaStar",
        ["back"] = "Back (Alt+Left)",
        ["forward"] = "Forward (Alt+Right)",
        ["reload"] = "Reload (F5)",
        ["home"] = "Home",
        ["addressPlaceholder"] = "Search or enter address",
        ["bookmarkTip"] = "Bookmark this page (Ctrl+D)",
        ["extTip"] = "Extensions",
        ["moreTip"] = "More",
        ["downloadTip"] = "Downloads (Ctrl+J)",
        ["newTab"] = "New tab",
        ["newPrivateTab"] = "New InPrivate tab",
        ["openFile"] = "Open file...",
        ["history"] = "History",
        ["bookmarks"] = "Favorites",
        ["find"] = "Find in page",
        ["aiPanel"] = "AI assistant",
        ["devtools"] = "Developer tools",
        ["devtoolsWindow"] = "Developer tools (separate window)",
        ["moreTools"] = "More tools",
        ["taskManager"] = "Browser task manager",
        ["taskManagerSubtitle"] = "Memory and CPU usage for every tab, subframe and browser process · refreshes every second",
        ["taskManagerSearch"] = "Search tasks (title / domain / process ID)",
        ["taskManagerRefresh"] = "Refresh",
        ["taskManagerEnd"] = "End task",
        ["taskManagerEndTip"] = "End the selected tab or subframe task (closes its tab)",
        ["taskManagerClose"] = "Close (Esc)",
        ["taskManagerColTask"] = "Task",
        ["taskManagerColMemory"] = "Memory",
        ["taskManagerColCpu"] = "CPU",
        ["taskManagerColNetwork"] = "Network",
        ["taskManagerColPid"] = "Process ID",
        ["taskManagerTab"] = "Tab: {0}",
        ["taskManagerSubframe"] = "Subframe: {0}",
        ["taskManagerPreload"] = "Preloaded UI presenter",
        ["taskManagerBrowser"] = "Browser",
        ["taskManagerGpu"] = "GPU process",
        ["taskManagerUtility"] = "Utility",
        ["taskManagerSandbox"] = "Sandbox helper",
        ["taskManagerPlugin"] = "Plugin process",
        ["taskManagerPluginBroker"] = "Plugin broker",
        ["taskManagerOther"] = "Other process",
        ["taskManagerCount"] = "{0} task(s)",
        ["taskManagerRefreshing"] = "Reading tasks…",
        ["taskManagerNoMatches"] = "No matching tasks",
        ["zoomCurrent"] = "Zoom: {0}",
        ["zoomIn"] = "Zoom in (+10%)",
        ["zoomOut"] = "Zoom out (-10%)",
        ["zoomReset"] = "Reset to 100%",
        ["settings"] = "Settings",
        ["extPanelTitle"] = "Extensions",
        ["extEmpty"] = "No extensions installed",
        ["extManage"] = "Manage extensions",
        ["extGetMore"] = "Get extensions",
        ["extBlocked"] = "Extensions are not allowed on {0}",
        ["extStop"] = "Disable",
        ["extEnable"] = "Enable",
        ["extUninstall"] = "Remove",
        ["extPin"] = "Pin to toolbar",
        ["extUnpin"] = "Unpin",
        ["extOpenTip"] = "Open the extension popup",
        ["downloadTitle"] = "Downloads",
        ["downloadPauseAll"] = "Pause/resume all",
        ["downloadClearDone"] = "Clear completed",
        ["downloadOpenFolder"] = "Open downloads folder",
        ["downloadEmpty"] = "No downloads yet",
        ["findPlaceholder"] = "Find in page",
        ["findPrev"] = "Previous (Shift+Enter)",
        ["findNext"] = "Next (Enter)",
        ["findClose"] = "Close (Esc)",
        ["devtoolsHeader"] = "Developer tools",
        ["devtoolsClose"] = "Close (F12)",
        ["crashTitle"] = "Last session ended unexpectedly",
        ["crashBody"] = "The browser closed abnormally last time. Restore the {0} tab(s) you had open?",
        ["crashRestore"] = "Restore",
        ["crashDismiss"] = "Not now",
        ["pageCrashed"] = "Page process crashed",
        ["tabMuted"] = "Tab is muted",
    };
}
