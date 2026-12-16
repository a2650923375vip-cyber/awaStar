using System.Diagnostics;
using Microsoft.UI.Xaml;

namespace MiniBrowser;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Debug.WriteLine($"[FATAL] {e.Exception}");
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 第一次以新名字启动时，把老的数据目录整体改名迁移过来（同盘 rename，瞬时完成）
        AppPaths.MigrateLegacyFolderOnce();

        // 扩展权限在 WebView2 启动前写入 Secure Preferences；否则内核会先占住/覆盖该文件
        await ExtensionPermissionStore.ApplyPendingAtStartupAsync(Environment.GetCommandLineArgs());

        // 界面字体必须在任何窗体/控件创建之前写进主题资源，否则已建好的控件不会跟着变
        Fonts.ApplyToXaml(BrowserStore.Settings.UiFont, BrowserStore.Settings.MonoFont);

        _window = new MainWindow();
        _window.Activate();
    }
}
