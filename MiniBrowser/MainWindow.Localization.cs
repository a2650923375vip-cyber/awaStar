using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

/// <summary>
/// 语言切换：程序界面语言（XAML chrome）与网页语言（Accept-Language / navigator.language）都做实时。
/// 网页语言走 CDP + 文档级脚本注入，因此不需要重启；内核自带 UI 仍需下次启动。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>把 "system" 解析成具体语言代码。</summary>
    private static string ResolveLanguage(string? setting, string fallback = Localization.Zh)
    {
        if (!string.IsNullOrWhiteSpace(setting) && !setting.Equals("system", StringComparison.OrdinalIgnoreCase))
            return setting.Trim();

        // 用 CurrentUICulture：它反映"用户的显示语言偏好"；
        // ApplicationLanguages.Languages[0] 是清单里声明的语言顺序，中文系统上也可能排在英文后面。
        try
        {
            var ui = System.Globalization.CultureInfo.CurrentUICulture.Name;
            if (!string.IsNullOrWhiteSpace(ui)) return ui;
        }
        catch
        {
            // 取不到就用默认
        }

        return fallback;
    }

    /// <summary>程序界面语言：跟随设置，实时套用。</summary>
    private void ApplyUiLanguage()
    {
        var lang = ResolveLanguage(BrowserStore.Settings.UiLanguage);
        Localization.Set(lang);
        ApplyLanguage();   // 文案重排
        _ = PushUiLanguageToInternalPagesAsync();
    }

    /// <summary>把当前界面语言推给已打开的内置页（设置 / 新标签页），让页面文案也实时切换。</summary>
    private async Task PushUiLanguageToInternalPagesAsync()
    {
        var js = $"window.__awaStarSetLang && window.__awaStarSetLang('{Localization.Current}');";
        foreach (var tab in _tabs.ToList())
        {
            if (tab.Core is not { } core) continue;
            var url = tab.Address ?? "";
            if (!url.StartsWith("https://minibrowser.local/", StringComparison.OrdinalIgnoreCase)) continue;
            try { await core.ExecuteScriptAsync(js); }
            catch { /* 页还没加载好，等它自己 init 时会带上 uiLang */ }
        }
    }

    /// <summary>把 T(key) 的文案铺到窗口各处。语言变化时会被再次调用。</summary>
    private void ApplyLanguage()
    {
        try
        {
            ToolTipService.SetToolTip(BackBtn, Localization.T("back"));
            ToolTipService.SetToolTip(ForwardBtn, Localization.T("forward"));
            ToolTipService.SetToolTip(ReloadBtn, Localization.T("reload"));
            ToolTipService.SetToolTip(HomeBtn, Localization.T("home"));
            ToolTipService.SetToolTip(BookmarkBtn, Localization.T("bookmarkTip"));
            ToolTipService.SetToolTip(ExtBtn, Localization.T("extTip"));
            ToolTipService.SetToolTip(MenuBtn, Localization.T("moreTip"));
            ToolTipService.SetToolTip(DownloadBtn, Localization.T("downloadTip"));

            AddressBar.PlaceholderText = Localization.T("addressPlaceholder");

            if (MenuBtn.Flyout is MenuFlyout menu)
            {
                var items = menu.Items.OfType<MenuFlyoutItem>().ToList();
                var keys = new[] { "newPrivateTab", "openFile", "history", "bookmarks", "find", "aiPanel", "devtools", "devtoolsWindow", "settings" };
                for (var i = 0; i < items.Count && i < keys.Length; i++)
                    items[i].Text = Localization.T(keys[i]);
            }
            MoreToolsMenuItem.Text = Localization.T("moreTools");
            TaskManagerMenuItem.Text = Localization.T("taskManager");
            ZoomInMenuItem.Text = Localization.T("zoomIn");
            ZoomOutMenuItem.Text = Localization.T("zoomOut");
            ZoomResetMenuItem.Text = Localization.T("zoomReset");
            UpdateZoomMenuText();
            ApplyTaskManagerLanguage();

            ExtEmptyHint.Text = Localization.T("extEmpty");
            ExtManageBtn.Content = Localization.T("extManage");
            ExtGetMoreBtn.Content = Localization.T("extGetMore");
            DownloadEmpty.Text = Localization.T("downloadEmpty");

            // 新标签页的标签标题
            foreach (var tab in _tabs)
            {
                if (tab.Title is null || tab.Title.Length == 0)
                    tab.Title = Localization.T("newTab");
            }
        }
        catch
        {
            // 界面还没建好时调用会 NRE，忽略即可（下次 Changed 会再来一次）
        }
    }

    /// <summary>网页语言：改写 Accept-Language + navigator.language，并重载所有标签。</summary>
    private async Task ApplyWebLanguageAsync()
    {
        var lang = ResolveLanguage(BrowserStore.Settings.Language, Localization.Zh);

        // Accept-Language 带 q 权重，主语言排第一
        var accept = lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? $"{lang},zh;q=0.9,en;q=0.8"
            : $"{lang},{lang.Split('-')[0]};q=0.9,zh-CN;q=0.8";

        var langsJson = JsonSerializer.Serialize(new[] { lang, lang.Split('-')[0], "en" });
        var navJs = $@"(function(){{
    try {{
        Object.defineProperty(navigator, 'language', {{ get: function () {{ return '{lang}'; }}, configurable: true }});
        Object.defineProperty(navigator, 'languages', {{ get: function () {{ return {langsJson}; }}, configurable: true }});
    }} catch (e) {{ }}
}})();";

        foreach (var tab in _tabs.ToList())
        {
            if (tab.Core is not { } core) continue;

            try
            {
                await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
                var payload = JsonSerializer.Serialize(new
                {
                    headers = new Dictionary<string, string> { ["Accept-Language"] = accept },
                });
                await core.CallDevToolsProtocolMethodAsync("Network.setExtraHTTPHeaders", payload);
                await core.AddScriptToExecuteOnDocumentCreatedAsync(navJs);
                core.Reload();
            }
            catch
            {
                // 某个标签还没初始化好就跳过，其它标签继续
            }
        }
    }
}
