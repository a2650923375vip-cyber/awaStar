using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MiniBrowser;

/// <summary>
/// 字体相关的宿主侧逻辑：推给内置页、强制网页字体、改完询问重启。
/// </summary>
public sealed partial class MainWindow
{
    private readonly string _fontAtStartup =
        BrowserStore.Settings.UiFont + "|" + BrowserStore.Settings.MonoFont;

    private bool _fontDialogShown;

    /// <summary>把当前字体推给所有内置页（新标签页/设置/历史/收藏），实时生效。</summary>
    private async Task PushFontToPagesAsync()
    {
        var ui = Fonts.Find(BrowserStore.Settings.UiFont);
        var mono = Fonts.Find(BrowserStore.Settings.MonoFont, Fonts.MonoAll);
        var arg = $"'{JsEscape(ui.CssStack)}','{JsEscape(mono.CssStack)}'";

        foreach (var tab in _tabs.ToList())
        {
            try
            {
                if (tab.Core is { } core && IsInternalUrl(core.Source))
                    await core.ExecuteScriptAsync($"window.__awaStarSetFont && window.__awaStarSetFont({arg})");
            }
            catch
            {
                // 页面正在导航时执行脚本会抛，忽略即可
            }
        }
    }

    private static string JsEscape(string text)
        => text.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", " ");

    private static bool IsInternalUrl(string? url) =>
        url is not null && url.Contains(NewTabHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>「强制网页字体」开关：对已打开的标签立刻注入/撤掉。</summary>
    private async Task ApplyForceWebFontAsync()
    {
        var on = BrowserStore.Settings.ForceWebFont;
        var ui = Fonts.Find(BrowserStore.Settings.UiFont);
        var script = on ? Fonts.ForceWebFontCss(ui.Id) : Fonts.ForceWebFontOffCss;

        foreach (var tab in _tabs.ToList())
        {
            try
            {
                if (tab.Core is not { } core) continue;
                // 1) 已经在跑的文档：立刻生效
                await core.ExecuteScriptAsync(script);
                // 2) 这个标签以后的新文档：登记进去（后登记的会覆盖先登记的）
                await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
            }
            catch
            {
                // 同上
            }
        }
    }

    /// <summary>新文档加载时自动带上强制字体（开关开着才有意义）。</summary>
    private async void RegisterForceWebFontOnNewDocument(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        try
        {
            // 开/关都登记一次：新标签也要跟着当前设置走（关着就登记一个"移除器"，保证不误注入）
            var script = BrowserStore.Settings.ForceWebFont
                ? Fonts.ForceWebFontCss(BrowserStore.Settings.UiFont)
                : Fonts.ForceWebFontOffCss;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
        }
        catch
        {
            // 老运行时没有这个 API 时静默跳过
        }
    }

    /// <summary>界面字体改完要重启：问一句，答"立即重启"就把自己重启掉。</summary>
    private async Task OfferRestartForFontAsync()
    {
        if (_fontDialogShown) return;
        _fontDialogShown = true;

        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "界面字体已更改",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"新字体：{Fonts.Find(BrowserStore.Settings.UiFont).Label}",
                            TextWrapping = TextWrapping.Wrap,
                        },
                        new TextBlock
                        {
                            Text = "标题栏、标签页、菜单这些系统控件要重启 awaStar 才会套用；新标签页和设置页已经立刻变了。",
                            TextWrapping = TextWrapping.Wrap,
                            Opacity = 0.75,
                        },
                    },
                },
                PrimaryButtonText = "立即重启",
                CloseButtonText = "稍后再重启",
                DefaultButton = ContentDialogButton.Primary,
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
                RestartApp();
        }
        catch
        {
            // 弹窗失败就算了，用户下次自己重启也会生效
        }
        finally
        {
            _fontDialogShown = false;
        }
    }

    /// <summary>延迟 2 秒再启动新实例，避免新旧两个进程抢 WebView2 的 UserDataFolder。</summary>
    private void RestartApp()
    {
        try
        {
            var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrEmpty(exe))
            {
                var oldPid = Environment.ProcessId;
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c timeout /t 2 /nobreak >nul & start \"\" \"{exe}\" --apply-ext-pending --wait-pid {oldPid}",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
            }
        }
        catch
        {
            // 起不来就只关闭，用户手动开
        }

        Close();
    }

    /// <summary>
    /// 对"当前这份文档"立刻套用/撤销强制网页字体。
    /// 导航完成后再兜一次，避免新文档注册和首次导航的时序竞争。
    /// </summary>
    private async Task ApplyForceFontToDocumentAsync(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        try
        {
            var script = BrowserStore.Settings.ForceWebFont
                ? Fonts.ForceWebFontCss(BrowserStore.Settings.UiFont)
                : Fonts.ForceWebFontOffCss;
            await core.ExecuteScriptAsync(script);
        }
        catch
        {
            // 页面正在销毁 / 导航中，忽略
        }
    }

    /// <summary>
    /// 把内置字体文件按 CORS 友好的方式暴露出去：
    /// 网页（其它源）里的 @font-face 要能加载 /Fonts/*.woff2，必须带 Access-Control-Allow-Origin。
    /// 虚拟主机映射默认不带 CORS 头，所以这里自己拦一层。
    /// </summary>
    private void EnableFontInterception(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        const string host = "minibrowser.local";
        var prefix = $"https://{host}/Fonts/";

        core.AddWebResourceRequestedFilter(prefix + "*",
            Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.All);

        core.WebResourceRequested += (_, e) =>
        {
            if (!e.Request.Uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var name = Uri.UnescapeDataString(e.Request.Uri.Substring(prefix.Length));
                if (name.Contains("..", StringComparison.Ordinal)) return;

                var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", name);
                if (!File.Exists(path)) return;

                var bytes = File.ReadAllBytes(path);
                var mime = name.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase)
                    ? "font/woff2"
                    : name.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ? "font/otf" : "font/ttf";

                var headers =
                    $"Content-Type: {mime}\n" +
                    "Access-Control-Allow-Origin: *\n" +
                    "Cross-Origin-Resource-Policy: cross-origin\n" +
                    "Cache-Control: public, max-age=604800";

                e.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(bytes).AsRandomAccessStream(), 200, "OK", headers);
            }
            catch
            {
                // 拿不到就当没拦，退回虚拟主机映射
            }
        };
    }
}
