using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

// ───────────────────────── 扩展的安装 / 启停 / 卸载 ─────────────────────────

public sealed partial class MainWindow
{
    private static string ExtCacheRoot => AppPaths.File("ExtCache");

    /// <summary>popup 里 chrome.tabs 垫片的脚本 id（每次打开前替换）。</summary>
    private string? _tabsShimId;
    private bool _extPermissionDialogShown;
    /// <summary>上一次采用的 popup 宽度，用来抑制重复日志。</summary>
    private int _lastPopupWidth = -1;

    private static void ExtLog(string line)
    {
        try
        {
            File.AppendAllText(
                AppPaths.File("extensions.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {line}{Environment.NewLine}");
        }
        catch
        {
            // 日志写不进不影响主流程
        }
    }

    /// <summary>启动时只加载清单里 enabled 的那些，不再自动扫本机 Edge。</summary>
    private async Task LoadEnabledExtensionsAsync(CoreWebView2 core)
    {
        var items = ExtensionStore.State.Items.Where(i => i.Enabled && !string.IsNullOrWhiteSpace(i.Folder)).ToList();

        if (ExtensionStore.LoadFailed)
            ExtLog($"清单读取失败，本次按空清单处理：{ExtensionStore.LoadError}");
        else
            ExtLog($"清单载入：{ExtensionStore.State.Items.Count} 条，其中启用 {items.Count} 条");

        foreach (var item in items)
        {
            if (!Directory.Exists(item.Folder))
            {
                ExtLog($"跳过（目录不存在）{item.Name} -> {item.Folder}");
                continue;
            }

            try
            {
                var ext = await core.Profile.AddBrowserExtensionAsync(item.Folder);
                item.RuntimeId = ext.Id;
                item.Name = string.IsNullOrWhiteSpace(ext.Name) ? item.Name : ext.Name;
                ExtLog($"已加载 {item.Name} ({ext.Id}) enabled={ext.IsEnabled}");
            }
            catch (Exception ex)
            {
                ExtLog($"加载失败 {item.Name}: {ex.Message}");
            }
        }

        ExtensionStore.Save();

        // 关键一步：profile 会记住历史上注册过的扩展（比如"从本机导入"过的那些），
        // 下次启动 WebView2 自己就把它们拉起来了，跟我们的清单无关。
        // 所以每次启动都要对账：不在清单里的、或者清单里标了停用的，一律移掉/停掉。
        await ReconcileExtensionsAsync(core);
    }

    /// <summary>让内核里真实存在的扩展和我们的清单保持一致。</summary>
    private static async Task ReconcileExtensionsAsync(CoreWebView2 core)
    {
        // 内核自带、不允许移除的组件（PDF 查看器等），对账时直接跳过
        var builtin = new[] { "mhjfbmdgcfjbbpaeojofohoefgiehjai" };

        IReadOnlyList<CoreWebView2BrowserExtension> live;
        try
        {
            live = await core.Profile.GetBrowserExtensionsAsync();
        }
        catch (Exception ex)
        {
            ExtLog($"枚举内核扩展失败: {ex.Message}");
            return;
        }

        foreach (var ext in live)
        {
            if (builtin.Contains(ext.Id, StringComparer.OrdinalIgnoreCase))
                continue;

            // 浏览器内置组件（Microsoft Clipboard Extension 等）移不掉，直接跳过，
            // 否则每次启动都会刷一条"对账失败"的噪音日志。
            if (!string.IsNullOrEmpty(ext.Name)
                && ext.Name.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase))
                continue;

            var record = ExtensionStore.Find(ext.Id);
            try
            {
                if (record is null)
                {
                    await ext.RemoveAsync();
                    ExtLog($"清理不在清单里的扩展：{ext.Name} ({ext.Id})");
                }
                else if (!record.Enabled && ext.IsEnabled)
                {
                    await ext.EnableAsync(false);
                    ExtLog($"按清单停用：{ext.Name} ({ext.Id})");
                }
            }
            catch (Exception ex)
            {
                ExtLog($"对账失败 {ext.Name}: {ex.Message}");
            }
        }
    }

