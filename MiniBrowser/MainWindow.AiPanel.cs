using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MiniBrowser;

/// <summary>
/// 实验功能：AI 助手侧边栏。
/// 只在「测试功能」总开关（LabEnabled）和子开关（LabAiPanel）都打开时出现。
/// 使用共享的持久化 WebView2 profile（AppPaths.WebView2Data），所以各 AI 网页版的
/// 登录 cookie 会随浏览器正常保存，下次启动仍在。
/// </summary>
public sealed partial class MainWindow
{
    private bool AiPanelAllowed =>
        BrowserStore.Settings.LabEnabled && BrowserStore.Settings.LabAiPanel;

    private string? _aiLoadedProvider;

    private static readonly Dictionary<string, (string Name, string Url)> AiProviders = new()
    {
        ["doubao"] = ("豆包", "https://www.doubao.com/chat/"),
        ["kimi"] = ("Kimi", "https://www.kimi.com/"),
        ["deepseek"] = ("DeepSeek", "https://chat.deepseek.com/"),
        ["gpt"] = ("ChatGPT", "https://chatgpt.com/"),
    };

    /// <summary>设置变更（尤其是测试功能开关）后调用：决定「更多」菜单里 AI 助手入口是否可见。</summary>
    private void UpdateAiPanelGate()
    {
        var allowed = AiPanelAllowed;
        AiMenuItem.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;

        if (!allowed && AiPanel.Visibility == Visibility.Visible)
            HideAiPanel();
    }

    private void AiMenu_Click(object sender, RoutedEventArgs e)
    {
        if (!AiPanelAllowed) return;

        if (AiPanel.Visibility == Visibility.Visible)
        {
            HideAiPanel();
            return;
        }

        ShowAiPanel();
    }

    private void ShowAiPanel()
    {
        var width = Math.Clamp(RootGrid.ActualWidth * 0.32, 340, 460);
        AiPanelCol.Width = new GridLength(width);
        AiPanel.Visibility = Visibility.Visible;

        var saved = BrowserStore.Settings.AiPanelProvider;
        if (!string.IsNullOrEmpty(saved) && AiProviders.ContainsKey(saved))
            _ = OpenAiProviderAsync(saved);
        else
            ShowAiChooser();
    }

    private void HideAiPanel()
    {
        AiPanel.Visibility = Visibility.Collapsed;
        AiPanelCol.Width = new GridLength(0);
    }

    private void AiPanelClose_Click(object sender, RoutedEventArgs e) => HideAiPanel();

    private void AiSwitch_Click(object sender, RoutedEventArgs e) => ShowAiChooser();

    private void ShowAiChooser()
    {
        AiChooser.Visibility = Visibility.Visible;
        AiView.Visibility = Visibility.Collapsed;
        AiSwitchButton.Visibility = Visibility.Collapsed;
    }

    private void AiProvider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string id) return;
        _ = OpenAiProviderAsync(id);
    }

    private async Task OpenAiProviderAsync(string id)
    {
        if (!AiProviders.TryGetValue(id, out var provider)) return;

        // 首次进入该侧边栏时已初始化过同一个 provider：直接显示，保留当前对话页面
        if (AiView.CoreWebView2 is not null && string.Equals(_aiLoadedProvider, id, StringComparison.Ordinal))
        {
            AiChooser.Visibility = Visibility.Collapsed;
            AiView.Visibility = Visibility.Visible;
            AiSwitchButton.Visibility = Visibility.Visible;
            return;
        }

        BrowserStore.SetSetting("aiPanelProvider", id);
        AiChooser.Visibility = Visibility.Collapsed;
        AiSwitchButton.Visibility = Visibility.Visible;
        AiView.Visibility = Visibility.Visible;

        try
        {
            if (AiView.CoreWebView2 is null)
            {
                await AiView.EnsureCoreWebView2Async(await SharedEnvironmentAsync());

                var core = AiView.CoreWebView2;
                if (core is not null)
                {
                    // 用户自己在该站点登录；沿用浏览器默认 profile 的 cookie / 存储
                    core.NewWindowRequested += (_, args) =>
                    {
                        if (string.IsNullOrWhiteSpace(args.Uri)) return;
                        args.Handled = true;
                        core.Navigate(args.Uri);
                    };
                }
            }

            AiView.CoreWebView2?.Navigate(provider.Url);
            _aiLoadedProvider = id;
        }
        catch
        {
            // 初始化失败时回到选择页，避免留个空白侧边栏
            ShowAiChooser();
        }
    }
}
