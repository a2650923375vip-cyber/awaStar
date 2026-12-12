using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

/// <summary>一条"可加载的本地扩展"记录。</summary>
internal sealed record LocalExtension(
    string Id,
    string Name,
    string Version,
    string Folder,
    string Origin);

/// <summary>
/// 扩展来源：目前只有"本机（Edge / Chrome）已安装的扩展目录"。
/// 这两个浏览器装扩展时都会把解压后的完整目录留在 Extensions\&lt;id&gt;\&lt;version&gt;\，
/// 正好就是 WebView2 AddBrowserExtensionAsync 需要的形态。
/// </summary>
internal static class ExtensionSources
{
    private static string[] Roots =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "Edge", "User Data"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Google", "Chrome", "User Data"),
    ];

    /// <summary>扫描本机 Edge / Chrome 已安装扩展。</summary>
    public static List<LocalExtension> ScanInstalled()
    {
        var list = new List<LocalExtension>();
        foreach (var root in Roots)
        {
            if (!Directory.Exists(root))
                continue;

            foreach (var profile in SafeDirs(root))
            {
                if (!profile.Name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                    && !profile.Name.StartsWith("Profile", StringComparison.OrdinalIgnoreCase))
                    continue;

                var extRoot = Path.Combine(profile.FullName, "Extensions");
                if (!Directory.Exists(extRoot))
                    continue;

                foreach (var idDir in SafeDirs(extRoot))
                {
                    var versionDir = SafeDirs(idDir.FullName)
                        .OrderByDescending(d => Version.TryParse(d.Name, out var v) ? v : new Version(0, 0))
                        .FirstOrDefault();
                    if (versionDir is null)
                        continue;

                    var manifest = Path.Combine(versionDir.FullName, "manifest.json");
                    if (!File.Exists(manifest))
                        continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                        var rootEl = doc.RootElement;
                        var rawName = rootEl.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        var version = rootEl.TryGetProperty("version", out var vv) ? vv.GetString() ?? "" : versionDir.Name;
                        var source = root.Contains("Edge", StringComparison.OrdinalIgnoreCase) ? "Edge" : "Chrome";

                        list.Add(new LocalExtension(
                            idDir.Name,
                            ResolveName(rawName, versionDir.FullName),
                            version,
                            versionDir.FullName,
                            source));
                    }
                    catch
                    {
                        // 单个 manifest 坏了就跳过，不影响其它
                    }
                }
            }
        }

        return list
            .GroupBy(e => e.Id)
            .Select(g => g.First())
            .OrderBy(e => e.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// 把目录注册到指定 profile。返回内核给出的扩展对象；
    /// 已加载过或是内置扩展时返回 null。
    /// </summary>
    public static async Task<CoreWebView2BrowserExtension?> LoadAsync(CoreWebView2Profile profile, string folder)
    {
        try
        {
            return await profile.AddBrowserExtensionAsync(folder);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>manifest 里 name 常是 __MSG_xxx__，按 _locales 还原成人话。</summary>
    private static string ResolveName(string raw, string folder)
    {
        if (!raw.StartsWith("__MSG_", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(raw) ? "(未命名扩展)" : raw;

        var key = raw[6..].TrimEnd('_');
        var locales = Path.Combine(folder, "_locales");
        if (!Directory.Exists(locales))
            return key;

        foreach (var lang in new[] { "zh_CN", "zh", "en", "en_US" })
        {
            var file = Path.Combine(locales, lang, "messages.json");
            if (!File.Exists(file))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty(key, out var entry)
                    && entry.TryGetProperty("message", out var msg))
                {
                    var text = msg.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text!;
                }
            }
            catch
            {
                // 忽略坏文件
            }
        }

        return key;
    }

    private static IEnumerable<DirectoryInfo> SafeDirs(string path)
    {
        try
        {
            return new DirectoryInfo(path).GetDirectories();
        }
        catch
        {
            return [];
        }
    }
}