    /// <summary>从商店安装：下载 CRX → 解包到 ExtCache → 注册。</summary>
    private async Task<bool> InstallExtensionAsync(CoreWebView2 core, string storeId, string? pageName = null)
    {
        if (string.IsNullOrWhiteSpace(storeId))
            return false;

        var folder = Path.Combine(ExtCacheRoot, storeId);
        var crxFile = Path.Combine(ExtCacheRoot, storeId + ".crx");

        try
        {
            if (!File.Exists(Path.Combine(folder, "manifest.json")))
            {
                // 下载进度同时推给"发起安装的页面"（商店浮层按钮 / 设置页列表）
                var progress = new Progress<(long Done, long Total)>(p =>
                    ReportInstallProgress(core, storeId, pageName, p.Done, p.Total));

                // 先发一条 0 字节进度：设置页的进度行会立刻出现，不再静默等下载
                ReportInstallProgress(core, storeId, pageName, 0, 0);
                var source = await ExtensionInstaller.DownloadCrxAsync(
                    storeId, crxFile, progress, log: ExtLog);

                // Edge 端点常年 500，Chrome 端点又不认 Edge 的 id。
                // 拿商店页上的扩展名去 Chrome 商店搜一遍，命中就按那个 id 下。
                if (source is null && !string.IsNullOrWhiteSpace(pageName))
                {
                    ExtLog($"直连失败，按名称去 Chrome 商店找：{pageName}");
                    var candidates = await ExtensionInstaller.ResolveChromeIdsByNameAsync(pageName!);
                    ExtLog($"候选 id：{string.Join(", ", candidates)}");

                    foreach (var candidate in candidates)
                    {
                        if (string.Equals(candidate, storeId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        source = await ExtensionInstaller.DownloadCrxAsync(
                            candidate, crxFile, progress, log: ExtLog);
                        if (source is not null)
                        {
                            ExtLog($"命中候选 {candidate}（来源 {source}）");
                            break;
                        }
                    }
                }

                if (source is null)
                {
                    ExtLog($"安装失败 {storeId}: 两个商店端点都没拿到包");
                    NotifyInstallResult(core, false, pageName ?? storeId,
                        "商店没有返回可用的安装包（可能是网络无法访问扩展商店）");
                    return false;
                }

                ExtensionInstaller.UnpackCrx(crxFile, folder);
                ExtLog($"安装 {storeId}: 来自 {source} 端点，已解包");
            }

            var ext = await core.Profile.AddBrowserExtensionAsync(folder);
            var version = "?";
            var manifestName = "";
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")));
                if (doc.RootElement.TryGetProperty("version", out var v))
                    version = v.GetString() ?? "?";
                if (doc.RootElement.TryGetProperty("name", out var n2))
                    manifestName = n2.GetString() ?? "";
            }
            catch
            {
                // 版本读不到不影响安装
            }

            // __MSG_name__ → 按 _locales 解析，日志和"名字是否对得上"都要用真名字
            manifestName = ResolveManifestName(folder, manifestName);

            // 名称兜底可能装到"近名版本"，这里明确记一笔并写日志
            var nameMismatch = false;
            if (!string.IsNullOrWhiteSpace(pageName) && !string.IsNullOrWhiteSpace(manifestName))
            {
                var a = manifestName.Trim();
                var b = pageName!.Trim();
                if (!a.Contains(b, StringComparison.OrdinalIgnoreCase)
                    && !b.Contains(a, StringComparison.OrdinalIgnoreCase))
                {
                    nameMismatch = true;
                    ExtLog($"注意：实际装到的是「{a}」，不是页面上的「{b}」");
                }
            }

            ExtensionStore.Upsert(new ExtensionRecord
            {
                StoreId = storeId,
                RuntimeId = ext.Id,
                Name = string.IsNullOrWhiteSpace(ext.Name) ? storeId : ext.Name,
                Version = version,
                Source = "store",
                Folder = folder,
                Enabled = true,
                NameMatched = nameMismatch,
            });

            ExtLog($"安装成功 {ext.Name} ({ext.Id}) v{version}");
            ReportInstallProgress(core, storeId, ext.Name, 1, 1);
            NotifyInstallResult(core, true, ext.Name, "", mismatched: nameMismatch, pageName: pageName);
            return true;
        }
        catch (Exception ex)
        {
            ExtLog($"安装异常 {storeId}: {ex.GetType().Name} {ex.Message}");
            NotifyInstallResult(core, false, pageName ?? storeId, ex.Message);
            return false;
        }
    }

    /// <summary>把下载进度推给页面（设置页列表 + 商店浮层按钮共用）。</summary>
    private void ReportInstallProgress(
        CoreWebView2 core, string storeId, string? name, long done, long total)
    {
        try
        {
            var percent = total > 0 ? (int)Math.Clamp(done * 100 / total, 0, 100) : -1;
            var json = JsonSerializer.Serialize(new
            {
                cmd = "extProgress",
                storeId,
                name = name ?? storeId,
                done,
                total,
                percent,
            });
            core.PostWebMessageAsJson(json);

            // 商店页那颗按钮也顺手更新一下文案
            var script = percent >= 0
                ? $"window.__awaStarInstallProgress && window.__awaStarInstallProgress({percent})"
                : "window.__awaStarInstallProgress && window.__awaStarInstallProgress(-1)";
            _ = core.ExecuteScriptAsync(script);
        }
        catch
        {
            // 页面没在听就算了
        }
    }

    /// <summary>安装结束（成功/失败）都回调页面，避免按钮永远停在"正在安装…"。</summary>
    private void NotifyInstallResult(
        CoreWebView2 core, bool ok, string name, string error,
        bool mismatched = false, string? pageName = null)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                cmd = "extInstalled",
                ok,
                name,
                error,
                mismatched,
                pageName = pageName ?? "",
            });
            core.PostWebMessageAsJson(payload);

            var js = ok
                ? $"window.__awaStarInstalled && window.__awaStarInstalled({JsonSerializer.Serialize(name)})"
                : $"window.__awaStarInstallFailed && window.__awaStarInstallFailed({JsonSerializer.Serialize(error)})";
            _ = core.ExecuteScriptAsync(js);
        }
        catch
        {
            // 同上
        }
    }

    /// <summary>一次性把本机 Edge/Chrome 的扩展登记进来（原目录只读注册，不复制文件）。</summary>
    private async Task<int> ImportLocalExtensionsAsync(CoreWebView2 core)
    {
        var found = ExtensionSources.ScanInstalled();
        var added = 0;

        foreach (var item in found)
        {
            try
            {
                var ext = await core.Profile.AddBrowserExtensionAsync(item.Folder);
                ExtensionStore.Upsert(new ExtensionRecord
                {
                    StoreId = item.Id,
                    RuntimeId = ext.Id,
                    Name = string.IsNullOrWhiteSpace(ext.Name)
                        ? ResolveManifestName(item.Folder, item.Name)
                        : ext.Name,
                    Version = item.Version,
                    Source = item.Origin.ToLowerInvariant(),
                    Folder = item.Folder,
                    Enabled = true,
                });
                added++;
            }
            catch (Exception ex)
            {
                ExtLog($"导入失败 {item.Name}: {ex.Message}");
            }
        }

        ExtLog($"从本机导入 {added}/{found.Count} 个扩展");
        return added;
    }

    /// <summary>启用 / 停用（内核侧）。</summary>
    private async Task<int> SetExtensionEnabledAsync(CoreWebView2 core, string id, bool enabled)
    {
        try
        {
            var record = ExtensionStore.Find(id);
            var list = await core.Profile.GetBrowserExtensionsAsync();
            var match = list.FirstOrDefault(e =>
                string.Equals(e.Id, record?.RuntimeId ?? id, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(e =>
                    string.Equals(e.Name, record?.Name, StringComparison.OrdinalIgnoreCase));

            if (match is null)
            {
                ExtLog($"切换扩展失败：内核列表里找不到 {id}");
                return -1;
            }

            ExtLog($"切换扩展 {match.Name}（{match.Id}）→ enabled={enabled}，切换前={match.IsEnabled}");
            await match.EnableAsync(enabled);
            ExtLog($"切换扩展完成 {match.Id} IsEnabled={match.IsEnabled}");

            if (record is not null)
            {
                record.Enabled = match.IsEnabled;
                ExtensionStore.Save();
            }

            return match.IsEnabled ? 1 : 0;
        }
        catch (Exception ex)
        {
            ExtLog($"切换扩展异常 {id}: {ex.Message}");
            return -1;
        }
    }

    /// <summary>卸载：内核侧移除 + 清单移除 + 清掉我们自己缓存的那份。</summary>
    private async Task<bool> UninstallExtensionAsync(CoreWebView2 core, string id)
    {
        var record = ExtensionStore.Find(id);
        try
        {
            var list = await core.Profile.GetBrowserExtensionsAsync();
            var match = list.FirstOrDefault(e =>
                string.Equals(e.Id, record?.RuntimeId ?? id, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                await match.RemoveAsync();
        }
        catch (Exception ex)
        {
            ExtLog($"卸载内核侧失败 {id}: {ex.Message}");
        }

        ExtensionStore.Remove(id);

        try
        {
            if (record is not null
                && record.Folder.StartsWith(ExtCacheRoot, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(record.Folder))
            {
                Directory.Delete(record.Folder, recursive: true);
            }
        }
        catch
        {
            // 缓存删不掉不影响卸载结果
        }

        return true;
    }

    private sealed class ExtUiDetails
    {
        public string Description { get; set; } = "";
        public string IconDataUrl { get; set; } = "";
        public string SizeText { get; set; } = "";
        public string SiteAccess { get; set; } = "click";
        public string HostText { get; set; } = "";
        public bool HasUserScripts { get; set; }
        public bool UserScriptsAllowed { get; set; }
        public bool InPrivateAllowed { get; set; }
        public bool FileUrlAllowed { get; set; }
        public bool NotificationsEnabled { get; set; } = true;
        public bool PermissionsPending { get; set; }
        public string? StoreUrl { get; set; }
        public string? HomepageUrl { get; set; }
    }

    private static readonly Dictionary<string, long> _extSizeCache = new(StringComparer.OrdinalIgnoreCase);

    private static string FormatExtensionSize(long bytes)
    {
        if (bytes <= 0) return "—";
        double mb = bytes / (1024.0 * 1024.0);
        if (mb >= 0.05)
            return mb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB";
        return (bytes / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " KB";
    }

    private static long MeasureExtensionFolder(string? folder, string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        lock (_extSizeCache)
        {
            if (_extSizeCache.TryGetValue(cacheKey, out var cached)) return cached;
        }

        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }

        lock (_extSizeCache) _extSizeCache[cacheKey] = total;
        return total;
    }

    private static bool IsExtensionHostPattern(string value)
        => value.Equals("<all_urls>", StringComparison.OrdinalIgnoreCase)
           || value.Contains("://", StringComparison.Ordinal);

    private static bool IsAllSitesPattern(IEnumerable<string> hosts)
    {
        var list = hosts.ToList();
        if (list.Any(h => h.Equals("<all_urls>", StringComparison.OrdinalIgnoreCase)
                          || h.Equals("*://*/*", StringComparison.OrdinalIgnoreCase)))
            return true;
        return list.Any(h => h.StartsWith("http://*", StringComparison.OrdinalIgnoreCase))
               && list.Any(h => h.StartsWith("https://*", StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadManifestIconDataUrl(string? folder, JsonElement root)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "";
        try
        {
            var candidates = new List<(int Score, string Path)>();
            void AddIconValue(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) candidates.Add((0, s!));
                }
                else if (el.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in el.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String) continue;
                        int score = int.TryParse(prop.Name, out var n) ? n : 0;
                        var s = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) candidates.Add((score, s!));
                    }
                }
            }

            if (root.TryGetProperty("icons", out var icons)) AddIconValue(icons);
            if (root.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object
                && action.TryGetProperty("default_icon", out var actionIcon))
                AddIconValue(actionIcon);
            if (root.TryGetProperty("browser_action", out var browserAction) && browserAction.ValueKind == JsonValueKind.Object
                && browserAction.TryGetProperty("default_icon", out var browserActionIcon))
                AddIconValue(browserActionIcon);

            foreach (var item in candidates.OrderByDescending(c => c.Score))
            {
                var rel = item.Path.TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar);
                var full = Path.Combine(folder, rel);
                if (!File.Exists(full)) continue;
                if (new FileInfo(full).Length > 512 * 1024) continue;
                var ext = Path.GetExtension(full).ToLowerInvariant();
                var mime = ext switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    ".gif" => "image/gif",
                    ".svg" => "image/svg+xml",
                    _ => "",
                };
                if (mime.Length == 0) continue;
                return "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(full));
            }
        }
        catch { }
        return "";
    }

    private static ExtUiDetails ReadExtensionUiDetails(ExtensionRecord record)
    {
        var permissionState = ExtensionPermissionStore.GetEffective(record.RuntimeId);
        var details = new ExtUiDetails
        {
            SizeText = FormatExtensionSize(MeasureExtensionFolder(
                record.Folder, record.StoreId + "|" + record.Version + "|" + record.Folder)),
            StoreUrl = record.Source == "store" && !string.IsNullOrWhiteSpace(record.StoreId)
                ? "https://microsoftedge.microsoft.com/addons/detail/" + Uri.EscapeDataString(record.StoreId)
                : null,
            UserScriptsAllowed = permissionState.UserScripts,
            InPrivateAllowed = permissionState.InPrivate,
            FileUrlAllowed = permissionState.FileUrl,
            NotificationsEnabled = record.NotificationsEnabled,
            PermissionsPending = ExtensionPermissionStore.HasPending(record.RuntimeId) ||
                                 ExtensionPermissionStore.IsNotificationPrefPending(
                                     record.RuntimeId, record.NotificationsEnabled),
        };
        try
        {
            var manifest = Path.Combine(record.Folder, "manifest.json");
            if (!File.Exists(manifest)) return details;
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            var root = doc.RootElement;
            if (root.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String)
                details.Description = ResolveManifestMessage(record.Folder, description.GetString() ?? "");
            if (root.TryGetProperty("homepage_url", out var homepage) && homepage.ValueKind == JsonValueKind.String)
                details.HomepageUrl = homepage.GetString();
            details.IconDataUrl = ReadManifestIconDataUrl(record.Folder, root);

            var hosts = new List<string>();
            var perms = new List<string>();
            void CollectPermissions(JsonElement arr)
            {
                if (arr.ValueKind != JsonValueKind.Array) return;
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String) continue;
                    var value = el.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    if (IsExtensionHostPattern(value)) hosts.Add(value);
                    else perms.Add(value);
                }
            }
            if (root.TryGetProperty("permissions", out var permissions)) CollectPermissions(permissions);
            if (root.TryGetProperty("host_permissions", out var hostPermissions)) CollectPermissions(hostPermissions);

            details.HasUserScripts = perms.Any(p => p.Equals("userScripts", StringComparison.OrdinalIgnoreCase));
            var distinctHosts = hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            details.HostText = string.Join(", ", distinctHosts.Take(4));
            details.SiteAccess = distinctHosts.Count == 0 ? "click"
                : IsAllSitesPattern(distinctHosts) ? "all" : "specific";
        }
        catch
        {
            // manifest 读不出来就只显示基础信息
        }
        return details;
    }

    /// <summary>把清单 + 内核状态打包给设置页用。</summary>
    private static object[] SnapshotExtensions()
        => ExtensionStore.State.Items
            .OrderBy(i => i.Name, StringComparer.CurrentCulture)
            .Select(i =>
            {
                var details = ReadExtensionUiDetails(i);
                return (object)new
                {
                    id = i.RuntimeId,
                    storeId = i.StoreId,
                    name = i.Name,
                    version = i.Version,
                    source = i.Source,
                    enabled = i.Enabled,
                    pinned = i.IsPinned,
                    nameMatched = i.NameMatched,
                    optionsUrl = BuildExtensionOptionsUrl(i),
                    description = details.Description,
                    icon = details.IconDataUrl,
                    sizeText = details.SizeText,
                    siteAccess = details.SiteAccess,
                    hostText = details.HostText,
                    hasUserScripts = details.HasUserScripts,
                    userScriptsAllowed = details.UserScriptsAllowed,
                    inPrivateAllowed = details.InPrivateAllowed,
                    fileUrlAllowed = details.FileUrlAllowed,
                    notificationsEnabled = details.NotificationsEnabled,
                    permissionsPending = details.PermissionsPending,
                    storeUrl = details.StoreUrl,
                    homepageUrl = details.HomepageUrl,
                };
            })
            .ToArray();

    private void SetExtensionPermission(CoreWebView2 core, string? id, string? key, bool value)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key)) return;
        var record = ExtensionStore.Find(id);
        if (record is null) return;

        if (!ExtensionPermissionStore.SetPending(id, key, value))
        {
            ExtLog($"{record.Name}: 保存扩展权限失败 {key}={value}");
            SendDataToPage(core);
            return;
        }

        ExtLog($"{record.Name}: 扩展权限 {key}={value} 已保存，等待重启生效");
        SendDataToPage(core);
        _ = OfferRestartForExtensionPermissionsAsync();
    }

    private void SetExtensionNotifications(CoreWebView2 core, string? id, bool value)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var record = ExtensionStore.Find(id);
        if (record is null) return;

        record.NotificationsEnabled = value;
        ExtensionStore.Save();
        ExtLog($"{record.Name}: 扩展通知 {(value ? "已开启" : "已关闭")}");
        SendDataToPage(core);
        _ = OfferRestartForExtensionPermissionsAsync();
    }

    /// <summary>
    /// WebView2 把普通页面/扩展页面的 Web Notification 交给宿主决定是否显示。
    /// chrome.notifications 原生扩展通知走 Chromium 的 Preferences 偏好，
    /// 在 ExtensionPermissionStore 中于启动前同步。
    /// 关闭某个扩展的通知时，直接吞掉对应来源的通知，不显示系统通知。
    /// </summary>
    private void OnNotificationReceived(CoreWebView2 sender, CoreWebView2NotificationReceivedEventArgs args)
    {
        try
        {
            var origin = args.SenderOrigin ?? string.Empty;
            string? runtimeId = null;
            const string extPrefix = "chrome-extension://";
            if (origin.StartsWith(extPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = origin.Substring(extPrefix.Length);
                var slash = rest.IndexOf('/');
                runtimeId = slash >= 0 ? rest.Substring(0, slash) : rest;
            }

            var record = string.IsNullOrEmpty(runtimeId) ? null : ExtensionStore.Find(runtimeId);
            var blocked = record is not null && !record.NotificationsEnabled;
            ExtLog($"[通知] 来源={origin} 扩展={(record?.Name ?? "-")} 允许={(record?.NotificationsEnabled.ToString() ?? "-")} 拦截={blocked}");
            if (!blocked) return;

            args.Handled = true;
            try
            {
                args.Notification.ReportShown();
                args.Notification.ReportClosed();
            }
            catch (Exception ex)
            {
                ExtLog($"[通知] 关闭通知状态失败: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            ExtLog($"[通知] 处理通知失败: {ex.Message}");
        }
    }

    private async Task OfferRestartForExtensionPermissionsAsync()
    {
        if (_extPermissionDialogShown) return;
        _extPermissionDialogShown = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "扩展权限已更改",
                Content = new TextBlock
                {
                    Text = "新的扩展权限或通知设置已经保存，需要重启 awaStar 后才会在内核中生效。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "立即重启",
                CloseButtonText = "稍后重启",
                DefaultButton = ContentDialogButton.Primary,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
                RestartApp();
        }
        catch
        {
        }
        finally
        {
            _extPermissionDialogShown = false;
        }
    }

    /// <summary>
    /// 检查更新：只处理"商店安装"的扩展——重新下 CRX，比对 manifest 里的 version，
    /// 有新版就替换目录并重新注册（WebView2 只认目录，所以必须整包换）。
    /// </summary>
    private async Task<int> CheckExtensionsUpdateAsync(CoreWebView2 core)
    {
        var targets = ExtensionStore.State.Items
            .Where(i => string.Equals(i.Source, "store", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(i.StoreId))
            .ToList();

        if (targets.Count == 0)
        {
            ExtLog("检查更新：没有商店来源的扩展");
            return 0;
        }

        var updated = 0;
        var tempRoot = Path.Combine(ExtCacheRoot, "_update");

        foreach (var record in targets)
        {
            var crxFile = Path.Combine(tempRoot, record.StoreId + ".crx");
            var newDir = Path.Combine(tempRoot, record.StoreId);

            try
            {
                var source = await ExtensionInstaller.DownloadCrxAsync(record.StoreId, crxFile);
                if (source is null)
                {
                    ExtLog($"检查更新：{record.Name} 下载失败，跳过");
                    continue;
                }

                ExtensionInstaller.UnpackCrx(crxFile, newDir);

                var manifestPath = Path.Combine(newDir, "manifest.json");
                var newVersion = record.Version;
                if (File.Exists(manifestPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                    if (doc.RootElement.TryGetProperty("version", out var v))
                        newVersion = v.GetString() ?? newVersion;
                }

                if (string.Equals(newVersion, record.Version, StringComparison.OrdinalIgnoreCase))
                {
                    ExtLog($"检查更新：{record.Name} 已是最新 {record.Version}");
                    continue;
                }

                // 换目录：先摘掉旧扩展，再删旧目录、搬新目录、重新注册
                try
                {
                    var list = await core.Profile.GetBrowserExtensionsAsync();
                    var match = list.FirstOrDefault(e =>
                        string.Equals(e.Id, record.RuntimeId, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        await match.RemoveAsync();
                }
                catch
                {
                    // 摘不掉也继续，后面重新注册会覆盖
                }

                var destDir = Path.Combine(ExtCacheRoot, record.StoreId);
                if (Directory.Exists(destDir))
                    Directory.Delete(destDir, recursive: true);
                Directory.CreateDirectory(ExtCacheRoot);
                Directory.Move(newDir, destDir);

                var ext = await core.Profile.AddBrowserExtensionAsync(destDir);
                record.RuntimeId = ext.Id;
                record.Folder = destDir;
                record.Version = newVersion;
                record.Name = string.IsNullOrWhiteSpace(ext.Name) ? record.Name : ext.Name;
                updated++;
                ExtLog($"更新成功 {record.Name} -> v{newVersion}");
            }
            catch (Exception ex)
            {
                ExtLog($"检查更新异常 {record.Name}: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(crxFile)) File.Delete(crxFile); } catch { }
                try { if (Directory.Exists(newDir)) Directory.Delete(newDir, recursive: true); } catch { }
            }
        }

        ExtensionStore.Save();
        ExtLog($"检查更新完成：更新 {updated}/{targets.Count}");
        return updated;
    }

    // ───────────────────────── 工具栏拼图面板 ─────────────────────────

    /// <summary>拼图面板里的一行。</summary>
    private sealed class ExtPanelItem
    {
        public string Id { get; init; } = "";
        public string Initial { get; init; } = "?";
        public string Title { get; init; } = "";
        public string Detail { get; init; } = "";
        public string PinGlyph { get; init; } = "\uE840";
        public string PinTip { get; init; } = "图钉";
        public Microsoft.UI.Xaml.Media.Brush Accent { get; init; } = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Windows.UI.Color.FromArgb(255, 0x4C, 0x8B, 0xF5));
        public double RowOpacity { get; init; } = 1;
    }

    private static readonly Windows.UI.Color[] ExtPalette =
    {
        Windows.UI.Color.FromArgb(255, 0x4C, 0x8B, 0xF5),
        Windows.UI.Color.FromArgb(255, 0x10, 0xB9, 0x81),
        Windows.UI.Color.FromArgb(255, 0xF5, 0x9E, 0x0B),
        Windows.UI.Color.FromArgb(255, 0xEF, 0x44, 0x44),
        Windows.UI.Color.FromArgb(255, 0x8B, 0x5C, 0xF6),
        Windows.UI.Color.FromArgb(255, 0x06, 0xB6, 0xD4),
    };

    private static Microsoft.UI.Xaml.Media.Brush ExtAccentFor(string id)
    {
        var sum = 0;
        foreach (var c in id) sum = (sum * 31 + c) & 0x7FFFFFFF;
        return new Microsoft.UI.Xaml.Media.SolidColorBrush(ExtPalette[sum % ExtPalette.Length]);
    }

    /// <summary>当前标签页的 host；内置页 / 商店页返回 null（表示不显示"禁止"提示）。</summary>
    private string? HostOfActiveTab()
    {
        var url = _active?.Core?.Source;
        if (string.IsNullOrEmpty(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;
        if (uri.Host.Equals(NewTabHost, StringComparison.OrdinalIgnoreCase)) return null;
        return uri.Host;
    }

    private static ExtensionRecord? RecordOf(string? runtimeId)
        => string.IsNullOrEmpty(runtimeId)
            ? null
            : ExtensionStore.State.Items.FirstOrDefault(i => i.RuntimeId == runtimeId);

    /// <summary>拼图面板每次打开前重算：置顶的排前面，按名字排。</summary>
    private void BuildExtPanel()
    {
        if (ExtPanelList is null) return;

        var host = HostOfActiveTab();
        ExtSiteNotice.Text = host is null ? "" : $"不允许在 {host} 上使用扩展";
        ExtSiteNotice.Visibility = host is null ? Visibility.Collapsed : Visibility.Visible;

        var items = ExtensionStore.State.Items
            .OrderByDescending(i => i.IsPinned)
            .ThenBy(i => i.Name, StringComparer.CurrentCulture)
            .Select(i => new ExtPanelItem
            {
                Id = i.RuntimeId,
                Initial = string.IsNullOrEmpty(i.Name) ? "?" : i.Name.Substring(0, 1).ToUpperInvariant(),
                Title = string.IsNullOrWhiteSpace(i.Name) ? "(未命名扩展)" : i.Name,
                Detail = string.IsNullOrWhiteSpace(i.Version) ? "" : i.Version,
                PinGlyph = i.IsPinned ? "\uE840" : "\uE718",
                PinTip = i.IsPinned ? "取消置顶" : "置顶",
                Accent = ExtAccentFor(i.RuntimeId),
                RowOpacity = i.Enabled ? 1 : 0.45,
            })
            .ToList();

        ExtPanelList.ItemsSource = items;
        ExtPanelList.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ExtEmptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ExtPin_Click(object sender, RoutedEventArgs e)
    {
        var record = RecordOf((sender as FrameworkElement)?.Tag as string);
        if (record is null) return;
        record.IsPinned = !record.IsPinned;
        ExtensionStore.Save();
        BuildExtPanel();
    }

    private void ExtDisable_Click(object sender, RoutedEventArgs e)
    {
        var record = RecordOf((sender as FrameworkElement)?.Tag as string);
        if (record is null) return;
        _ = DisableExtensionFromPanelAsync(record);
    }

    private void ExtEnable_Click(object sender, RoutedEventArgs e)
    {
        var record = RecordOf((sender as FrameworkElement)?.Tag as string);
        if (record is null) return;
        _ = EnableExtensionFromPanelAsync(record);
    }

    private async Task DisableExtensionFromPanelAsync(ExtensionRecord record)
    {
        var core = _active?.Core;
        if (core is null) return;
        await SetExtensionEnabledAsync(core, record.RuntimeId, false);
        BuildExtPanel();
    }

    private async Task EnableExtensionFromPanelAsync(ExtensionRecord record)
    {
        var core = _active?.Core;
        if (core is null) return;
        await SetExtensionEnabledAsync(core, record.RuntimeId, true);
        BuildExtPanel();
    }

    private void ExtUninstall_Click(object sender, RoutedEventArgs e)
    {
        var record = RecordOf((sender as FrameworkElement)?.Tag as string);
        if (record is null) return;
        var core = _active?.Core;
        if (core is null) return;
        _ = UninstallFromPanelAsync(core, record);
    }

    private async Task UninstallFromPanelAsync(CoreWebView2 core, ExtensionRecord record)
    {
        await UninstallExtensionAsync(core, record.RuntimeId);
        BuildExtPanel();
    }

    private void ExtManage_Click(object sender, RoutedEventArgs e)
    {
        if (ExtBtn.Flyout is Microsoft.UI.Xaml.Controls.Flyout f) f.Hide();
        OpenSettingsSection("extensions");
    }

    /// <summary>manifest 里的 name 常常是 __MSG_name__ 占位符，按 _locales 解析成真名字。</summary>
    private static string ResolveManifestName(string folder, string raw)
        => ResolveManifestMessage(folder, raw);

    /// <summary>按 _locales 解析 manifest 中的 __MSG_xxx__ 占位符（name / description 等通用）。</summary>
    private static string ResolveManifestMessage(string folder, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;

        var match = System.Text.RegularExpressions.Regex.Match(raw, @"__MSG_(.+?)__", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return raw;

        var key = match.Groups[1].Value;
        var locales = Path.Combine(folder, "_locales");
        var preferred = new[] { "zh_CN", "zh", "zh_TW", "en", "en_US" };

        try
        {
            if (!Directory.Exists(locales)) return raw;

            var dirs = Directory.GetDirectories(locales)
                .Select(Path.GetFileName)
                .Where(d => !string.IsNullOrEmpty(d))
                .ToList();

            var ordered = preferred.Where(p => dirs.Contains(p, StringComparer.OrdinalIgnoreCase))
                .Concat(dirs.Where(d => !preferred.Contains(d, StringComparer.OrdinalIgnoreCase)));

            foreach (var dir in ordered)
            {
                var file = Path.Combine(locales, dir!, "messages.json");
                if (!File.Exists(file)) continue;

                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty(key, out var entry)
                    && entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("message", out var msg)
                    && msg.ValueKind == JsonValueKind.String)
                {
                    var text = msg.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text!;
                }
            }
        }
        catch
        {
            // 解析失败就保留原样
        }

        return raw;
    }

    /// <summary>读扩展的 manifest，找它自己的操作页面（popup）。</summary>
    private static string? ReadManifestPopup(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var path = Path.Combine(folder, "manifest.json");
            if (!File.Exists(path)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var key in new[] { "action", "browser_action", "page_action" })
            {
                if (!doc.RootElement.TryGetProperty(key, out var act)) continue;
                if (act.ValueKind != JsonValueKind.Object) continue;
                if (!act.TryGetProperty("default_popup", out var pop)) continue;
                if (pop.ValueKind != JsonValueKind.String) continue;

                var s = pop.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s.TrimStart('/');
            }
        }
        catch
        {
            // manifest 读不出来就当没有 popup
        }
        return null;
    }

    /// <summary>读扩展的 manifest，找它自己的设置页面（options_ui / options_page）。</summary>
    private static string? ReadManifestOptionsPage(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var path = Path.Combine(folder, "manifest.json");
            if (!File.Exists(path)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;

            if (root.TryGetProperty("options_ui", out var ui))
            {
                if (ui.ValueKind == JsonValueKind.Object &&
                    ui.TryGetProperty("page", out var pageEl) &&
                    pageEl.ValueKind == JsonValueKind.String)
                {
                    var page = pageEl.GetString();
                    if (!string.IsNullOrWhiteSpace(page)) return page!.TrimStart('/');
                }
            }

            if (root.TryGetProperty("options_page", out var pageProp) &&
                pageProp.ValueKind == JsonValueKind.String)
            {
                var page = pageProp.GetString();
                if (!string.IsNullOrWhiteSpace(page)) return page!.TrimStart('/');
            }
        }
        catch
        {
            // manifest 读不出来就当没有设置页
        }
        return null;
    }

    private static string? BuildExtensionOptionsUrl(ExtensionRecord record)
    {
        var page = ReadManifestOptionsPage(record.Folder);
        if (string.IsNullOrWhiteSpace(page)) return null;

        var id = string.IsNullOrWhiteSpace(record.RuntimeId) ? record.StoreId : record.RuntimeId;
        if (string.IsNullOrWhiteSpace(id)) return null;

        if (page.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
            return page;

        return $"chrome-extension://{id}/{page.Replace('\\', '/')}";
    }

    private void OpenExtensionOptions(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        var record = ExtensionStore.Find(id);
        if (record is null) return;
        if (!record.Enabled)
        {
            ExtLog($"{record.Name}: 扩展已停用，无法打开扩展选项");
            return;
        }

        var url = BuildExtensionOptionsUrl(record);
        if (string.IsNullOrWhiteSpace(url))
        {
            ExtLog($"{record.Name}: 这个扩展没有设置页面（manifest 里没有 options_ui / options_page）");
            return;
        }

        ExtLog($"{record.Name}: 打开扩展选项 {url}");
        CreateTab(url, select: true, title: $"{record.Name} · 扩展选项");
    }

    /// <summary>点扩展本身 → 打开它自己的操作页面（chrome-extension://id/popup.html）。</summary>
    private void ExtOpen_Click(object sender, RoutedEventArgs e)
    {
        var record = RecordOf((sender as FrameworkElement)?.Tag as string);
        if (record is null) return;

        var popup = ReadManifestPopup(record.Folder);
        if (popup is null)
        {
            ExtLog($"{record.Name}: 这个扩展没有操作页面（manifest 里没有 action.default_popup）");
            return;
        }

        if (ExtBtn.Flyout is Microsoft.UI.Xaml.Controls.Flyout f) f.Hide();
        ShowExtensionPopup($"chrome-extension://{record.RuntimeId}/{popup}", record.Name);
    }

    /// <summary>
    /// 把扩展自己的 popup 显示在网页右上角的浮层里（Edge 那种贴边气泡）。
    /// 复用当前标签的 CoreWebView2Environment，才能看到已注册的扩展。
    /// </summary>
    private void ShowExtensionPopup(string url, string title)
    {
        // 面板里的"当前站点"由扩展自己决定，WebView2 下它看到的是 popup 自己。
        // 所以这里把真实站点写在标题栏上，至少不让人误判在操作哪个网站。
        var host = HostOfActiveTab();
        ExtPopupTitle.Text = string.IsNullOrWhiteSpace(host) ? $"{title} · 新标签页" : $"{title} · {host}";

        ExtPopupLayer.Visibility = Visibility.Visible;
        _ = LoadExtensionPopupAsync(url);
    }

    /// <summary>
    /// popup 自动贴合扩展自身尺寸：Edge 里的气泡大小就是扩展 popup 页面的
    /// 内容尺寸，写死一个 420×560 一定会出现留白/挤压（AdGuard 窄、Cookie-Editor 宽）。
    /// 这里让页面自己量出 scrollWidth/scrollHeight 报给宿主，宿主再调 WebView2 尺寸。
    /// </summary>
    private const string PopupAutoSizeScript = """
        (function () {
            if (window.__awaStarAutoSize) { return; }
            window.__awaStarAutoSize = true;

            var timer = null;
            function report() {
                try {
                    var d = document.documentElement, b = document.body;
                    var w = Math.ceil(Math.max(
                        d ? d.scrollWidth : 0,
                        b ? b.scrollWidth : 0,
                        b ? b.offsetWidth : 0,
                        240));
                    var h = Math.ceil(Math.max(
                        d ? d.scrollHeight : 0,
                        b ? b.scrollHeight : 0,
                        b ? b.offsetHeight : 0,
                        120));
                    if (w < 40 || h < 40) { return; }
                    window.chrome.webview.postMessage({ cmd: 'extPopupSize', w: w, h: h });
                } catch (e) { }
            }
            function schedule() {
                if (timer) { clearTimeout(timer); }
                timer = setTimeout(report, 120);
            }

            window.addEventListener('load', report);
            setTimeout(report, 60);
            setTimeout(report, 400);
            setTimeout(report, 1200);
            try { new ResizeObserver(schedule).observe(document.documentElement); } catch (e) { }
            try {
                new MutationObserver(schedule).observe(
                    document.body || document.documentElement,
                    { childList: true, subtree: true, attributes: true });
            } catch (e) { }
        })();
        """;

    /// <summary>收到 popup 页面上报的内容尺寸，把浮层调成刚刚好。</summary>
    private void OnExtPopupMessage(Microsoft.Web.WebView2.Core.CoreWebView2 sender,
                                   Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            var json = args.WebMessageAsJson;
            if (string.IsNullOrEmpty(json) || !json.TrimStart().StartsWith("{")) return;

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return;
            if (!root.TryGetProperty("cmd", out var cmdEl) || cmdEl.GetString() != "extPopupSize") return;
            if (!root.TryGetProperty("w", out var wEl) || !root.TryGetProperty("h", out var hEl)) return;

            var w = (int)Math.Ceiling(wEl.GetDouble());
            var h = (int)Math.Ceiling(hEl.GetDouble());

            // 宽度跟着扩展自己的内容走（AdGuard 约 400、Cookie-Editor 约 420、iTab 更宽），
            // 但夹在 320~460 之间：扩展多半把 html/body 设成 100%，量出来会等于当前视口，
            // 不夹住就会越量越宽，最后把内容拉变形。
            w = Math.Clamp(w, 320, 460);

            // 高度不跟测量值走：这类 SPA 面板（AdGuard/iTab）自己就撑满 100% 高度，
            // 量多少它就报多少，形成"越量越高"的死循环。统一给到接近 Edge 的 600px。
            h = 600;

            ExtPopupView.Width = w;
            ExtPopupView.Height = h;
            ExtPopupHost.Width = w + 2;   // 加上 1px 边框

            // 只在宽度真的变了才记一行，避免扩展一有 DOM 变动就刷日志
            if (Math.Abs(w - _lastPopupWidth) >= 2)
            {
                _lastPopupWidth = w;
                ExtLog($"popup 尺寸: 量到 {wEl.GetDouble():0}x{hEl.GetDouble():0} → 采用 {w}x{h}");
            }
        }
        catch
        {
            // 尺寸测量失败就保持默认大小，不影响使用
        }
    }

    private async Task LoadExtensionPopupAsync(string url)
    {
        try
        {
            if (ExtPopupView.CoreWebView2 is null)
            {
                var env = _active?.Core?.Environment;
                if (env is not null) await ExtPopupView.EnsureCoreWebView2Async(env);
                else await ExtPopupView.EnsureCoreWebView2Async();

                // 首次建核心时挂一次：接尺寸上报 + 注入测量脚本
                if (ExtPopupView.CoreWebView2 is { } created)
                {
                    created.WebMessageReceived += OnExtPopupMessage;
                    try { await created.AddScriptToExecuteOnDocumentCreatedAsync(PopupAutoSizeScript); } catch { }
                }
            }

            var core = ExtPopupView.CoreWebView2;
            if (core is null) return;

            // 关键修补：WebView2 里每个 WebView2 都是独立窗口，popup 自己的
            // chrome.tabs.query({active:true,currentWindow:true}) 永远只返回它自己，
            // 于是扩展"认不出当前站点"，开关也作用不到网页。
            // 这里在 popup 文档启动前注入垫片，把"当前窗口的活动标签"改指向宿主页面。
            await InstallTabsShimAsync(core, _active?.Core?.Source ?? string.Empty);

            core.Navigate(url);
        }
        catch (Exception ex)
        {
            ExtLog($"打开扩展 popup 失败: {ex.Message}");
            ExtPopupLayer.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>把 popup 里 chrome.tabs 的"当前活动标签"重定向到宿主页面。</summary>
    private async Task InstallTabsShimAsync(CoreWebView2 popupCore, string hostUrl)
    {
        try
        {
            if (_tabsShimId is not null)
            {
                try { popupCore.RemoveScriptToExecuteOnDocumentCreated(_tabsShimId); } catch { }
                _tabsShimId = null;
            }

            if (string.IsNullOrWhiteSpace(hostUrl)) return;

            var literal = System.Text.Json.JsonSerializer.Serialize(hostUrl);
            var shim = $$"""
                (function () {
                    try {
                        if (typeof chrome === 'undefined' || !chrome.tabs) return;
                        var HOST_URL = {{literal}};
                        var isPanel = function (u) { return typeof u === 'string' && u.indexOf('chrome-extension://') === 0; };
                        var pickHost = function (all) {
                            for (var i = 0; i < all.length; i++) { if (all[i] && all[i].url === HOST_URL) return all[i]; }
                            for (var j = 0; j < all.length; j++) { if (all[j] && all[j].url && !isPanel(all[j].url)) return all[j]; }
                            return null;
                        };
                        var origQuery = chrome.tabs.query.bind(chrome.tabs);
                        chrome.tabs.query = function (info, cb) {
                            var wantActive = info && info.active && info.currentWindow;
                            var run = Promise.resolve(origQuery({})).then(function (all) {
                                var host = pickHost(all || []);
                                if (wantActive && host) return [Object.assign({}, host, { active: true })];
                                return origQuery(info);
                            });
                            if (typeof cb === 'function') { run.then(function (r) { cb(r); }); return; }
                            return run;
                        };
                        if (chrome.tabs.getCurrent) {
                            var origGetCurrent = chrome.tabs.getCurrent.bind(chrome.tabs);
                            chrome.tabs.getCurrent = function (cb) {
                                var run = Promise.resolve(origQuery({})).then(function (all) {
                                    return pickHost(all || []) || null;
                                });
                                if (typeof cb === 'function') { run.then(function (r) { cb(r); }); return; }
                                return run;
                            };
                        }
                    } catch (e) { }
                })();
                """;

            _tabsShimId = await popupCore.AddScriptToExecuteOnDocumentCreatedAsync(shim);
            ExtLog($"已注入 chrome.tabs 垫片，宿主页面：{hostUrl}");
        }
        catch (Exception ex)
        {
            ExtLog($"注入 chrome.tabs 垫片失败: {ex.Message}");
        }
    }

    private void HideExtensionPopup()
    {
        ExtPopupLayer.Visibility = Visibility.Collapsed;
        try { ExtPopupView.CoreWebView2?.Navigate("about:blank"); } catch { }
    }

    private void ExtPopupClose_Click(object sender, RoutedEventArgs e) => HideExtensionPopup();

    private void ExtPopupScrim_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => HideExtensionPopup();

    private void ExtGetMore_Click(object sender, RoutedEventArgs e)
    {
        if (ExtBtn.Flyout is Microsoft.UI.Xaml.Controls.Flyout f) f.Hide();
        if (_active is not null) _active.Core?.Navigate(EdgeStoreHome);
        else CreateTab(EdgeStoreHome, select: true);
    }

    /// <summary>打开内置设置页的某个分区。</summary>
    private void OpenSettingsSection(string section)
    {
        OpenInternalPage($"{NewTabPage.Replace("newtab.html", "settings.html")}#{section}");
    }
}
