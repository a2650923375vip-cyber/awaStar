using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace MiniBrowser;

/// <summary>
/// 检查更新：只做"查 + 告诉用户"，不自动下载安装。
/// 更新源支持两种格式：
///   1) GitHub Releases API —— https://api.github.com/repos/OWNER/REPO/releases/latest
///      取 tag_name / body / html_url / assets[0].browser_download_url
///   2) 自己托管的静态 JSON —— { "version": "0.0.2", "url": "下载页", "notes": "更新说明" }
/// 固定双源，不可由用户修改：GitHub 优先，失败再查自建镜像（服务器）。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>主源：GitHub Releases（本项目）。</summary>
    internal const string GitHubUpdateFeed =
        "https://api.github.com/repos/a2650923375vip-cyber/awaStar/releases/latest";

    /// <summary>备用源：自己的服务器。放一个 update.json 在根路径即可。</summary>
    internal const string MirrorUpdateFeed = "http://43.248.3.141:27890/update.json";

    /// <summary>备用源的第二个候选路径（放子目录也能用）。</summary>
    internal const string MirrorUpdateFeedAlt = "http://43.248.3.141:27890/awaStar/update.json";

    private static readonly HttpClient UpdateHttp = CreateUpdateClient();

    /// <summary>固定顺序：GitHub → 自己的服务器（两个候选路径）。</summary>
    private static List<string> UpdateFeeds()
    {
        return new List<string> { GitHubUpdateFeed, MirrorUpdateFeed, MirrorUpdateFeedAlt };
    }

    /// <summary>主源（GitHub），给页面展示用。</summary>
    private static string PrimaryUpdateFeed() => GitHubUpdateFeed;

    /// <summary>备用源主机，给页面展示用。</summary>
    private static string MirrorUpdateHost() => UpdateFeedHost(MirrorUpdateFeed);

    private static HttpClient CreateUpdateClient()
    {
        // GitHub API 强制要求 User-Agent，缺了会直接 403
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("awaStar-Updater/0.0.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>一次检查的结果（Ok=false 时看 Error）。</summary>
    internal sealed record UpdateCheck(
        bool Ok,
        bool HasUpdate,
        string Current,
        string Latest,
        string Notes,
        string Url,
        string Error,
        string Source = "");

    /// <summary>当前版本号：优先 InformationalVersion（0.0.1-Alpha），退回 FileVersion。</summary>
    private static string CurrentVersionNumber()
    {
        try
        {
            var asm = typeof(MainWindow).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
                return info.Trim();
            var file = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            return string.IsNullOrWhiteSpace(file) ? "0.0.1" : file.Trim();
        }
        catch
        {
            return "0.0.1";
        }
    }

    /// <summary>把 "v0.0.2-alpha" / "0.0.2" 拆成数字段，用于比较大小。</summary>
    private static int[] VersionParts(string version)
    {
        var parts = new List<int>();
        var text = (version ?? "").Trim();
        if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            text = text[1..];

        foreach (var segment in text.Split(new[] { '.', '-', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(segment, out var number))
                parts.Add(number);
            else
                break;
        }

        if (parts.Count == 0)
            parts.Add(0);

        return parts.ToArray();
    }

    private static bool IsNewerVersion(string latest, string current)
    {
        var a = VersionParts(latest);
        var b = VersionParts(current);
        var length = Math.Max(a.Length, b.Length);

        for (var i = 0; i < length; i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y)
                return x > y;
        }

        return false;
    }

    private static UpdateCheck ParseUpdateFeed(string json, string current)
    {
        // 静态 JSON 常带 UTF-8 BOM（记事本/PowerShell 都会写），先剥掉再解析
        using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF', ' ', '\r', '\n', '\t'));
        var root = doc.RootElement;

        string latest = "", notes = "", url = "";

        if (root.TryGetProperty("tag_name", out var tag))          // GitHub Releases
        {
            latest = tag.GetString() ?? "";
            if (root.TryGetProperty("body", out var body))
                notes = body.GetString() ?? "";
            if (root.TryGetProperty("html_url", out var html))
                url = html.GetString() ?? "";

            if (root.TryGetProperty("assets", out var assets)
                && assets.ValueKind == JsonValueKind.Array
                && assets.GetArrayLength() > 0
                && assets[0].TryGetProperty("browser_download_url", out var asset))
            {
                url = asset.GetString() ?? url;
            }
        }
        else                                                       // 静态 JSON
        {
            if (root.TryGetProperty("version", out var version))
                latest = version.GetString() ?? "";
            if (root.TryGetProperty("notes", out var note))
                notes = note.GetString() ?? "";
            if (root.TryGetProperty("url", out var link))
                url = link.GetString() ?? "";
        }

        if (string.IsNullOrWhiteSpace(latest))
            return new UpdateCheck(false, false, current, "", "", "", "更新源里没有版本号");

        return new UpdateCheck(true, IsNewerVersion(latest, current), current, latest, notes, url, "");
    }

    /// <summary>按顺序试每个源，第一个成功就用；全失败时把各源原因拼起来。</summary>
    private async Task<UpdateCheck> CheckForUpdateAsync()
    {
        var current = CurrentVersionNumber();
        var errHosts = new List<string>();
        var errTexts = new Dictionary<string, string>();

        foreach (var feed in UpdateFeeds())
        {
            var one = await TryCheckFeedAsync(feed, current).ConfigureAwait(false);
            if (one.Ok)
            {
                if (errHosts.Count > 0)
                    Log("[更新] 前面的源都失败，已回落到 " + feed);
                return one with { Source = UpdateFeedHost(feed) };
            }

            // 同一个主机只留一条（备用源有多个候选路径，免得同一台机器报两遍）
            var host = UpdateFeedHost(feed);
            if (!errTexts.ContainsKey(host))
                errHosts.Add(host);
            errTexts[host] = one.Error;

            Log("[更新] 源失败 " + feed + " → " + one.Error);
        }

        var merged = errHosts.Count == 0
            ? "没有可用的更新源"
            : string.Join("；", errHosts.ConvertAll(h => h + "：" + errTexts[h]));
        return new UpdateCheck(false, false, current, "", "", "", merged, "");
    }

    /// <summary>请求单个更新源并解析。</summary>
    private async Task<UpdateCheck> TryCheckFeedAsync(string feed, string current)
    {
        try
        {
            using var response = await UpdateHttp.GetAsync(feed).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                Log("[更新] HTTP " + code + " body=" + (body.Length > 220 ? body[..220] : body));
                var hint = code switch
                {
                    403 or 429 => "被限流（GitHub 未登录每小时 60 次）",
                    404 => "地址不存在（404）",
                    >= 500 => "服务器出错（HTTP " + code + "）",
                    _ => "HTTP " + code,
                };
                return new UpdateCheck(false, false, current, "", "", "", hint);
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return ParseUpdateFeed(json, current);
        }
        catch (TaskCanceledException)
        {
            return new UpdateCheck(false, false, current, "", "", "", "检查超时（12 秒）");
        }
        catch (Exception ex)
        {
            return new UpdateCheck(false, false, current, "", "", "", ShortUpdateError(ex));
        }
    }

    /// <summary>把异常压成一句人话：内部异常更具体（DNS/TLS/连接被拒），太长的截断。</summary>
    private static string ShortUpdateError(Exception ex)
    {
        var text = (ex.InnerException?.Message ?? ex.Message ?? "").Trim();

        var cut = text.IndexOf("see inner exception", StringComparison.OrdinalIgnoreCase);
        if (cut > 0)
            text = text[..cut].TrimEnd(' ', ',', '.', ';');

        text = text.Replace("\r", " ").Replace("\n", " ");
        if (text.Length > 90)
            text = text[..90] + "…";

        return string.IsNullOrWhiteSpace(text) ? ex.GetType().Name : text;
    }

    private static void PostUpdateState(CoreWebView2 core, UpdateCheck result)
    {
        try
        {
            var payload = new
            {
                cmd = "updateResult",
                ok = result.Ok,
                hasUpdate = result.HasUpdate,
                current = result.Current,
                latest = result.Latest,
                notes = result.Notes,
                url = result.Url,
                error = result.Error,
                source = result.Source,
            };
            core.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch
        {
            // 页面已经关了就丢掉
        }
    }

    /// <summary>后台跑一次检查，结果单独回推给设置页（不走整包 data，免得整页重绑）。</summary>
    private async Task RunUpdateCheckAsync(CoreWebView2 core)
    {
        UpdateCheck result;
        try
        {
            Log("[更新] 开始检查，源=" + string.Join(" | ", UpdateFeeds()));
            result = await CheckForUpdateAsync().ConfigureAwait(false);
            Log("[更新] 结果 ok=" + result.Ok + " hasUpdate=" + result.HasUpdate
                + " latest=" + result.Latest + " source=" + result.Source + " error=" + result.Error);
        }
        catch (Exception ex)
        {
            Log("[更新] 检查异常：" + ex);
            result = new UpdateCheck(false, false, CurrentVersionNumber(), "", "", "", ShortUpdateError(ex));
        }

        // WebView2 的对象只能在创建它的 UI 线程上碰，await 之后必须弹回去
        DispatcherQueue.TryEnqueue(() => PostUpdateState(core, result));
    }

    /// <summary>给设置页显示的"更新源"摘要：只露主机名，URL 太长。</summary>
    private static string UpdateFeedHost(string url)
    {
        var text = (url ?? "").Trim();
        if (text.Length == 0)
            return "";

        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            ? uri.Host
            : "格式不对";
    }
}
