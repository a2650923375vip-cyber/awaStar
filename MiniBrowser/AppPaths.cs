using System;
using System.IO;

namespace MiniBrowser;

/// <summary>
/// 所有落盘路径的唯一来源。
/// 应用显示名是 awaStar，数据目录也统一成 %LOCALAPPDATA%\awaStar；
/// 老版本用的是 MiniBrowser 目录，首次启动时会整体改名迁移过来（同盘改名是瞬时的，不复制）。
/// </summary>
internal static class AppPaths
{
    /// <summary>数据根目录名（= 应用名）。</summary>
    public const string FolderName = "awaStar";

    /// <summary>老版本用的目录名，只用于一次性迁移。</summary>
    private const string LegacyFolderName = "MiniBrowser";

    private static string LocalAppData =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>%LOCALAPPDATA%\awaStar，不存在时自动创建。</summary>
    public static string Root
    {
        get
        {
            var dir = Path.Combine(LocalAppData, FolderName);
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>WebView2 的 user data folder。</summary>
    public static string WebView2Data => Path.Combine(Root, "WebView2Data");

    public static string File(string name) => Path.Combine(Root, name);

    /// <summary>
    /// 一次性迁移：老目录存在、新目录不存在时，直接把老目录改名为新目录。
    /// 失败（比如被占用）就退回继续用老目录，不让启动挂掉。
    /// </summary>
    public static void MigrateLegacyFolderOnce()
    {
        try
        {
            var legacy = Path.Combine(LocalAppData, LegacyFolderName);
            var current = Path.Combine(LocalAppData, FolderName);

            if (Directory.Exists(legacy) && !Directory.Exists(current))
                Directory.Move(legacy, current);
        }
        catch
        {
            // 占用/权限问题：保持原样，功能不受影响
        }
    }
}
