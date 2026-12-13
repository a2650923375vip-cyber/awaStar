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
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36 Edg/159.0.0.0");
        return client;
    }

    /// <summary>
    /// 下载 CRX。先试 Edge 商店端点，再退回 Chrome 商店端点（同一扩展在两边上架时 ID 不同）。
    /// 返回实际命中的来源，失败返回 null。
    /// </summary>
    public static async Task<string?> DownloadCrxAsync(
        string extensionId, string destFile,
        IProgress<(long Done, long Total)>? progress = null,
        CancellationToken token = default)
    {
        foreach (var (name, url) in BuildCandidates(extensionId))
        {
            try
            {
                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
                if (!resp.IsSuccessStatusCode)
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);

                // 边下边报进度：CRX 动辄几 MB 到几十 MB，不给用户反馈会像卡死
                var total = resp.Content.Headers.ContentLength ?? -1;
                var tmp = destFile + ".part";
                long done = 0;

                await using (var src = await resp.Content.ReadAsStreamAsync(token))
                await using (var dst = File.Create(tmp))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await src.ReadAsync(buffer, token)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), token);
                        done += read;
                        progress?.Report((done, total));
                    }
                }

                // 校验魔数：不是 Cr24 说明拿到的是错误页
                var head = new byte[4];
                await using (var check = File.OpenRead(tmp))
                {
                    if (await check.ReadAsync(head, token) < 4)
                    {
                        try { File.Delete(tmp); } catch { }
                        continue;
                    }
                }

                if (head[0] != 'C' || head[1] != 'r' || head[2] != '2' || head[3] != '4')
                {
                    try { File.Delete(tmp); } catch { }
                    continue;
                }

                if (File.Exists(destFile))
                {
                    try { File.Delete(destFile); } catch { }
                }

                File.Move(tmp, destFile);
                return name;
            }
            catch
            {
                // 换个源继续试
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
        ("edge", $"https://edge.microsoft.com/extensionwebstorebase/v1/crx?response=redirect" +
                 $"&prod=chromiumcrx&prodchannel=&prodversion=159.0.0.0&acceptformat=crx2,crx3&x=id%3D{id}%26uc"),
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
            using var resp = await Http.GetAsync(url, token);
            if (!resp.IsSuccessStatusCode)
                return found;

            var html = await resp.Content.ReadAsStringAsync(token);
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
