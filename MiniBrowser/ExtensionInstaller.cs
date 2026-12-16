using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MiniBrowser;

/// <summary>
/// 从商店取扩展：下载 CRX → 本地解包 → 交给 WebView2 注册。
/// WebView2 只吃解压目录，所以解包这一步躲不掉。
/// </summary>
internal static class ExtensionInstaller
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        // 超时由每次请求的 CancellationTokenSource 控制：
        // 等响应头最多 15 秒，下载中连续 30 秒没有新数据就中止，避免卡五分钟。
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36 Edg/159.0.0.0");
        return client;
    }

    /// <summary>
    /// Edge 商店端点会先 302 到一个 http CDN 地址；.NET 的 HttpClient 默认不跟随 HTTPS→HTTP 降级，
    /// 所以这里手动跟一轮重定向。只接受绝对/相对 Location，最多 6 跳，防止循环。
    /// </summary>
    private static async Task<HttpResponseMessage> GetWithRedirectsAsync(
        string url, CancellationToken token, Action<string>? log = null)
    {
        var current = new Uri(url);
        for (var hop = 0; hop < 6; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308
                && resp.Headers.Location is { } loc)
            {
                current = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                resp.Dispose();
                log?.Invoke($"跟随重定向：{current.Host}");
                continue;
            }
            return resp;
        }
        throw new HttpRequestException("重定向次数过多");
    }

    /// <summary>
    /// 下载 CRX。先试 Edge 商店端点，再退回 Chrome 商店端点（同一扩展在两边上架时 ID 不同）。
    /// 返回实际命中的来源，失败返回 null。
    /// </summary>
    public static async Task<string?> DownloadCrxAsync(
        string extensionId, string destFile,
        IProgress<(long Done, long Total)>? progress = null,
        CancellationToken token = default,
        Action<string>? log = null)
    {
        foreach (var (name, url) in BuildCandidates(extensionId))
        {
            if (token.IsCancellationRequested)
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConnectTimeout);
            var tmp = destFile + ".part";
            try
            {
                log?.Invoke($"下载扩展 {extensionId}：尝试 {name} 端点");
                using var resp = await GetWithRedirectsAsync(url, timeout.Token, log);
                if (!resp.IsSuccessStatusCode)
                {
                    log?.Invoke($"{name} 端点返回 HTTP {(int)resp.StatusCode}");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);

                // 边下边报进度：CRX 动辄几 MB 到几十 MB，不给用户反馈会像卡死
                var total = resp.Content.Headers.ContentLength ?? -1;
                long done = 0;
                timeout.CancelAfter(IdleTimeout);

                await using (var src = await resp.Content.ReadAsStreamAsync(timeout.Token))
                await using (var dst = File.Create(tmp))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await src.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                        done += read;
                        timeout.CancelAfter(IdleTimeout);
                        progress?.Report((done, total));
                    }
                }

                // 校验魔数：不是 Cr24 说明拿到的是错误页
                var head = new byte[4];
                await using (var check = File.OpenRead(tmp))
                {
                    if (await check.ReadAsync(head, timeout.Token) < 4)
                    {
                        try { File.Delete(tmp); } catch { }
                        log?.Invoke($"{name} 端点返回了空内容");
                        continue;
                    }
                }

                if (head[0] != 'C' || head[1] != 'r' || head[2] != '2' || head[3] != '4')
                {
                    try { File.Delete(tmp); } catch { }
                    log?.Invoke($"{name} 端点返回的不是 CRX");
                    continue;
                }

                if (File.Exists(destFile))
                {
                    try { File.Delete(destFile); } catch { }
                }

                File.Move(tmp, destFile);
                log?.Invoke($"{name} 端点下载完成，共 {done} 字节");
                return name;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                log?.Invoke($"{name} 端点超时");
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return null;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                log?.Invoke($"{name} 端点失败：{ex.GetType().Name} {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>CRX3 结构：Cr24 + 版本号(4) + 头长度(4) + protobuf 头 + zip 载荷。</summary>
    public static string UnpackCrx(string crxFile, string destDir)
    {
        using var fs = File.OpenRead(crxFile);
        using var reader = new BinaryReader(fs);

        if (new string(reader.ReadChars(4)) != "Cr24")
            throw new InvalidDataException("不是 CRX 文件");

        var version = reader.ReadUInt32();
        if (version != 3)
            throw new InvalidDataException($"只支持 CRX3，当前版本 {version}");

        var headerSize = reader.ReadUInt32();
        fs.Seek(headerSize, SeekOrigin.Current);

        if (Directory.Exists(destDir))
            Directory.Delete(destDir, recursive: true);
        Directory.CreateDirectory(destDir);

        // 剩下的正好是 zip。注意 ZipArchive 要求"归档从流的 0 开始"，
        // 而我们这里流停在中途，所以先把它落到临时文件再解，最稳。
        var tempZip = crxFile + ".zip";
        using (var outFile = File.Create(tempZip))
        {
            fs.CopyTo(outFile);
        }

        try
        {
            ZipFile.ExtractToDirectory(tempZip, destDir, overwriteFiles: true);
        }
        finally
        {
            try { File.Delete(tempZip); } catch { }
        }

        return destDir;
    }

    private static (string Name, string Url)[] BuildCandidates(string id) =>
    [
        // Edge 商店的最小可用地址：带 prod/prodversion 等参数的旧写法会稳定返回 500。
        ("edge", $"https://edge.microsoft.com/extensionwebstorebase/v1/crx?response=redirect" +
                 $"&x=id%3D{id}%26installsource%3Dondemand%26uc"),
        ("chrome", $"https://clients2.google.com/service/update2/crx?response=redirect" +
                   $"&os=win&arch=x86-64&os_arch=x86-64&nacl_arch=x86-64&prod=chromiumcrx&prodchannel=" +
                   $"&prodversion=159.0.0.0&acceptformat=crx2,crx3&x=id%3D{id}%26uc"),
    ];

    private static readonly Regex IdPattern = new("[a-p]{32}", RegexOptions.Compiled);

    /// <summary>
    /// Edge 商店的 id 在 Chrome 端点上是查不到的（Edg 端点又常年 500）。
    /// 这里按扩展名去 Chrome 商店搜索页捞候选 id，后续逐个试下载。
    /// </summary>
    public static async Task<IReadOnlyList<string>> ResolveChromeIdsByNameAsync(
        string name, CancellationToken token = default)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(name))
            return found;

        try
        {
            var url = "https://chromewebstore.google.com/search/" + Uri.EscapeDataString(name.Trim());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(ConnectTimeout);
            using var resp = await Http.GetAsync(url, timeout.Token);
            if (!resp.IsSuccessStatusCode)
                return found;

            var html = await resp.Content.ReadAsStringAsync(timeout.Token);
            foreach (Match m in IdPattern.Matches(html))
            {
                if (!found.Contains(m.Value))
                    found.Add(m.Value);
                if (found.Count >= 6)
                    break;
            }
        }
        catch
        {
            // 搜索失败就当没找到
        }

        return found;
    }
}
