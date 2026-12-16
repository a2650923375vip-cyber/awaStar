using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace MiniBrowser;

/// <summary>地址栏下拉里的一条候选。</summary>
internal sealed class SuggestionItem
{
    public string Kind { get; init; } = "history";

    /// <summary>主标题（历史/书签是页面标题，搜索是搜索词）。</summary>
    public string Title { get; init; } = "";

    /// <summary>副标题（URL、来源说明等）。</summary>
    public string Detail { get; init; } = "";

    /// <summary>选中后填进地址栏的文本。</summary>
    public string InsertText { get; init; } = "";

    /// <summary>回车后真正要打开的地址。</summary>
    public string Url { get; init; } = "";

    public string Glyph { get; init; } = "\uE81C";
}

/// <summary>
/// 历史 / 书签 / 设置 / 地址栏补全 / 页面内查找 / DevTools。
/// 内置页面（history.html 等）通过 postMessage 跟这里通信用 JSON 协议。
/// </summary>
public sealed partial class MainWindow
{
    // ── 内置页面地址 ───────────────────────────────────────
    private const string HistoryPage = "https://" + NewTabHost + "/history.html";
    private const string BookmarksPage = "https://" + NewTabHost + "/bookmarks.html";
    private const string SettingsPage = "https://" + NewTabHost + "/settings.html";

    /// <summary>搜索引擎表：地址栏搜索、设置页、新标签页共用同一份 id。</summary>
    private static readonly (string Id, string Name, string Template)[] Engines =
    {
        ("bing",   "必应",        "https://www.bing.com/search?q={0}"),
        ("bingcn", "必应 中国",   "https://cn.bing.com/search?q={0}"),
        ("google", "Google",     "https://www.google.com/search?q={0}"),
        ("baidu",  "百度",        "https://www.baidu.com/s?wd={0}"),
        ("ddg",    "DuckDuckGo",  "https://duckduckgo.com/?q={0}"),
        ("sogou",  "搜狗",        "https://www.sogou.com/web?query={0}"),
        ("zhihu",  "知乎",        "https://www.zhihu.com/search?type=content&q={0}"),
    };

    /// <summary>当前搜索引擎的搜索模板，NormalizeInput 用它拼搜索地址。</summary>
    private static string _searchTemplate = Engines[0].Template;

    private static readonly HttpClient SuggestHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _suggestTimer;
    private CancellationTokenSource? _suggestCts;
    private string _pendingSuggestText = "";

    private bool _suppressSuggest;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _localSuggestTimer;
    private string _pendingLocalText = "";
    private bool _imeComposing;
    private bool _imeHooked;

    // ───────────────────────── 地址栏小工具 ─────────────────────────

    /// <summary>选中地址栏里的全部文字（AutoSuggestBox 内部 TextBox 不在公开 API 上，走视觉树找）。</summary>
    private void SelectAllAddress()
    {
        try
        {
            FindChild<TextBox>(AddressBar)?.SelectAll();
        }
        catch { /* 模板还没生成 */ }
    }

    private static T? FindChild<T>(Microsoft.UI.Xaml.DependencyObject? root) where T : Microsoft.UI.Xaml.DependencyObject
    {
        if (root is null) return null;

        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;

            var nested = FindChild<T>(child);
            if (nested is not null) return nested;
        }

