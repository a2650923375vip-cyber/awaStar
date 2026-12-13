using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

/// <summary>
/// 新标签页背景壁纸：静态图片与动态视频都支持。
/// 目录在应用自己的数据目录：%LOCALAPPDATA%\awaStar\Wallpapers
/// （里面可以再分「静态」「动态」「导入」子目录，递归扫描；不依赖桌面路径）。
/// </summary>
public partial class MainWindow
{
    /// <summary>壁纸目录挂到的虚拟域名，页面这样引用：https://awastar.wallpaper/静态/x.jpg</summary>
    private const string WallpaperHost = "awastar.wallpaper";

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".avif",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".m4v", ".mov",
    };

    /// <summary>内置壁纸根目录：随应用发布（Assets\Wallpapers），开箱即用。</summary>
    private static string BuiltinWallpaperRoot() =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "Wallpapers");

    /// <summary>用户自己的壁纸根目录：导入的文件落在这里（应用数据目录）。</summary>
    private static string WallpaperRoot() => Path.Combine(AppPaths.Root, "Wallpapers");

    /// <summary>按顺序解析相对路径：内置优先，其次用户目录。</summary>
    private static string? ResolveWallpaperFile(string relative)
    {
        var rel = relative.Replace('/', Path.DirectorySeparatorChar);
        foreach (var root in new[] { BuiltinWallpaperRoot(), WallpaperRoot() })
        {
            var full = Path.GetFullPath(Path.Combine(root, rel));
            var rootFull = Path.GetFullPath(root);
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) continue;
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static void WpLog(string message)
    {
        try
        {
            var path = Path.Combine(AppPaths.Root, "wallpaper.log");
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响功能
        }
    }

    /// <summary>把壁纸目录映射成虚拟域名，让新标签页能当普通 https 资源加载。</summary>
    private static void EnsureWallpaperMapping(CoreWebView2 core)
    {
        try
        {
            var userRoot = WallpaperRoot();
            Directory.CreateDirectory(userRoot);
            Directory.CreateDirectory(Path.Combine(userRoot, "导入", "静态"));
            Directory.CreateDirectory(Path.Combine(userRoot, "导入", "动态"));

            var builtinRoot = BuiltinWallpaperRoot();
            Directory.CreateDirectory(builtinRoot);
            WpLog($"内置壁纸目录 {builtinRoot}");
            WpLog($"用户壁纸目录 {userRoot}");

            // 映射只是兜底；真正的字节由下面的拦截器按 Range 提供（内置优先、用户次之）
            core.SetVirtualHostNameToFolderMapping(
                WallpaperHost, builtinRoot, CoreWebView2HostResourceAccessKind.Allow);

            // 关键：虚拟域名映射出来的响应不支持 <video> 的媒体管线（一直 stalled），
            // 所以这里自己拦请求、按 Range 返回字节流，视频才能真的播起来。
            EnableWallpaperInterception(core);
        }
        catch (Exception ex)
        {
            WpLog("挂载壁纸目录失败: " + ex.Message);
        }
    }

    private static void EnableWallpaperInterception(CoreWebView2 core)
    {
        var prefix = "https://" + WallpaperHost + "/";
        core.AddWebResourceRequestedFilter(prefix + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            var uri = e.Request.Uri;
            if (!uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;

            try
            {
                e.Response = BuildWallpaperResponse(core, uri, e.Request.Headers);
            }
            catch (Exception ex)
            {
                WpLog("壁纸请求失败: " + ex.Message);
            }
        };
    }

    /// <summary>按 Range 头把壁纸文件切一段返回；视频拖动进度条也靠它。</summary>
    private static CoreWebView2WebResourceResponse BuildWallpaperResponse(
        CoreWebView2 core, string uri, CoreWebView2HttpRequestHeaders requestHeaders)
    {
        var prefix = "https://" + WallpaperHost + "/";
        var relative = Uri.UnescapeDataString(uri.Substring(prefix.Length));
        if (relative.Contains("..", StringComparison.Ordinal))
            return core.Environment.CreateWebResourceResponse(null, 400, "Bad Request", "");

        // 内置优先，其次用户导入
        var full = ResolveWallpaperFile(relative);
        if (full is null)
        {
            return core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
        }

        var total = new FileInfo(full).Length;
        long start = 0;
        long end = total - 1;
        var status = 200;
        var reason = "OK";

        var range = requestHeaders.GetHeader("Range");
        if (!string.IsNullOrWhiteSpace(range) && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = range.Substring(6).Split(',')[0].Trim();
            var dash = spec.IndexOf('-');
            if (dash >= 0)
            {
                var a = spec.Substring(0, dash);
                var b = spec.Substring(dash + 1);
                if (long.TryParse(a, out var sa)) start = sa;
                if (long.TryParse(b, out var sb)) end = Math.Min(sb, total - 1);
                if (start > end) start = 0;
                status = 206;
                reason = "Partial Content";
            }
        }

        var length = end - start + 1;
        var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Seek(start, SeekOrigin.Begin);
        var slice = new BoundedStream(fs, length);

        var headers = $"Content-Type: {MimeOf(full)}\r\n" +
                      $"Accept-Ranges: bytes\r\n" +
                      $"Cache-Control: no-cache\r\n" +
                      $"Content-Length: {length}\r\n";
        if (status == 206)
            headers += $"Content-Range: bytes {start}-{end}/{total}\r\n";

        return core.Environment.CreateWebResourceResponse(
            System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(slice),
            status, reason, headers);
    }

    private static string MimeOf(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".avif" => "image/avif",
            _ => "image/jpeg",
        };
    }

    /// <summary>只允许读固定长度的流包装，符合 Range 语义又不越界。</summary>
    private sealed class BoundedStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public BoundedStream(Stream inner, long length)
        {
            _inner = inner;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var want = (int)Math.Min(count, _remaining);
            var read = _inner.Read(buffer, offset, want);
            _remaining -= read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>扫描壁纸目录（递归）。path 是相对根目录的 posix 路径，直接拼到虚拟域名后面。</summary>
    private static object[] ListWallpapers()
    {
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = new List<(string Rel, string Name, string Kind, long Size, string Source)>();

            // 内置在前、用户在後；同名相对路径以内置为准
            foreach (var (root, source) in new[]
            {
                (BuiltinWallpaperRoot(), "builtin"),
                (WallpaperRoot(), "user"),
            })
            {
                if (!Directory.Exists(root)) continue;
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    string kind;
                    if (ImageExtensions.Contains(ext)) kind = "image";
                    else if (VideoExtensions.Contains(ext)) kind = "video";
                    else continue;

                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (!seen.Add(rel)) continue;

                    long size = 0;
                    try { size = new FileInfo(file).Length; } catch { }
                    found.Add((rel, Path.GetFileNameWithoutExtension(file), kind, size, source));
                }
            }

            // 内置/用户分组，组内先静态后动态，再按路径排序
            return found
                .OrderBy(x => x.Source == "builtin" ? 0 : 1)
                .ThenBy(x => x.Kind == "image" ? 0 : 1)
                .ThenBy(x => x.Rel, StringComparer.OrdinalIgnoreCase)
                .Select(x => (object)new { name = x.Name, path = x.Rel, kind = x.Kind, size = x.Size, source = x.Source })
                .ToArray();
        }
        catch (Exception ex)
        {
            WpLog("扫描壁纸失败: " + ex.Message);
            return Array.Empty<object>();
        }
    }

    private static void OpenWallpaperFolder()
    {
        try
        {
            var root = WallpaperRoot();
            Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo { FileName = root, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            WpLog("打开壁纸目录失败: " + ex.Message);
        }
    }

    /// <summary>用系统文件选择器导入图片/视频：复制进应用目录，不依赖桌面路径。</summary>
    private async Task ImportWallpapersAsync(CoreWebView2 core)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary,
                ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail,
            };
            foreach (var ext in ImageExtensions) picker.FileTypeFilter.Add(ext);
            foreach (var ext in VideoExtensions) picker.FileTypeFilter.Add(ext);

            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0)
            {
                SendDataToPage(core);
                return;
            }

            var root = WallpaperRoot();
            var copied = 0;
            foreach (var file in files)
            {
                try
                {
                    var ext = Path.GetExtension(file.Name);
                    var sub = VideoExtensions.Contains(ext) ? "动态" : "静态";
                    var destDir = Path.Combine(root, "导入", sub);
                    Directory.CreateDirectory(destDir);

                    var dest = Path.Combine(destDir, file.Name);
                    var index = 1;
                    while (File.Exists(dest))
                    {
                        var stem = Path.GetFileNameWithoutExtension(file.Name);
                        dest = Path.Combine(destDir, $"{stem} ({index++}){ext}");
                    }

                    File.Copy(file.Path, dest);
                    copied++;
                }
                catch (Exception ex)
                {
                    WpLog("导入壁纸失败 " + file.Name + ": " + ex.Message);
                }
            }

            WpLog($"导入壁纸 {copied}/{files.Count} 个 -> {root}");
            SendDataToPage(core);
        }
        catch (Exception ex)
        {
            WpLog("导入壁纸异常: " + ex.Message);
            try { SendDataToPage(core); } catch { }
        }
    }

    /// <summary>把选中的壁纸推给所有内置页（新标签页据此换背景，不用刷新）。</summary>
    private async Task PushWallpaperToPagesAsync(string relativePath)
    {
        var js = "window.__awaStarSetWallpaper && window.__awaStarSetWallpaper(" +
                 System.Text.Json.JsonSerializer.Serialize(relativePath ?? "") + ");";
        foreach (var tab in _tabs.ToArray())
        {
            if (tab.Core is null) continue;
            if (!(tab.Address ?? "").StartsWith("https://" + NewTabHost + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                await tab.Core.ExecuteScriptAsync(js);
            }
            catch
            {
                // 页面还没就绪就跳过
            }
        }
    }
}
