using System;
using System.Linq;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;

namespace MiniBrowser;

/// <summary>
/// 网页内容区的右键菜单。
///
/// 为什么要自己做：WebView2 用的是 Chromium 原生菜单，而**"转到此链接"是 Edge 的定制项**，
/// Chromium/Chrome 本身没有。用户从 Edge 转过来会觉得"少了一项"，所以这里接管
/// ContextMenuRequested，自绘一套 WinUI 菜单：跟随应用主题，顺序贴近 Edge。
///
/// 接管范围：所有场景都由这里出菜单（Handled = true），包括空白处——所以下面必须
/// 覆盖到"空白/链接/图片/选中文本/输入框"每一种，不能出现点了右键什么都没有的情况。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>右键事件里的参数快照：先把数据抠成纯 CLR 值，再挂 deferral 建菜单。</summary>
    private sealed record PageMenuData(
        string? Link,
        string? Selection,
        string? Source,
        bool IsImage,
        bool IsEditable,
        int X,
        int Y);

    private void WireContextMenu(BrowserTab tab, CoreWebView2 core)
    {
        // 不走 CoreWebView2.ContextMenuRequested：
        // 实测该事件的 args.ContextMenuTarget 一读就抛 E_UNEXPECTED（「在意外的时间调用了方法」），
        // 换 deferral 顺序、换 UI 线程派发都一样。所以改成页面内 contextmenu 拦截 +
        // postMessage 回传数据，宿主只负责弹 WinUI 菜单，完全不碰那套 args。
        _ = core.AddScriptToExecuteOnDocumentCreatedAsync(ContextMenuScript);
    }

    /// <summary>页面里的右键探针：把落点信息抠出来发回宿主，并压掉 Chromium 自己的菜单。</summary>
    private const string ContextMenuScript = """
(function () {
  if (window.__awaCtxHooked) return;
  window.__awaCtxHooked = 1;
  function editable(el) {
    return !!el && (el.isContentEditable === true || /^(INPUT|TEXTAREA)$/.test(el.tagName || ''));
  }
  document.addEventListener('contextmenu', function (ev) {
    try {
      var t = ev.target;
      var a = t && t.closest ? t.closest('a[href]') : null;
      var sel = '';
      try { sel = String(window.getSelection() || '').trim(); } catch (e) { }
      var img = t && t.tagName === 'IMG' ? (t.currentSrc || t.src || '') : '';
      var canEdit = editable(t);
      // 输入框/可编辑区必须交回 Chromium：原生菜单里有剪切/复制/粘贴/全选，
      // 我们的菜单给不了这些，接管了反而更难用。
      if (canEdit) return;
      if (!a && !sel && !img) return;   // 空白处也不接管，交回默认菜单
      // 传对象而不是 JSON.stringify：宿主那边按 "WebMessageAsJson 以 { 开头" 认命令，
      // 发字符串会变成 "\"{\\\"cmd\\\"...}\"" 被当成快捷键文本吞掉。
      window.chrome.webview.postMessage({
        cmd: 'ctxmenu',
        x: Math.round(ev.clientX),
        y: Math.round(ev.clientY),
        link: a ? a.href : '',
        sel: sel,
        img: img || '',
        editable: canEdit
      });
      ev.preventDefault();   // 通道通了：压掉 Chromium 菜单，改由宿主弹
    } catch (e) {
      if (window.__awaCtxLog) window.__awaCtxLog(String(e && e.message || e));
    }
  }, true);
})();
""";

    /// <summary>页面发来右键请求：在落点弹我们自己的菜单。</summary>
    private void ShowPageMenuAt(BrowserTab tab, PageMenuData data)
    {
        ShowPageMenu(tab, data, () => { });
    }

    /// <summary>真正建菜单并弹出（必须在 UI 线程调用）。</summary>
    private void ShowPageMenu(BrowserTab tab, PageMenuData data, Action done)
    {
        try
        {
            var flyout = BuildPageMenu(tab, data);
            flyout.Closed += (_, _) =>
            {
                done();
            };

            // 坐标是页面 CSS 像素（= DIP），直接当菜单锚点；高 DPI 下 XAML 自己换算
            ExtLog($"[menu] built={flyout.Items.Count} loc={data.X},{data.Y} xamlRoot={(tab.View.XamlRoot is null ? "null" : "ok")}");

            flyout.ShowAt(tab.View, new FlyoutShowOptions
            {
                Position = new Windows.Foundation.Point(data.X, data.Y),
            });
            ExtLog("[menu] shown");
        }
        catch (Exception ex)
        {
            ExtLog($"[menu] 弹出失败: {ex.GetType().Name} {ex.Message}");
            // 没接管成功就放掉 deferral：宁可让 Chromium 弹原生菜单，也不要右键没反应
            done();
        }
    }

    private MenuFlyout BuildPageMenu(BrowserTab tab, PageMenuData data)
    {
        var core = tab.Core;
        var flyout = new MenuFlyout();

        var selection = (data.Selection ?? string.Empty).Trim();
        var link = data.Link;
        var source = data.Source;
        var isImage = data.IsImage;

        // 段与段之间才加分隔线：空段不留下多余的横杠
        var pendingSeparator = false;
        void Section()
        {
            if (flyout.Items.Count > 0) pendingSeparator = true;
        }
        void Add(string text, Action action)
        {
            if (pendingSeparator)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                pendingSeparator = false;
            }

            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    ExtLog($"[menu] {text} 失败: {ex.Message}");
                }
            };
            flyout.Items.Add(item);
        }

        // ── 链接：Edge 的"转到此链接"就在这一段 ──
        if (!string.IsNullOrWhiteSpace(link))
        {
            var url = link!;
            Add("转到此链接", () => NavigateInTab(tab, url));
            Add("在新标签页中打开链接", () => CreateTab(url, select: true));
            Add("复制链接地址", () => CopyToClipboard(url));
            Section();
        }

        // ── 选中的文字本身就是个网址（用户说的"选中链接"多半是这种） ──
        if (selection.Length > 0)
        {
            var picked = UrlFromSelection(selection);
            if (picked is not null &&
                (link is null || !string.Equals(picked, link, StringComparison.OrdinalIgnoreCase)))
            {
                var label = ShortenForMenu(picked, 44);
                Add("转到 " + label, () => NavigateInTab(tab, picked));
                Add("在新标签页中打开 " + label, () => CreateTab(picked, select: true));
                Section();
            }
        }

        // ── 图片 ──
        if (isImage && !string.IsNullOrWhiteSpace(source))
        {
            var img = source!;
            Add("在新标签页中打开图片", () => CreateTab(img, select: true));
            Add("复制图片地址", () => CopyToClipboard(img));
            Section();
        }

        // ── 选中文本 ──
        if (selection.Length > 0)
        {
            Add("复制", () => CopyToClipboard(selection));

            var engineId = BrowserStore.Settings.SearchEngine;
            var engineName = Engines.FirstOrDefault(x => x.Id == engineId).Name ?? "必应";
            Add("用" + engineName + "搜索“" + ShortenForMenu(selection, 16) + "”",
                () => CreateTab(SearchUrlFor(selection, engineId), select: true));

            Add("复制为纯文本", () => CopyToClipboard(selection));
            Section();
        }

        // ── 输入框 / 可编辑区域 ──
        if (data.IsEditable && core is not null)
        {
            Add("撤销", () => PressCtrlAsync(core, 'z'));
            Add("剪切", () => PressCtrlAsync(core, 'x'));
            Add("复制", () => PressCtrlAsync(core, 'c'));
            Add("粘贴", () => PressCtrlAsync(core, 'v'));
            Add("全选", () => PressCtrlAsync(core, 'a'));
            Section();
        }

        // ── 通用 ──
        // 后退/前进能不能点，要等菜单真的要弹出时再查：
        // 在 ContextMenuRequested 的调用栈里读 core.CanGoBack 会踩重入限制（E_UNEXPECTED）。
        var back = new MenuFlyoutItem { Text = "后退", IsEnabled = false };
        back.Click += (_, _) =>
        {
            try { tab.Core?.GoBack(); }
            catch (Exception ex) { ExtLog($"[menu] 后退失败: {ex.Message}"); }
        };
        flyout.Items.Add(back);

        var forward = new MenuFlyoutItem { Text = "前进", IsEnabled = false };
        forward.Click += (_, _) =>
        {
            try { tab.Core?.GoForward(); }
            catch (Exception ex) { ExtLog($"[menu] 前进失败: {ex.Message}"); }
        };
        flyout.Items.Add(forward);

        flyout.Opening += (_, _) =>
        {
            try
            {
                back.IsEnabled = tab.Core?.CanGoBack == true;
                forward.IsEnabled = tab.Core?.CanGoForward == true;
            }
            catch (Exception ex)
            {
                ExtLog($"[menu] 导航状态读取失败: {ex.Message}");
            }
        };

        Add("重新加载", () => ReloadTab(tab));
        Add("查看页面源代码", () => ViewPageSource(tab));
        Add("检查", () =>
        {
            if (!ReferenceEquals(_active, tab) && tab.Item is not null)
                Tabs.SelectedItem = tab.Item;
            OpenDevTools();
        });

        return flyout;
    }

    // ───────────────────────── 菜单动作 ─────────────────────────

    /// <summary>让指定标签跳转（菜单里的"转到…"都走这里；当前标签跟 Edge 一样就地跳）。</summary>
    private void NavigateInTab(BrowserTab tab, string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        if (tab.Core is null)
        {
            tab.PendingUrl = url;
            tab.Address = url;
            return;
        }

        tab.Core.Navigate(url);
    }

    private void ViewPageSource(BrowserTab tab)
    {
        var url = tab.Core?.Source;
        if (string.IsNullOrWhiteSpace(url))
            url = tab.Address;

        if (string.IsNullOrWhiteSpace(url))
            return;

        CreateTab("view-source:" + url, select: true);
    }

    private static void CopyToClipboard(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception ex)
        {
            ExtLog($"[menu] 复制失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 输入框里的撤销/剪切/复制/粘贴/全选：WebView2 没有公开的编辑命令 API，
    /// 用 CDP 发一次 Ctrl+字母 最省事（modifiers=2 就是 Ctrl）。
    /// </summary>
    private async void PressCtrlAsync(CoreWebView2 core, char key)
    {
        try
        {
            var lower = char.ToLowerInvariant(key).ToString();
            var vk = char.ToUpperInvariant(key);
            var body = "{\"type\":\"%TYPE%\",\"modifiers\":2,\"key\":\"" + lower +
                       "\",\"code\":\"Key" + vk + "\",\"windowsVirtualKeyCode\":" + (int)vk +
                       ",\"nativeVirtualKeyCode\":" + (int)vk + "}";

            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", body.Replace("%TYPE%", "keyDown"));
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", body.Replace("%TYPE%", "keyUp"));
        }
        catch (Exception ex)
        {
            ExtLog($"[menu] 编辑命令 Ctrl+{key} 失败: {ex.Message}");
        }
    }

    // ───────────────────────── 小工具 ─────────────────────────

    /// <summary>菜单里的长文本要截断，否则菜单会被撑到屏幕外。</summary>
    private static string ShortenForMenu(string text, int max)
    {
        var flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
        if (flat.Length <= max) return flat;
        return flat[..(max - 1)] + "…";
    }

    /// <summary>
    /// 把选中的文字当网址试一次：http(s)://、www.、裸域名（含 TLD 判断）。
    /// 不像网址就返回 null，菜单里不会出现"转到 …"。
    /// </summary>
    private static string? UrlFromSelection(string text)
    {
        var t = text.Trim();
        if (t.Length < 4 || t.Length > 2048) return null;
        if (t.Contains(' ') || t.Contains('\t')) return null;
        if (t.Contains('@')) return null;   // 邮箱，不是网址

        if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(t, UriKind.Absolute, out var abs) ? abs.ToString() : null;
        }

        if (t.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate("https://" + t, UriKind.Absolute, out var www) ? www.ToString() : null;
        }

        // 裸域名：最后一段（TLD）必须是 2-24 位纯字母
        var host = t.Split('/', 2)[0];
        var dot = host.LastIndexOf('.');
        if (dot <= 0 || dot == host.Length - 1) return null;

        var tld = host[(dot + 1)..];
        if (tld.Length is < 2 or > 24 || !tld.All(char.IsLetter)) return null;

        return Uri.TryCreate("https://" + t, UriKind.Absolute, out var bare) ? bare.ToString() : null;
    }
}