        return null;
    }

    // ───────────────────────── 初始化 ─────────────────────────

    private void InitLibrary()
    {
        ApplySettings();

        // 地址栏补全的初始化（事件本身在 XAML 里挂）
        AddressBar.TextMemberPath = nameof(SuggestionItem.InsertText);
        AddressBar.Loaded += (_, _) => EnsureImeHook();
        EnsureImeHook();

        HideFindBar();
    }

    /// <summary>把设置同步到运行期（搜索模板等）。</summary>
    private void ApplySettings()
    {
        var engine = Engines.FirstOrDefault(e => e.Id == BrowserStore.Settings.SearchEngine);
        if (engine.Template is null)
            engine = Engines[0];

        _searchTemplate = engine.Template;

        // 主题可能刚被改过，标题栏按钮配色跟着重算一次
        ApplyTitleBarTheme();

        // 测试功能：AI 助手入口是否出现（总开关 + 子开关）
        UpdateAiPanelGate();
    }

    private static string SearchUrlFor(string text, string engineId)
    {
        var template = Engines.FirstOrDefault(e => e.Id == engineId).Template ?? Engines[0].Template;
        return string.Format(template, Uri.EscapeDataString(text));
    }

    // ───────────────────────── 地址栏补全 ─────────────────────────

    private void AddressBar_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressSuggest)
            return;

        // 只有用户输入才弹候选；程序回填地址时不弹
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            if (sender.IsSuggestionListOpen)
                sender.IsSuggestionListOpen = false;
            _localSuggestTimer?.Stop();
            return;
        }

        EnsureImeHook();

        _pendingLocalText = sender.Text ?? "";

        // 输入法还在组合（拼音没上屏）时不要动下拉：
        // 每敲一个字母都重设 ItemsSource 会把下拉关掉再打开，
        // 看起来就是"闪"，而且会打断输入法组合，字打不进去。
        if (_imeComposing)
            return;

        QueueLocalSuggest();
    }

    /// <summary>挂上输入法组合事件（AutoSuggestBox 内部 TextBox 不在公开 API 上）。</summary>
    private void EnsureImeHook()
    {
        if (_imeHooked) return;

        var tb = FindChild<TextBox>(AddressBar);
        if (tb is null) return;

        _imeHooked = true;
        tb.TextCompositionStarted += (_, _) =>
        {
            _imeComposing = true;
            _localSuggestTimer?.Stop();
            _suggestTimer?.Stop();
            _suggestCts?.Cancel();
        };
        tb.TextCompositionEnded += (_, _) =>
        {
            _imeComposing = false;
            _pendingLocalText = AddressBar.Text ?? "";
            QueueLocalSuggest();
        };
    }

    /// <summary>本地候选：120ms 防抖，避免每敲一个字就重建下拉。</summary>
    private void QueueLocalSuggest()
    {
        if (_localSuggestTimer is null)
        {
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is null) return;

            _localSuggestTimer = queue.CreateTimer();
            _localSuggestTimer.Interval = TimeSpan.FromMilliseconds(120);
            _localSuggestTimer.IsRepeating = false;
            _localSuggestTimer.Tick += (_, _) => ApplyLocalSuggest();
        }

        _localSuggestTimer.Stop();
        _localSuggestTimer.Start();
    }

    private void ApplyLocalSuggest()
    {
        if (_suppressSuggest) return;

        var text = AddressBar.Text ?? "";
        if (!string.Equals(text, _pendingLocalText, StringComparison.Ordinal))
            return;

        var items = BuildLocalSuggestions(text);
        ReplaceSuggestItems(items);

        if (BrowserStore.Settings.OnlineSuggest && LooksLikeQuery(text))
            QueueOnlineSuggest(text);
        else
            _suggestCts?.Cancel();
    }

    /// <summary>换候选项。内容没变就不碰 ItemsSource，且只在开合状态真的变化时才改 IsSuggestionListOpen。</summary>
    private void ReplaceSuggestItems(List<SuggestionItem> items)
    {
        if (AddressBar.ItemsSource is List<SuggestionItem> old)
        {
            var same = old.Count == items.Count;
            for (var i = 0; same && i < items.Count; i++)
                same = string.Equals(old[i].InsertText, items[i].InsertText, StringComparison.Ordinal)
                       && string.Equals(old[i].Title, items[i].Title, StringComparison.Ordinal);

            if (same)
            {
                if (items.Count > 0 && !AddressBar.IsSuggestionListOpen)
                    AddressBar.IsSuggestionListOpen = true;
                return;
            }
        }

        AddressBar.ItemsSource = items;

        var want = items.Count > 0;
        if (want != AddressBar.IsSuggestionListOpen)
            AddressBar.IsSuggestionListOpen = want;
    }

    /// <summary>本地候选：搜索/直达 + 书签 + 历史。全部同步生成，零延迟。</summary>
    private List<SuggestionItem> BuildLocalSuggestions(string text)
    {
        var items = new List<SuggestionItem>();
        var trimmed = text.Trim();

        if (trimmed.Length == 0)
            return items;

        // 1) 第一行永远是"要对这段文字做的事"
        if (LooksLikeUrl(trimmed))
        {
            items.Add(new SuggestionItem
            {
                Kind = "open",
                Title = "打开 " + trimmed,
                Detail = "直接访问这个网址",
                InsertText = trimmed,
                Url = trimmed,
                Glyph = "\uE774", // 地球
            });
        }
        else
        {
            var engineName = Engines.FirstOrDefault(e => e.Id == BrowserStore.Settings.SearchEngine).Name ?? "必应";
            items.Add(new SuggestionItem
            {
                Kind = "search",
                Title = trimmed,
                Detail = "用" + engineName + "搜索",
                InsertText = trimmed,
                Url = SearchUrlFor(trimmed, BrowserStore.Settings.SearchEngine),
                Glyph = "\uE721", // 放大镜
            });
        }

        // 2) 书签命中（优先级高于历史）
        foreach (var mark in BrowserStore.QueryBookmarks(trimmed).Take(3))
        {
            items.Add(new SuggestionItem
            {
                Kind = "bookmark",
                Title = string.IsNullOrWhiteSpace(mark.Title) ? mark.Url : mark.Title,
                Detail = mark.Url,
                InsertText = mark.Url,
                Url = mark.Url,
                Glyph = "\uE734", // 星
            });
        }

        // 3) 历史命中
        foreach (var visit in BrowserStore.QueryHistory(trimmed, 7))
        {
            if (items.Any(i => string.Equals(i.Url, visit.Url, StringComparison.OrdinalIgnoreCase)))
                continue;

            items.Add(new SuggestionItem
            {
                Kind = "history",
                Title = string.IsNullOrWhiteSpace(visit.Title) ? visit.Url : visit.Title,
                Detail = visit.Url,
                InsertText = visit.Url,
                Url = visit.Url,
                Glyph = "\uE81C", // 时钟
            });

            if (items.Count >= 9) break;
        }

        return items;
    }

    /// <summary>联机搜索建议：300ms 防抖，失败静默（离线照样能用本地补全）。</summary>
    private void QueueOnlineSuggest(string text)
    {
        _pendingSuggestText = text;

        if (_suggestTimer is null)
        {
            var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if (queue is null) return;

            _suggestTimer = queue.CreateTimer();
            _suggestTimer.Interval = TimeSpan.FromMilliseconds(300);
            _suggestTimer.IsRepeating = false;
            _suggestTimer.Tick += (_, _) => _ = FetchOnlineSuggestAsync();
        }

        _suggestTimer.Stop();
        _suggestTimer.Start();
    }

    private async Task FetchOnlineSuggestAsync()
    {
        var text = _pendingSuggestText;
        if (string.IsNullOrWhiteSpace(text) || !LooksLikeQuery(text))
            return;

        _suggestCts?.Cancel();
        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
        _suggestCts = cts;

        List<string>? words = null;
        try
        {
            var url = "https://api.bing.com/osjson.aspx?query=" + Uri.EscapeDataString(text) + "&market=zh-CN";
            using var response = await SuggestHttp.GetAsync(url, cts.Token);
            if (response.IsSuccessStatusCode)
            {
                var payload = await response.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.ValueKind == JsonValueKind.Array
                    && doc.RootElement.GetArrayLength() > 1
                    && doc.RootElement[1].ValueKind == JsonValueKind.Array)
                {
                    words = doc.RootElement[1].EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString() ?? "")
                        .Where(s => s.Length > 0)
                        .Take(6)
                        .ToList();
                }
            }
        }
        catch
        {
            // 断网/超时/接口变更都不影响本地补全
            return;
        }

        if (words is null || words.Count == 0)
            return;

        // 用户已经改了输入就别再覆盖
        if (!string.Equals(AddressBar.Text?.Trim(), text.Trim(), StringComparison.Ordinal))
            return;

        var items = BuildLocalSuggestions(text);
        foreach (var word in words)
        {
            if (items.Any(i => string.Equals(i.Title, word, StringComparison.OrdinalIgnoreCase)))
                continue;

            items.Add(new SuggestionItem
            {
                Kind = "suggest",
                Title = word,
                Detail = "搜索建议",
                InsertText = word,
                Url = SearchUrlFor(word, BrowserStore.Settings.SearchEngine),
                Glyph = "\uE721",
            });
        }

        // 用户正在输入时别把下拉重新弹开：只在下拉已经打开的情况下换内容
        if (!AddressBar.IsSuggestionListOpen)
            return;
        if (_imeComposing)
            return;

        ReplaceSuggestItems(items);
    }

    private void AddressBar_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is not SuggestionItem item)
            return;

        // 只回填地址栏文本，不跳转（用户还能继续改）
        _suppressSuggest = true;
        sender.Text = item.InsertText;
        _suppressSuggest = false;
    }

    private void AddressBar_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var chosen = args.ChosenSuggestion as SuggestionItem;

        if (chosen is not null)
        {
            Navigate(chosen.Url);
            return;
        }

        // 用户直接敲了回车：按地址栏原文处理（网址直达 / 搜索）
        Navigate(args.QueryText);
    }

    private static bool LooksLikeUrl(string text)
    {
        if (text.Length == 0) return false;
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return true;

        var head = text.Split('/', '?', '#', ':', ' ')[0];
        return head.Contains('.') && !head.EndsWith('.');
    }

    private static bool LooksLikeQuery(string text)
        => text.Trim().Length > 0 && !LooksLikeUrl(text.Trim());

    // ───────────────────────── 书签 ─────────────────────────

    private void UpdateBookmarkButton()
    {
        var url = _active?.Core?.Source ?? _active?.Address;
        var marked = BrowserStore.IsBookmarked(url);

        BookmarkIcon.Glyph = marked ? "\uE735" : "\uE734";
        ToolTipService.SetToolTip(BookmarkBtn, marked ? "取消收藏 (Ctrl+D)" : "收藏此页 (Ctrl+D)");
    }

    private void ToggleBookmarkForActiveTab()
    {
        var tab = _active;
        var url = tab?.Core?.Source ?? tab?.Address;
        if (string.IsNullOrWhiteSpace(url))
            return;

        BrowserStore.ToggleBookmark(url, tab?.Title);
        UpdateBookmarkButton();
    }

    private void Bookmark_Click(object sender, RoutedEventArgs e) => ToggleBookmarkForActiveTab();

    // ───────────────────────── 内部页面 ─────────────────────────

    private void OpenInternalPage(string pageUrl, string? title = null)
    {
        // 已经开着就切过去，不重复开
        var existing = _tabs.FirstOrDefault(t =>
            string.Equals(t.Address, pageUrl, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Tabs.SelectedItem = existing.Item;
            return;
        }

        CreateTab(pageUrl, select: true, title: title);
    }

    private void OpenHistory_Click(object sender, RoutedEventArgs e) => OpenInternalPage(HistoryPage, "历史记录");

    private async void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
            };
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");
            picker.FileTypeFilter.Add(".pdf");

            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            CreateTab(new Uri(file.Path).AbsoluteUri, select: true);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("打开文件失败", ex.Message);
        }
    }

    private void OpenBookmarks_Click(object sender, RoutedEventArgs e) => OpenInternalPage(BookmarksPage, "收藏夹");

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenInternalPage(SettingsPage, "设置");

    private void OpenDevTools_Click(object sender, RoutedEventArgs e) => OpenDevTools();

    private void OpenDevToolsWindow_Click(object sender, RoutedEventArgs e)
    {
        HideDevTools();
        FallbackToDevToolsWindow(_active);
    }

    private void Find_Click(object sender, RoutedEventArgs e) => ShowFindBar();

    // ── 侧边内嵌 DevTools ──
    // WebView2 只暴露 OpenDevToolsWindow()（独立窗口，没有停靠参数）。
    // 想做到 Edge 那样贴在本体窗口右侧，就得自己当宿主：
    //   1) 环境里开 --remote-debugging-port=0，让 WebView2 分一个 CDP 端口；
    //   2) 端口不写死，从 Chromium 自己写的 DevToolsActivePort 里读；
    //   3) /json/list 找到当前标签对应的 page target；
    //   4) 侧边再开一个 WebView2，加载内置的 devtools:// 前端并连上这个 target。
    // 任何一步失败（比如 devtools:// 被运行时拦掉）就退回独立窗口，保证 F12 永远有反应。

    private string? _devToolsPort;

    private void OpenDevTools()
    {
        if (DevToolsPanel.Visibility == Visibility.Visible)
        {
            HideDevTools();
            return;
        }

        if (_active?.Core is null) return;
        _ = ShowDevToolsAsync();
    }

    private async Task ShowDevToolsAsync()
    {
        var tab = _active;
        if (tab?.Core is null) return;

        try
        {
            var url = await FindDevToolsTargetUrlAsync(tab);
            if (url is null)
            {
                FallbackToDevToolsWindow(tab);
                return;
            }

            var env = await SharedEnvironmentAsync();
            ShowDevToolsPanel();
            DevToolsPanel.UpdateLayout();
            await DevToolsView.EnsureCoreWebView2Async(env);
            DevToolsView.Source = new Uri(url);
            _ = SwitchDevToolsToElementsAsync();
        }
        catch
        {
            FallbackToDevToolsWindow(tab);
        }
    }

    /// <summary>
    /// 前端默认停在「欢迎」页。这里点掉它，落到「元素」面板——
    /// 只认 role=tab 的页签，不会误点欢迎页里的链接。
    /// </summary>
    private async Task SwitchDevToolsToElementsAsync()
    {
        // DevTools 的界面在 Shadow DOM 里，必须递归钻 shadowRoot 才摸得到页签。
        // 关掉「欢迎」页 + 落到「元素」面板；每轮都做，直到确认欢迎页消失。
        const string script = @"(function () {
  function collect(root, out) {
    var all = root.querySelectorAll('*');
    for (var i = 0; i < all.length; i++) {
      out.push(all[i]);
      if (all[i].shadowRoot) collect(all[i].shadowRoot, out);
    }
  }
  var nodes = [];
  collect(document, nodes);

  var report = [];

  // 1) 欢迎页里的「每次更新后显示」复选框：点掉它，之后就不会再弹
  for (var i = 0; i < nodes.length; i++) {
    var n = nodes[i];
    if (n.tagName === 'INPUT' && n.type === 'checkbox') {
      var host = n, isWelcome = false;
      for (var d = 0; d < 6 && host; d++) {
        var cn = String(host.className || '');
        if (cn.indexOf('welcome') >= 0) { isWelcome = true; break; }
        host = host.parentNode || host.host;
      }
      if (isWelcome) {
        if (n.checked) { n.click(); report.push('welcome-checkbox-off'); }
        break;
      }
    }
  }

  // 2) 找「元素 / Elements」页签按钮并真实点击（mousedown+mouseup+click 都发）
  var tab = null;
  for (var i2 = 0; i2 < nodes.length; i2++) {
    var m = nodes[i2];
    if (m.id === 'tab-elements') { tab = m; break; }
    var lab = (((m.getAttribute && m.getAttribute('aria-label')) || '') + ' ' + (m.textContent || '').trim()).trim();
    if (/^(elements|元素)$/i.test(lab)) tab = m;
  }
  if (tab) {
    try {
      tab.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
      tab.dispatchEvent(new MouseEvent('mouseup', { bubbles: true }));
      tab.dispatchEvent(new MouseEvent('click', { bubbles: true }));
      tab.click();
      report.push('click-elements');
    } catch (e) { report.push('click-err'); }
  }

  // 3) 判断欢迎页是否还在（可见性）
  var welcomeVisible = false;
  for (var i3 = 0; i3 < nodes.length; i3++) {
    var w = nodes[i3];
    var cls = String(w.className || '');
    if (cls.indexOf('welcome') >= 0 && w.getBoundingClientRect) {
      var rc = w.getBoundingClientRect();
      if (rc.width > 200 && rc.height > 200) { welcomeVisible = true; break; }
    }
  }
  report.push('welcome=' + (welcomeVisible ? 'yes' : 'no'));

  // 中间那块页面预览是 DevTools 自己的 Screencast 分栏。实测：
  // 改 inspector-view.screencast-split-view-state / 点 Toggle screencast / 隐藏对应 widget
  // 三条路都不稳定（工具条会被重建、split-view 尺寸会被覆盖），所以这里不做手脚，
  // 只保证「欢迎页关掉 + 直接落到 Elements」。想要没有预览帧就用「独立窗口」入口。
  report.push('ok');
  report.push('nodes=' + nodes.length);
  return report.join(',');
})()";

        for (var attempt = 0; attempt < 25; attempt++)
        {
            await Task.Delay(250);
            try
            {
                var result = await DevToolsView.ExecuteScriptAsync(script);
                try
                {
                    var logDir = AppPaths.Root;
                    Directory.CreateDirectory(logDir);
                    File.AppendAllText(
                        Path.Combine(logDir, "devtools-dom.log"),
                        $"attempt={attempt} {result}{Environment.NewLine}");
                }
                catch
                {
                }

                // 不在第一次成功就返回：DevTools 可能延迟把 screencast 重新打开，
                // 整个 6 秒窗口都持续兜一遍才稳。
                if (attempt == 24)
                {
                    _ = result;
                }
            }
            catch
            {
                continue;
            }
        }
    }

    /// <summary>读 Chromium 写在用户数据目录里的调试端口。</summary>
    private async Task<string?> ResolveDevToolsPortAsync()
    {
        if (_devToolsPort is not null) return _devToolsPort;

        var userData = Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER");
        if (string.IsNullOrEmpty(userData)) return null;

        var candidates = new[]
        {
            Path.Combine(userData, "EBWebView", "DevToolsActivePort"),
            Path.Combine(userData, "DevToolsActivePort"),
            Path.Combine(userData, "EBWebView", "Default", "DevToolsActivePort"),
        };

        // 文件是浏览器进程启动时写的，刚开窗那一下可能还没落盘
        for (var attempt = 0; attempt < 20; attempt++)
        {
            foreach (var file in candidates)
            {
                try
                {
                    if (!File.Exists(file)) continue;
                    var lines = File.ReadAllLines(file);
                    var port = lines.Length > 0 ? lines[0].Trim() : null;
                    if (!string.IsNullOrEmpty(port) && int.TryParse(port, out _))
                    {
                        _devToolsPort = port;
                        return port;
                    }
                }
                catch
                {
                    // 文件正被写、锁着，下一轮再试
                }
            }

            await Task.Delay(150);
        }

        return null;
    }

    /// <summary>把「当前标签页」映射成 devtools:// 前端 URL。</summary>
    private async Task<string?> FindDevToolsTargetUrlAsync(BrowserTab tab)
    {
        var port = await ResolveDevToolsPortAsync();
        if (port is null) return null;

        using var response = await SuggestHttp.GetAsync($"http://127.0.0.1:{port}/json/list");
        if (!response.IsSuccessStatusCode) return null;

        var payload = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(payload);

        var wantUrl = tab.Core?.Source;
        string? firstPage = null;
        string? matched = null;

        foreach (var target in doc.RootElement.EnumerateArray())
        {
            if (target.TryGetProperty("type", out var typeEl) && typeEl.GetString() != "page") continue;

            var id = target.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(id)) continue;

            var url = target.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
            firstPage ??= id;

            if (!string.IsNullOrEmpty(wantUrl) && !string.IsNullOrEmpty(url)
                && string.Equals(url, wantUrl, StringComparison.OrdinalIgnoreCase))
            {
                matched = id;
            }
        }

        var targetId = matched ?? firstPage;
        if (targetId is null) return null;

        return $"devtools://devtools/bundled/inspector.html?ws=127.0.0.1:{port}/devtools/page/{targetId}";
    }

    private void ShowDevToolsPanel()
    {
        var width = DefaultDevToolsWidth();

        DevToolsPanelCol.Width = new GridLength(width);
        DevToolsSplitterCol.Width = new GridLength(4);
        DevToolsSplitter.Visibility = Visibility.Visible;
        DevToolsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>DevTools 面板用一个"够宽"的默认值：一半窗口，且至少 720。</summary>
    private double DefaultDevToolsWidth()
    {
        var available = RootGrid.ActualWidth;
        var saved = BrowserStore.Settings.DevToolsWidth;
        if (saved >= 260) return Math.Clamp(saved, 260, Math.Max(260, available - 300));

        return Math.Clamp(
            Math.Max(available * 0.5, 720),
            320,
            Math.Max(320, available - 460));
    }

    private void DevToolsHeader_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var available = RootGrid.ActualWidth;
        var full = Math.Max(320, available - 240);

        // 已经是满幅就还原成默认半幅，否则铺满
        DevToolsPanelCol.Width = DevToolsPanelCol.Width.Value >= full - 8
            ? new GridLength(DefaultDevToolsWidth())
            : new GridLength(full);

        e.Handled = true;
    }

    private void HideDevTools()
    {
        DevToolsPanel.Visibility = Visibility.Collapsed;
        DevToolsSplitter.Visibility = Visibility.Collapsed;
        DevToolsPanelCol.Width = new GridLength(0);
        DevToolsSplitterCol.Width = new GridLength(0);

        try
        {
            DevToolsView.Source = new Uri("about:blank");
        }
        catch
        {
            // 还没初始化过就无所谓
        }
    }

    private void DevToolsClose_Click(object sender, RoutedEventArgs e) => HideDevTools();

    private bool _splitterDragging;
    private double _splitterStartX;
    private double _splitterStartWidth;

    private void DevToolsSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _splitterDragging = DevToolsSplitter.CapturePointer(e.Pointer);
        _splitterStartX = e.GetCurrentPoint(RootGrid).Position.X;
        _splitterStartWidth = DevToolsPanelCol.Width.Value;
        e.Handled = true;
    }

    private void DevToolsSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging) return;

        var x = e.GetCurrentPoint(RootGrid).Position.X;
        var delta = x - _splitterStartX;
        var upper = Math.Max(320, RootGrid.ActualWidth - 380);
        var width = Math.Clamp(_splitterStartWidth - delta, 260, upper);
        DevToolsPanelCol.Width = new GridLength(width);
        e.Handled = true;
    }

    private void DevToolsSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_splitterDragging) return;
        _splitterDragging = false;
        DevToolsSplitter.ReleasePointerCapture(e.Pointer);

        // 记住这次拖出来的宽度，下次打开面板直接沿用
        var width = DevToolsPanelCol.Width.Value;
        if (width >= 260)
        {
            BrowserStore.SetSetting("devToolsWidth", width.ToString("F0"));
        }

        e.Handled = true;
    }

    private void DevToolsView_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (args.IsSuccess) return;

        // devtools:// 被拦、端口不通、前端版本对不上……都走兜底
        HideDevTools();
        FallbackToDevToolsWindow(_active);
    }

    private static void FallbackToDevToolsWindow(BrowserTab? tab)
    {
        try
        {
            tab?.Core?.OpenDevToolsWindow();
        }
        catch
        {
            // 有些运行时版本连外挂 DevTools 都不许，静默失败
        }
    }

    // ───────────────────────── 页面内查找 ─────────────────────────

    private bool _findIsOpen;

    private void ShowFindBar()
    {
        _findIsOpen = true;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();

        if (!string.IsNullOrEmpty(FindBox.Text))
            _ = RunFindAsync(FindBox.Text, forward: true);
    }

    private void HideFindBar()
    {
        _findIsOpen = false;
        FindBar.Visibility = Visibility.Collapsed;
        FindCount.Text = "";
        ReturnFocusToPage();

        var core = _active?.Core;
        if (core is null) return;

        _ = core.ExecuteScriptAsync("(function(){try{window.getSelection().removeAllRanges();}catch(e){}})();");
    }

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_findIsOpen) return;

        var text = FindBox.Text ?? "";
        if (text.Length == 0)
        {
            FindCount.Text = "";
            return;
        }

        _ = RunFindAsync(text, forward: true);
    }

    private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                e.Handled = true;
                _ = RunFindAsync(FindBox.Text ?? "", forward: !IsKeyDown(VirtualKey.Shift));
                break;

            case VirtualKey.Escape:
                e.Handled = true;
                HideFindBar();
                break;

            case VirtualKey.F3:
                e.Handled = true;
                _ = RunFindAsync(FindBox.Text ?? "", forward: !IsKeyDown(VirtualKey.Shift));
                break;
        }
    }

    private void FindNext_Click(object sender, RoutedEventArgs e)
        => _ = RunFindAsync(FindBox.Text ?? "", forward: true);

    private void FindPrev_Click(object sender, RoutedEventArgs e)
        => _ = RunFindAsync(FindBox.Text ?? "", forward: false);

    private void FindClose_Click(object sender, RoutedEventArgs e) => HideFindBar();

    /// <summary>
    /// 用注入的 window.__mbFind 在页面里找文本。返回值是 JSON 字符串，需要二次解析。
    /// </summary>
    private async Task RunFindAsync(string text, bool forward)
    {
        var core = _active?.Core;
        if (core is null || string.IsNullOrEmpty(text))
        {
            FindCount.Text = "";
            return;
        }

        try
        {
            var literal = JsonSerializer.Serialize(text);
            var script =
                "(function(){try{return window.__mbFind(" + literal + "," + (forward ? "false" : "true") + ");}" +
                "catch(e){return JSON.stringify({found:false,total:0});}})()";

            var raw = await core.ExecuteScriptAsync(script);
            if (string.IsNullOrEmpty(raw))
            {
                FindCount.Text = "0/0";
                return;
            }

            // ExecuteScriptAsync 返回的是"脚本结果的 JSON"，字符串结果要再解一层
            var payload = raw;
            if (payload.Length > 1 && payload[0] == '"')
                payload = JsonSerializer.Deserialize<string>(payload) ?? "";

            using var doc = JsonDocument.Parse(payload);
            var found = doc.RootElement.TryGetProperty("found", out var f) && f.GetBoolean();
            var total = doc.RootElement.TryGetProperty("total", out var t) ? t.GetInt32() : 0;

            FindCount.Text = total == 0 ? "无结果" : (found ? $"共 {total} 处" : $"共 {total} 处（到头了）");
        }
        catch
        {
            FindCount.Text = "";
        }
    }

    // ───────────────────────── 页面 → 浏览器 的命令 ─────────────────────────

    /// <summary>内置页面发来的 JSON 命令（历史/书签/设置页共用这个入口）。</summary>
    private void HandlePageCommand(BrowserTab tab, CoreWebView2 core, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("cmd", out var cmdProp))
                return;

            var cmd = cmdProp.GetString() ?? "";

            switch (cmd)
            {
                case "init":
                    SendDataToPage(core);
                    break;

                case "media":
                    HandleMediaMessage(tab, root);
                    break;

                case "checkUpdate":
                    _ = RunUpdateCheckAsync(core);
                    break;

                case "openUpdateUrl":
                    {
                        var link = GetString(root, "url");
                        if (!string.IsNullOrWhiteSpace(link))
                            CreateTab(link, select: true);
                        break;
                    }

                case "ctxmenu":
                    {
                        // 页面里的右键探针：位置用 CSS 像素（等于 DIP），直接当菜单坐标
                        var link = GetString(root, "link");
                        var sel = GetString(root, "sel");
                        var img = GetString(root, "img");
                        ShowPageMenuAt(tab, new PageMenuData(
                            Link: string.IsNullOrWhiteSpace(link) ? null : link,
                            Selection: string.IsNullOrWhiteSpace(sel) ? null : sel,
                            Source: string.IsNullOrWhiteSpace(img) ? null : img,
                            IsImage: !string.IsNullOrWhiteSpace(img),
                            IsEditable: root.TryGetProperty("editable", out var ed) && ed.ValueKind == JsonValueKind.True,
                            X: root.TryGetProperty("x", out var px) ? px.GetInt32() : 0,
                            Y: root.TryGetProperty("y", out var py) ? py.GetInt32() : 0));
                        break;
                    }

                case "set":
                    {
                        var key = GetString(root, "key");
                        var value = GetString(root, "value");
                          if (BrowserStore.SetSetting(key, value))
                          {
                              ApplySettings();
                              // 只有真正影响窗口外观的键才动 chrome：
                              // 重建 SystemBackdrop / 重设 RequestedTheme 会让标题栏和工具条黑一帧，
                              // 之前连「切换新标签页布局」都会走一遍，看起来就是标题栏在闪。
                              if (key is "theme") ApplyPreferences();
                              if (key is "backdrop") ApplyBackdrop();
                              SyncEngineToOpenNewTabs();

                            // 语言是"实时"的：界面文案立即重排，网页语言立即改写并重载
                            if (key is "uiLanguage") ApplyUiLanguage();
                            if (key is "language") _ = ApplyWebLanguageAsync();
                            // 壁纸同样实时：直接推给各内置页，不用重开标签
                            if (key is "newTabWallpaper") _ = PushWallpaperToPagesAsync(value);
                            // 新标签页布局重置：清掉存储并让已打开的 newtab 立刻回到默认
                            if (key is "newTabGrid")
                            {
                                foreach (var nt in _tabs)
                                {
                                    if (nt.Core != null &&
                                        nt.Address != null &&
                                        nt.Address.Contains("newtab.html", StringComparison.OrdinalIgnoreCase))
                                        _ = nt.Core.ExecuteScriptAsync("window.__awaGrid && window.__awaGrid.reload('')");
                                }
                            }

                            // 字体：内置页立即换，XAML 界面要重启才生效 → 问一句要不要马上重启
                            if (key is "uiFont" or "monoFont")
                            {
                                _ = PushFontToPagesAsync();
                                var changed = key is "uiFont"
                                    ? BrowserStore.Settings.UiFont
                                    : BrowserStore.Settings.MonoFont;
                                if (!string.Equals(changed, _fontAtStartup, StringComparison.OrdinalIgnoreCase))
                                    _ = OfferRestartForFontAsync();
                            }
                            if (key is "forceWebFont") _ = ApplyForceWebFontAsync();

                            // 灵动岛：开关/位置/自动收起，改完立刻重摆
                            if (key is "showIsland" or "islandPosition" or "islandAutoHide")
                                ApplyIslandSettings();
                        }
                        SendDataToPage(core);
                        break;
                    }

                case "clearHistory":
                    BrowserStore.ClearHistory();
                    SendDataToPage(core);
                    break;

                case "delHistory":
                    BrowserStore.RemoveHistory(GetString(root, "url"));
                    SendDataToPage(core);
                    break;

                case "delBookmark":
                    BrowserStore.RemoveBookmark(GetString(root, "url"));
                    UpdateBookmarkButton();
                    SendDataToPage(core);
                    break;

                case "toggleBookmark":
                    BrowserStore.ToggleBookmark(GetString(root, "url"), GetString(root, "title"));
                    UpdateBookmarkButton();
                    SendDataToPage(core);
                    break;

                case "open":
                    {
                        var url = GetString(root, "url");
                        if (!string.IsNullOrWhiteSpace(url))
                            Navigate(url);
                        break;
                    }

                case "gridDragStart":
                    Log("[grid] dragStart cmd received");
                    StartGridDragPoll(tab);
                    break;

                case "gridDragEnd":
                    Log("[grid] dragEnd cmd received");
                    StopGridDragPoll();
                    break;

                case "gridEditMode":
                    {
                        string flag = "";
                        if (root.TryGetProperty("on", out var onEl) && onEl.ValueKind == System.Text.Json.JsonValueKind.String)
                            flag = onEl.GetString() ?? "";
                        Log("[grid] editMode=" + (flag == "1" ? "on" : "off"));
                        if (flag == "1") StartGridDragPoll(tab);
                        else StopGridDragPoll();
                    }
                    break;

                case "openUrlInNewTab":
                    {
                        var url = GetString(root, "url");
                        if (!string.IsNullOrWhiteSpace(url))
                            CreateTab(url, select: true);
                        break;
                    }

                case "addShortcut":
                    {
                        var url = (GetString(root, "url") ?? "").Trim();
                        var name = (GetString(root, "name") ?? "").Trim();
                        var color = (GetString(root, "color") ?? "").Trim();
                        if (url.Length == 0) break;
                        if (!url.Contains("://", StringComparison.Ordinal))
                            url = "https://" + url;

                        if (name.Length == 0) name = Host(url);
                        if (name.Length == 0) name = url;

                        var list = BrowserStore.Settings.Shortcuts;
                        list.RemoveAll(x => string.Equals(x.Url, url, StringComparison.OrdinalIgnoreCase));
                        list.Add(new ShortcutEntry { Name = name, Url = url, Color = color });
                        BrowserStore.Save();
                        SendDataToPage(core);
                        break;
                    }

                case "removeShortcut":
                    {
                        var url = (GetString(root, "url") ?? "").Trim();
                        if (url.Length == 0) break;
                        BrowserStore.Settings.Shortcuts.RemoveAll(
                            x => string.Equals(x.Url, url, StringComparison.OrdinalIgnoreCase));
                        BrowserStore.Save();
                        SendDataToPage(core);
                        break;
                    }

                case "devtools":
                    OpenDevTools();
                    break;

                case "pickFolder":
                    _ = PickDownloadFolderAsync(core);
                    break;

                case "clearDownloads":
                    ClearDownloadHistoryCommand();
                    SendDataToPage(core);
                    break;

                // ── 新标签页壁纸 ──
                case "openWallpaperFolder":
                    OpenWallpaperFolder();
                    break;

                case "refreshWallpapers":
                    SendDataToPage(core);
                    break;

                case "importWallpapers":
                    _ = ImportWallpapersAsync(core);
                    break;

                // ── 扩展 ──
                case "extInstall":
                    {
                        var extId = GetString(root, "id");
                        var extName = GetString(root, "name");
                        _ = InstallExtensionAsync(core, extId, extName)
                            .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => SendDataToPage(core)));
                        break;
                    }

                case "extImportLocal":
                    _ = ImportLocalExtensionsAsync(core)
                        .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => SendDataToPage(core)));
                    break;

                case "extRemove":
                    {
                        var extId = GetString(root, "id");
                        _ = UninstallExtensionAsync(core, extId)
                            .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => SendDataToPage(core)));
                        break;
                    }

                case "extEnable":
                    {
                        var extId = GetString(root, "id");
                        var enable = root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.True;
                        _ = SetExtensionEnabledAsync(core, extId, enable)
                            .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => SendDataToPage(core)));
                        break;
                    }

                case "extRefresh":
                    SendDataToPage(core);
                    break;

                case "extUpdate":
                    _ = CheckExtensionsUpdateAsync(core)
                        .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => SendDataToPage(core)));
                    break;

                case "extOptions":
                    OpenExtensionOptions(GetString(root, "id"));
                    break;

                case "extSetPermission":
                    {
                        var extId = GetString(root, "id");
                        var key = GetString(root, "key");
                        var permValue = root.TryGetProperty("value", out var pv) && pv.ValueKind == JsonValueKind.True;
                        SetExtensionPermission(core, extId, key, permValue);
                        break;
                    }

                case "extSetNotify":
                    {
                        var extId = GetString(root, "id");
                        var notifyValue = root.TryGetProperty("value", out var nv) && nv.ValueKind == JsonValueKind.True;
                        SetExtensionNotifications(core, extId, notifyValue);
                        break;
                    }

                // ── 网络错误页上的三个动作 ──
                case "errorRetry":
                    RetryFromErrorPage(tab);
                    break;

                case "errorTroubleshoot":
                    OpenNetworkTroubleshooter();
                    break;

                case "errorCopy":
                    CopyErrorDetails(root.TryGetProperty("text", out var copyProp) ? copyProp.GetString() : null);
                    break;

                default:
                    // 密码库 / 隐私 / 外观 / 语言 / 系统 / 重置 / 关于 这些命令在
                    // MainWindow.Preferences.cs 里处理，避免这个 switch 越写越长
                    HandlePreferenceCommand(tab, core, cmd, root);
                    break;
            }
        }
        catch
        {
            // 页面脚本写错不该把浏览器搞崩
        }
    }

    private static string GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>把历史/书签/设置整包推给页面。</summary>
    private void SendDataToPage(CoreWebView2 core)
    {
        try
        {
            var settings = BrowserStore.Settings;
            var payload = new
            {
                cmd = "data",
                settings = new
                {
                    searchEngine = settings.SearchEngine,
                    saveHistory = settings.SaveHistory,
                    restoreLastSession = settings.RestoreLastSession,
                    saveTabGroups = settings.SaveTabGroups,
                    dragToGroup = settings.DragToGroup,
                    onlineSuggest = settings.OnlineSuggest,
                    downloadFolder = settings.DownloadFolder,

                    tabSleepMinutes = settings.TabSleepMinutes,
                    tabSleepWhitelist = string.Join(", ", settings.TabSleepWhitelist ?? new List<string>()),
                    energySaver = settings.EnergySaver,
                    gameBoost = settings.GameBoost,
                    preloadPages = settings.PreloadPages,
                    perfDetector = settings.PerfDetector,
                    perfHintMb = settings.PerfHintMb,

                    passwordAutosave = settings.PasswordAutosave,
                    passwordAutofill = settings.PasswordAutofill,
                    generalAutofill = settings.GeneralAutofill,

                    trackingPrevention = settings.TrackingPrevention,
                    doNotTrack = settings.DoNotTrack,

                    theme = settings.Theme,
                    backdrop = settings.Backdrop,
                    pageColorScheme = settings.PageColorScheme,
                    pageZoom = settings.PageZoom,
                    statusBar = settings.StatusBar,
                    kernelAccelerators = settings.KernelAccelerators,
                    swipeNavigation = settings.SwipeNavigation,

                    language = settings.Language,
                    uiLanguage = settings.UiLanguage,
                    // 解析后的界面语言（跟随系统已经算成具体值），供内置页自行套用文案
                    uiLang = Localization.Current,

                    hardwareAcceleration = settings.HardwareAcceleration,
                    sleepTabs = settings.SleepTabs,
                    proxyMode = settings.ProxyMode,
                    proxyServer = settings.ProxyServer,
                    proxyArgs = _bootProxyArgs,

                    newTabWallpaper = settings.NewTabWallpaper,
                    newTabLayout = settings.NewTabLayout,
          newTabGrid = settings.NewTabGrid,

                    uiFont = Fonts.Find(settings.UiFont).Id,
                    uiFontStack = Fonts.Find(settings.UiFont).CssStack,
                    monoFont = Fonts.Find(settings.MonoFont, Fonts.MonoAll).Id,
                    monoFontStack = Fonts.Find(settings.MonoFont, Fonts.MonoAll).CssStack,
                    forceWebFont = settings.ForceWebFont,
                    fontFaces = Fonts.HtmlFontFaces,

                    showIsland = settings.ShowIsland,
                    islandPosition = settings.IslandPosition,
                    islandAutoHide = settings.IslandAutoHideSeconds,

                    // 测试功能专区：默认都关，只有总开关打开后子项才可用
                    labEnabled = settings.LabEnabled,
                    labMusicIsland = settings.LabMusicIsland,
                    labAiPanel = settings.LabAiPanel,
                    aiPanelProvider = settings.AiPanelProvider,

                    // 检查更新：更新源地址（用户没填就用默认的 Release 地址）
                    // 更新源固定，不给页面改：主源 GitHub，备用自己的服务器
                    updateHost = UpdateFeedHost(PrimaryUpdateFeed()),
                    updateMirror = MirrorUpdateHost(),
                    appVersion = CurrentVersionNumber(),
                },
                uiFonts = Fonts.All.Select(f => new { id = f.Id, label = f.Label, builtIn = f.BuiltIn, cssStack = f.CssStack }).ToArray(),
                monoFonts = Fonts.MonoAll.Select(f => new { id = f.Id, label = f.Label, builtIn = f.BuiltIn, cssStack = f.CssStack }).ToArray(),
                wallpaperRoot = WallpaperRoot(),
                wallpapers = ListWallpapers(),
                shortcuts = settings.Shortcuts.Select(x => new { name = x.Name, url = x.Url, color = x.Color }).ToArray(),
                recentSites = BrowserStore.Data.History
                    .Where(h => !string.IsNullOrWhiteSpace(h.Url))
                    .OrderByDescending(h => h.LastVisit)
                    .Select(h => new { url = h.Url, title = h.Title })
                    .GroupBy(x => Host(x.url))
                    .Select(g => g.First())
                    .Where(x => !string.IsNullOrEmpty(Host(x.url)))
                    .Take(8)
                    .Select(x => new { url = x.url, title = x.title, host = Host(x.url) })
                    .ToArray(),
                passwordCounts = new
                {
                    local = TryCountLocalPasswords(),
                    kernel = TryCountKernelPasswords(),
                },
                engines = Engines.Select(e => new { id = e.Id, name = e.Name }).ToArray(),
                history = BrowserStore.Data.History.Select(h => new
                {
                    url = h.Url,
                    title = h.Title,
                    visits = h.Visits,
                    last = h.LastVisit.ToUnixTimeMilliseconds(),
                }).ToArray(),
                bookmarks = BrowserStore.Data.Bookmarks.Select(b => new
                {
                    url = b.Url,
                    title = b.Title,
                    created = b.Created.ToUnixTimeMilliseconds(),
                }).ToArray(),
                extensions = SnapshotExtensions(),
            };

            var payloadJson = JsonSerializer.Serialize(payload);
            core.PostWebMessageAsJson(payloadJson);
            // 新标签页也吃同一份数据（组件看板/壁纸/布局），顺手广播给它
            PushPayloadToNewTabPages(payloadJson);
        }
        catch (Exception ex)
        {
            // 页面拿不到数据时最容易抓瞎，把原因落盘一份
            try
            {
                var logPath = AppPaths.File("payload-error.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss") + " " + ex + Environment.NewLine);
            }
            catch
            {
                // 连日志都写不了就算了
            }
        }
    }

    private static int TryCountLocalPasswords()
    {
        try { return PasswordVault.LocalCount(); }
        catch { return 0; }
    }

    private static int TryCountKernelPasswords()
    {
        try { return PasswordVault.ReadKernelEntries().Count(e => e.Error.Length == 0); }
        catch { return 0; }
    }

    /// <summary>设置里换了搜索引擎 → 已经开着的新标签页也跟着变。</summary>
    private void SyncEngineToOpenNewTabs()
    {
        foreach (var tab in _tabs)
        {
            var core = tab.Core;
            if (core is null) continue;
            if (!tab.Address.Contains("minibrowser.local", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                var json = JsonSerializer.Serialize(BrowserStore.Settings.SearchEngine);
                _ = core.ExecuteScriptAsync("window.__mbApplyEngine && window.__mbApplyEngine(" + json + ");");
            }
            catch
            {
                // 忽略
            }
        }
    }

    private async Task PickDownloadFolderAsync(CoreWebView2 core)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads,
            };
            picker.FileTypeFilter.Add("*");

            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
            {
                SendDataToPage(core);
                return;
            }

            BrowserStore.SetSetting("downloadFolder", folder.Path);
            SendDataToPage(core);
            UpdateDownloadFolderHint();
        }
        catch
        {
            SendDataToPage(core);
        }
    }

    /// <summary>取 URL 的 host，用来做图标文字与去重。</summary>
    private static string Host(string url)
    {
        try
        {
            var uri = new Uri(url);
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? uri.Host.Substring(4)
                : uri.Host;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>把同一份 payload 推给所有新标签页（组件看板、壁纸、布局都靠它）。</summary>
    private void PushPayloadToNewTabPages(string payloadJson)
    {
        foreach (var tab in _tabs.ToArray())
        {
            var core = tab.Core;
            if (core is null) continue;
            if (!(tab.Address ?? "").Contains(NewTabHost, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                core.PostWebMessageAsJson(payloadJson);
            }
            catch
            {
                // 页面还没就绪就跳过
            }
        }
    }

    private void ClearDownloadHistoryCommand()
    {
        try
        {
            ClearCompletedDownloads();
        }
        catch
        {
            // 下载中心还没初始化（理论上不会）
        }
    }
}
