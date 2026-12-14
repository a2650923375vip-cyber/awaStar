using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

/// <summary>
/// 设置页里「密码 / 隐私 / 外观 / 语言 / 系统 / 重置 / 关于」这些块的宿主端实现。
/// 页面只发桥消息，所有真实动作都在这里做。
/// </summary>
public sealed partial class MainWindow
{
    private static readonly string[] ChromiumVersionKeys = { "version" };

    /// <summary>上一次真正落地到窗口的背景材质（用来做幂等判断，避免重建 SystemBackdrop 造成闪烁）。</summary>
    private string _appliedBackdrop = "\u0000";

    // ───────────────────────── 应用设置 ─────────────────────────

    /// <summary>把「跟界面有关」的设置刷到窗口上（主题、颜色方案）。</summary>
    private void ApplyPreferences()
    {
        try
        {
            var s = BrowserStore.Settings;
            // 设在最外层：标题栏和内容区必须用同一个主题上下文，
            // 否则标题栏会跟着系统主题走（标题文字在浅色标题栏上会看不见）。
            var wanted = s.Theme switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };

            // 同值重复赋值会让整棵 chrome 重新套模板（可见的闪），所以只在不同的时候才设
            if (ShellGrid.RequestedTheme != wanted)
            {
                ShellGrid.RequestedTheme = wanted;
            }

            // 主题一换，标题栏按钮的深浅配色也要立刻跟上
            ApplyTitleBarTheme();
        }
        catch
        {
            // 主题切换失败不影响使用
        }

        ApplyBackdrop();

        foreach (var tab in _tabs)
        {
            if (tab.Core is { } core)
                ApplyCorePreferences(core);
        }
    }

    // ───────────────────────── 窗口背景材质 ─────────────────────────

    /// <summary>
    /// WinUI 3 的系统背景材质：云母 / 深色云母（Mica Alt）/ 亚克力。
    /// 材质只透在 chrome（标题栏、标签条、工具条）上，网页内容仍然是网页自己画的。
    /// </summary>
    private void ApplyBackdrop()
    {
        var mode = BrowserStore.Settings.Backdrop;

        // 幂等：值没变就别重建 SystemBackdrop。
        // 每次重建都会让 DWM 重新合成整个窗口背景，chrome（标题栏/标签条/工具条）会闪一下——
        // 之前点一下「切换布局」也会顺带重建，看起来就是标题栏在闪。
        if (_appliedBackdrop == mode)
        {
            return;
        }

        var applied = "none";

        try
        {
            switch (mode)
            {
                case "mica":
                    SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop
                    {
                        Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.Base,
                    };
                    applied = mode;
                    break;

                case "micaAlt":
                    SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop
                    {
                        Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt,
                    };
                    applied = mode;
                    break;

                case "acrylic":
                    SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
                    applied = mode;
                    break;

                case "acrylicThin":
                    SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
                    applied = mode;
                    break;

                default:
                    SystemBackdrop = null;
                    break;
            }
        }
        catch
        {
            // 老系统（Win10）或不支持材质的场合：安静退回纯色背景
            SystemBackdrop = null;
            applied = "none";
        }

        // 材质到底有没有被系统接受，只有 DWM 知道；落一份日志方便排查
        try
        {
            var logPath = AppPaths.File("backdrop.log");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(logPath)!);
            System.IO.File.AppendAllText(
                logPath,
                $"{DateTime.Now:HH:mm:ss} requested={mode} applied={applied} " +
                $"micaSupported={Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported()} " +
                $"acrylicSupported={Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported()}" +
                Environment.NewLine);
        }
        catch
        {
            // 日志写不了不影响功能
        }

        // 材质要能透出来，chrome 的几层背景必须让位
        var translucent = applied != "none";
        var clear = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);

        AppTitleBar.Background = translucent
            ? clear
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(
                isDarkUi()
                    ? Windows.UI.Color.FromArgb(255, 0x1B, 0x1E, 0x25)
                    : Windows.UI.Color.FromArgb(255, 0xF3, 0xF4, 0xF6));

        Toolbar.Background = translucent
            ? clear
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["LayerFillColorDefaultBrush"];

        RootGrid.Background = translucent
            ? clear
            : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"];

        _appliedBackdrop = applied;
    }

    /// <summary>当前界面是不是深色（和 ApplyTitleBarTheme 用同一套判定）。</summary>
    private bool isDarkUi()
    {
        var theme = ShellGrid.ActualTheme;
        if (theme == ElementTheme.Default)
        {
            theme = Application.Current.RequestedTheme == ApplicationTheme.Dark
                ? ElementTheme.Dark
                : ElementTheme.Light;
        }

        return theme == ElementTheme.Dark;
    }

    /// <summary>把设置刷到某个内核上（每个新标签页建好后都会调一次）。</summary>
    private void ApplyCorePreferences(CoreWebView2 core)
    {
        var s = BrowserStore.Settings;

        try
        {
            var settings = core.Settings;
            settings.IsPasswordAutosaveEnabled = s.PasswordAutosave;
            settings.IsGeneralAutofillEnabled = s.GeneralAutofill;
            settings.IsStatusBarEnabled = s.StatusBar;
            settings.AreBrowserAcceleratorKeysEnabled = s.KernelAccelerators;
            settings.IsSwipeNavigationEnabled = s.SwipeNavigation;
            // 关闭 WebView2 自带的 F12 / Ctrl+Shift+I 开发者工具窗口：
            // 统一由注入快捷键桥转给内置侧栏，避免内核抢键另开原生 DevTools。
            settings.AreDevToolsEnabled = false;
        }
        catch
        {
            // 个别属性在旧运行时上不存在，忽略
        }

        try
        {
            var profile = core.Profile;
            profile.PreferredTrackingPreventionLevel = s.TrackingPrevention switch
            {
                "off" => CoreWebView2TrackingPreventionLevel.None,
                "basic" => CoreWebView2TrackingPreventionLevel.Basic,
                "strict" => CoreWebView2TrackingPreventionLevel.Strict,
                _ => CoreWebView2TrackingPreventionLevel.Balanced,
            };

            profile.PreferredColorScheme = s.PageColorScheme switch
            {
                "light" => CoreWebView2PreferredColorScheme.Light,
                "dark" => CoreWebView2PreferredColorScheme.Dark,
                _ => CoreWebView2PreferredColorScheme.Auto,
            };
        }
        catch
        {
            // 忽略
        }

        // DNT / Accept-Language / 默认缩放：走 CDP，逐标签页下发
        _ = ApplyNetworkOverridesAsync(core);
    }

    private async Task ApplyNetworkOverridesAsync(CoreWebView2 core)
    {
        var s = BrowserStore.Settings;

        try
        {
            await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");

            var headers = new Dictionary<string, string>
            {
                ["Accept-Language"] = BuildAcceptLanguage(s.Language),
            };
            if (s.DoNotTrack)
                headers["DNT"] = "1";

            var payload = JsonSerializer.Serialize(new { headers });
            await core.CallDevToolsProtocolMethodAsync("Network.setExtraHTTPHeaders", payload);
        }
        catch
        {
            // CDP 不可用（比如内核不支持）就跳过，不影响浏览
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(s.Language))
            {
                var locale = JsonSerializer.Serialize(new { locale = s.Language });
                await core.CallDevToolsProtocolMethodAsync("Emulation.setLocaleOverride", locale);
            }
        }
        catch
        {
            // 忽略
        }

        try
        {
            if (Math.Abs(s.PageZoom - 1.0) > 0.001)
            {
                var zoom = JsonSerializer.Serialize(new { pageScaleFactor = s.PageZoom });
                await core.CallDevToolsProtocolMethodAsync("Emulation.setPageScaleFactor", zoom);
            }
            else
            {
                await core.CallDevToolsProtocolMethodAsync("Emulation.setPageScaleFactor",
                    JsonSerializer.Serialize(new { pageScaleFactor = 1.0 }));
            }
        }
        catch
        {
            // 忽略
        }
    }

    private static string BuildAcceptLanguage(string language)
    {
        var lang = string.IsNullOrWhiteSpace(language) ? "zh-CN" : language.Trim();
        var shortLang = lang.Split('-')[0];
        return shortLang == lang ? lang : $"{lang},{shortLang};q=0.9,en;q=0.8";
    }

    // ───────────────────────── 密码库 ─────────────────────────

    private void SendPasswordsToPage(CoreWebView2 core, string? revealId = null, string? revealSource = null)
    {
        try
        {
            var local = PasswordVault.LocalEntries();
            var kernel = PasswordVault.ReadKernelEntries();

            // 默认不下发明文；只有当页面明确要求"显示这一条"时才带上那一条的密码
            var localPayload = local.Select(p => new
            {
                id = p.Id,
                origin = p.Origin,
                username = p.Username,
                password = revealId == p.Id && revealSource == "local" ? p.Password : "",
                updated = p.Updated.ToUnixTimeMilliseconds(),
                source = "local",
            }).ToArray();

            var kernelPayload = kernel.Select(p => new
            {
                id = p.Id,
                origin = p.Origin,
                username = p.Username,
                password = revealId == p.Id && revealSource == "kernel" ? p.Password : "",
                error = p.Error,
                source = "kernel",
            }).ToArray();

            var payload = new
            {
                cmd = "passwords",
                local = localPayload,
                kernel = kernelPayload,
                vaultPath = PasswordVault.KernelVaultPath,
            };

            core.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch
        {
            // 忽略
        }
    }

    private void ExportLocalPasswords(CoreWebView2 core)
    {
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            var path = System.IO.Path.Combine(dir,
                $"MiniBrowser-密码导出-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            System.IO.File.WriteAllText(path, PasswordVault.ExportLocalCsv(), new System.Text.UTF8Encoding(true));

            core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                cmd = "toast",
                text = "已导出到桌面：" + System.IO.Path.GetFileName(path),
            }));
        }
        catch (Exception ex)
        {
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                cmd = "toast",
                text = "导出失败：" + ex.Message,
            }));
        }
    }

    // ───────────────────────── 清数据 / 重置 / 关于 ─────────────────────────

    private async Task ClearBrowsingDataAsync(IEnumerable<string> kinds)
    {
        var core = _active?.Core;
        if (core is null) return;

        var flags = (CoreWebView2BrowsingDataKinds)0;
        foreach (var kind in kinds)
        {
            flags |= kind switch
            {
                "history" => CoreWebView2BrowsingDataKinds.BrowsingHistory,
                "cookies" => CoreWebView2BrowsingDataKinds.Cookies,
                "cache" => CoreWebView2BrowsingDataKinds.DiskCache,
                "localStorage" => CoreWebView2BrowsingDataKinds.LocalStorage,
                "indexedDb" => CoreWebView2BrowsingDataKinds.IndexedDb,
                "serviceWorkers" => CoreWebView2BrowsingDataKinds.ServiceWorkers,
                "autofill" => CoreWebView2BrowsingDataKinds.GeneralAutofill,
                "passwords" => CoreWebView2BrowsingDataKinds.PasswordAutosave,
                "downloads" => CoreWebView2BrowsingDataKinds.DownloadHistory,
                _ => (CoreWebView2BrowsingDataKinds)0,
            };
        }

        try
        {
            if (flags != (CoreWebView2BrowsingDataKinds)0)
                await core.Profile.ClearBrowsingDataAsync(flags);
        }
        catch
        {
            // 忽略
        }
    }

    private void ResetEverything()
    {
        try
        {
            var dir = AppPaths.Root;

            foreach (var name in new[] { "data.json", "session.json", "passwords.dat" })
            {
                var path = System.IO.Path.Combine(dir, name);
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
            }

            var webview = System.IO.Path.Combine(dir, "WebView2Data");
            if (System.IO.Directory.Exists(webview))
                System.IO.Directory.Delete(webview, recursive: true);
        }
        catch
        {
            // 删不掉就算了，用户重启后仍是旧数据
        }
    }

    private void SendAboutToPage(CoreWebView2 core)
    {
        string runtime = "";
        string chromium = "";
        try
        {
            runtime = CoreWebView2Environment.GetAvailableBrowserVersionString() ?? "";
            // "159.0.4402.55" → 取主版本当作 Chromium 版本
            chromium = runtime;
        }
        catch
        {
            // 忽略
        }

        var asm = typeof(MainWindow).Assembly;
        var buildVersion = asm.GetName().Version?.ToString() ?? "0.0.1.0";
        // 显示版号用 InformationalVersion（csproj 里是 0.0.1-Alpha），它带 -Alpha 后缀
        var infoVersion = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(infoVersion))
        {
            infoVersion = buildVersion;
        }

        core.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            cmd = "about",
            appVersion = infoVersion,
            buildVersion,
            runtimeVersion = runtime,
            chromiumVersion = chromium,
            userDataDir = "%LOCALAPPDATA%\\" + AppPaths.FolderName,
            keys = ChromiumVersionKeys,
        }));
    }

    /// <summary>把非活动标签挂起（省内存）。</summary>
    private async Task SleepInactiveTabsAsync()
    {
        if (!BrowserStore.Settings.SleepTabs) return;

        foreach (var tab in _tabs.ToArray())
        {
            if (ReferenceEquals(tab, _active)) continue;
            if (tab.Core is not { } core) continue;

            try
            {
                await core.TrySuspendAsync();
            }
            catch
            {
                // 挂不起来就算了（页面正在播放音视频时内核会拒绝）
            }
        }
    }

    // ───────────────────────── 页面命令分发 ─────────────────────────

    /// <summary>HandlePageCommand 的 default 分支落到这里（见 MainWindow.Library.cs）。</summary>
    private void HandlePreferenceCommand(BrowserTab tab, CoreWebView2 core, string cmd, JsonElement root)
    {
        switch (cmd)
        {
            case "pwList":
                SendPasswordsToPage(core);
                break;

            case "pwReveal":
                SendPasswordsToPage(core,
                    GetString(root, "id"),
                    GetString(root, "source"));
                break;

            case "pwAdd":
            case "pwUpdate":
                {
                    var id = cmd == "pwUpdate" ? GetString(root, "id") : null;
                    PasswordVault.Upsert(id, GetString(root, "origin"),
                        GetString(root, "username"), GetString(root, "password"));
                    SendPasswordsToPage(core);
                    break;
                }

            case "pwDelete":
                PasswordVault.DeleteLocal(GetString(root, "id"));
                SendPasswordsToPage(core);
                break;

            case "pwClearLocal":
                PasswordVault.ClearLocal();
                SendPasswordsToPage(core);
                break;

            case "pwClearKernel":
                // 内核库没有单条删除 API，直接按"密码数据"整类清
                _ = ClearBrowsingDataAsync(new[] { "passwords" })
                    .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => SendPasswordsToPage(core)));
                break;

            case "pwExport":
                ExportLocalPasswords(core);
                break;

            // ── 网页端发来的两个命令（注入的 PasswordBridgeScript）──
            case "pwCapture":
                {
                    // 用户把「本应用自带密码库」关掉后就不再偷偷记
                    if (!BrowserStore.Settings.PasswordAutofill)
                        break;

                    var origin = GetString(root, "origin");
                    var user = GetString(root, "username");
                    var secret = GetString(root, "password");
                    if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrEmpty(secret))
                        break;

                    // 同一站点 + 同一用户名只留一条：submit 和“点登录按钮”可能各报一次
                    var normalized = PasswordVault.NormalizeOrigin(origin);
                    var existing = PasswordVault.ForOrigin(origin)
                        .FirstOrDefault(e => string.Equals(e.Username, user, StringComparison.Ordinal));

                    PasswordVault.Upsert(existing?.Id, origin, user, secret);
                    core.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        cmd = "toast",
                        text = "已保存 " + normalized + " 的密码",
                    }));
                    break;
                }

            case "pwForOrigin":
                {
                    if (!BrowserStore.Settings.PasswordAutofill)
                        break;

                    var origin = GetString(root, "origin");
                    var matches = PasswordVault.ForOrigin(origin);
                    if (matches.Count == 0)
                        break;

                    var payload = JsonSerializer.Serialize(matches.Select(m => new
                    {
                        username = m.Username,
                        password = m.Password,
                    }).ToArray());

                    // 直接回调注入脚本里的填充函数，省一次往返
                    _ = core.ExecuteScriptAsync("window.__mbPwFill && window.__mbPwFill(" + payload + ");");
                    break;
                }

            case "clearData":
                {
                    var kinds = new List<string>();
                    if (root.TryGetProperty("kinds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                                kinds.Add(item.GetString() ?? "");
                        }
                    }

                    if (kinds.Contains("history"))
                        BrowserStore.ClearHistory();

                    _ = ClearBrowsingDataAsync(kinds)
                        .ContinueWith(_ => DispatcherQueue.TryEnqueue(() => SendDataToPage(core)));
                    break;
                }

            case "resetAll":
                ResetEverything();
                core.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    cmd = "toast",
                    text = "已重置，关掉浏览器再打开就是全新状态",
                }));
                break;

            case "about":
                SendAboutToPage(core);
                break;

            case "sleepTabs":
                _ = SleepInactiveTabsAsync();
                break;
        }
    }
}
